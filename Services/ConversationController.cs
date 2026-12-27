using System.Text;
using System.Windows.Threading;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

public sealed record SessionOptions(
    SupportProfile Profile,
    string CaptureDeviceId,
    string CaptureDeviceName,
    string ReplyDeviceId,
    string ReplyDeviceName,
    string VoiceName,
    double SpeakingRate,
    int TurnDelayMs = 900);

/// <summary>
/// Runs one listening session: loopback capture -> streaming STT -> turn detection ->
/// AI answer -> sentence-level TTS -> selected reply endpoint.
/// </summary>
public sealed class ConversationController
{
    private sealed class Session
    {
        public required SupportProfile Profile { get; init; }
        public required LoopbackCaptureService Capture { get; init; }
        public required ReplyPlaybackService Playback { get; init; }
        public required SpeechToTextService Stt { get; init; }
        public required string VoiceName { get; init; }
        public required double SpeakingRate { get; init; }
        public volatile int TurnDelayMs = 900;
        public required string ReplyName { get; init; }
        public required bool SameDevice { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }

        public CancellationTokenSource? ResponseCancellation { get; set; }
        public CancellationTokenSource? GreetingCancellation { get; set; }
        public bool GreetingActive { get; set; }
        public DateTime SuppressUntil { get; set; }
        public DateTime SpeakingStartedAt { get; set; }
    }

    private readonly Dispatcher _dispatcher;
    private readonly TextToSpeechService _tts;
    private readonly AnswerService _answers;
    private readonly object _turnGate = new();
    private readonly StringBuilder _turnBuffer = new();

    private volatile Session? _session;
    private CancellationTokenSource? _turnDebounce;
    private volatile bool _muted;
    private volatile bool _responding;
    private volatile bool _shuttingDown;
    private int _responseGeneration;
    private DateTime _loudSince;
    private DateTime _lastInterruptNotice;

    public ConversationController(Dispatcher dispatcher, TextToSpeechService tts, AnswerService answers)
    {
        _dispatcher = dispatcher;
        _tts = tts;
        _answers = answers;
    }

    public event Action<AssistantStatus, string>? StatusChanged;

    public event Action<string, string>? TranscriptAdded;

    public event Action<string>? AnswerStarted;
    public event Action<string>? AnswerUpdated;
    public event Action<string>? AnswerError;

    public event Action<string>? PartialTranscriptChanged;

    public event Action<double>? LevelChanged;

    public event Action? SessionEnded;

    /// <summary>Fired for each synthesized reply WAV, in order.</summary>
    public event Action<byte[]>? ReplyAudioReady;

    /// <summary>Fired when the current reply or greeting is stopped (interrupt, mute, session end).</summary>
    public event Action? ReplyStopped;

    /// <summary>Fired when the greeting is cancelled.</summary>
    public event Action? GreetingCancelled;

    /// <summary>Fired when the session stops.</summary>
    public event Action? SessionStopped;

    public bool IsMuted => _muted;

    public bool IsRunning => _session is not null;

    public string? RunningProfileName => _session?.Profile.Name;

    public async Task StartAsync(SessionOptions options)
    {
        if (_session is not null) throw new InvalidOperationException("A listening session is already running.");
        _shuttingDown = false;

        SetStatus(AssistantStatus.Starting, "Opening the playback capture device…");

        var captureDevice = AudioDeviceService.OpenDevice(options.CaptureDeviceId)
                            ?? throw new InvalidOperationException(
                                "The selected capture device is unavailable. Refresh the device list and try again.");

        LoopbackCaptureService? capture = null;
        ReplyPlaybackService? playback = null;
        SpeechToTextService? stt = null;
        CancellationTokenSource? sessionCts = null;

        try
        {
            capture = new LoopbackCaptureService(captureDevice, options.CaptureDeviceName);
            playback = new ReplyPlaybackService(options.ReplyDeviceId, options.ReplyDeviceName);
            stt = new SpeechToTextService();
            sessionCts = new CancellationTokenSource();

            var sameDevice = string.Equals(options.CaptureDeviceId, options.ReplyDeviceId, StringComparison.OrdinalIgnoreCase);
            var session = new Session
            {
                Profile = options.Profile.Clone(),
                Capture = capture,
                Playback = playback,
                Stt = stt,
                VoiceName = options.VoiceName,
                SpeakingRate = options.SpeakingRate,
                TurnDelayMs = Math.Clamp(options.TurnDelayMs, 200, 5000),
                ReplyName = options.ReplyDeviceName,
                SameDevice = sameDevice,
                Cancellation = sessionCts
            };

            Subscribe(session);
            _session = session;

            AppendTranscript("System",
                $"Session started. Profile: {session.Profile.Name}. Capture: {options.CaptureDeviceName}. Reply: {options.ReplyDeviceName}. " +
                (sameDevice
                    ? "Local feedback guard is active because capture and reply use the same device."
                    : "Loopback capture and reply are separate endpoints."));

            SetStatus(AssistantStatus.Starting, "Starting Indian English speech recognition…");
            await stt.StartAsync();

            if (_shuttingDown) throw new OperationCanceledException();

            capture.Start();
            SetStatus(AssistantStatus.Listening, $"Listening to {options.CaptureDeviceName}.");

            if (!_muted && !string.IsNullOrWhiteSpace(session.Profile.Greeting))
            {
                _ = SpeakGreetingAsync(session);
            }
        }
        catch
        {
            _session = null;
            if (stt is not null)
            {
                try { await stt.DisposeAsync(); } catch { }
            }
            capture?.Dispose();
            playback?.Dispose();
            sessionCts?.Dispose();
            if (capture is null)
            {
                try { captureDevice.Dispose(); } catch { }
            }
            throw;
        }
    }

    private void Subscribe(Session session)
    {
        session.Stt.Partial += text => OnPartial(session, text);
        session.Stt.Final += text => OnFinal(session, text);
        session.Stt.Error += message => OnSpeechError(session, message);
        session.Capture.PcmAvailable += (data, count) => OnPcm(session, data, count);
        session.Capture.LevelChanged += level => OnLevel(session, level);
        session.Capture.CaptureError += message => OnCaptureError(session, message);
        session.Playback.SpeakingChanged += speaking => OnSpeakingChanged(session, speaking);
        session.Playback.PlaybackError += message => OnPlaybackError(session, message);
    }

    private void OnPcm(Session session, byte[] data, int count)
    {
        if (session != _session) return;

        var suppress = session.SameDevice
                       && (session.Playback.IsSpeaking || DateTime.UtcNow < session.SuppressUntil);

        if (!suppress)
        {
            session.Stt.WritePcm(data, count);
        }
    }

    private void OnPartial(Session session, string text)
    {
        if (session != _session) return;

        // Keep a multi-part question together if speech resumes during the debounce.
        try { _turnDebounce?.Cancel(); } catch (ObjectDisposedException) { }
        DispatchPartial(text);
        CancelGreetingIfActive(session);
        StopReplyForBargeIn(session);

        if (!session.Playback.IsSpeaking)
        {
            SetStatus(AssistantStatus.Hearing, "Hearing the customer…");
        }
    }

    private void OnFinal(Session session, string text)
    {
        if (session != _session) return;

        DispatchPartial(string.Empty);
        CancelGreetingIfActive(session);
        StopReplyForBargeIn(session);

        lock (_turnGate)
        {
            if (_turnBuffer.Length > 0) _turnBuffer.Append(' ');
            _turnBuffer.Append(text.Trim());
        }

        ScheduleTurnCommit(session);
    }

    private void CancelGreetingIfActive(Session session)
    {
        if (!session.GreetingActive) return;
        try { session.GreetingCancellation?.Cancel(); } catch { }
        session.Playback.StopAndClear();
        GreetingCancelled?.Invoke();
    }

    private void StopReplyForBargeIn(Session session)
    {
        if (!_responding && !session.Playback.IsSpeaking) return;

        try { session.ResponseCancellation?.Cancel(); } catch { }
        session.Playback.StopAndClear();
        ReplyStopped?.Invoke();
        session.SuppressUntil = DateTime.UtcNow.AddMilliseconds(300);

        if (DateTime.UtcNow - _lastInterruptNotice > TimeSpan.FromSeconds(2))
        {
            _lastInterruptNotice = DateTime.UtcNow;
            AppendTranscript("System", "Assistant reply stopped — the customer is speaking.");
        }

        SetStatus(AssistantStatus.Listening, "Listening…");
    }

    private void ScheduleTurnCommit(Session session)
    {
        _turnDebounce?.Cancel();
        _turnDebounce?.Dispose();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        _turnDebounce = cts;
        SetStatus(AssistantStatus.Hearing, "Waiting for the end of the spoken turn…");
        _ = CommitAfterDelayAsync(session, cts);
    }

    private async Task CommitAfterDelayAsync(Session session, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(session.TurnDelayMs, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (session != _session || cancellation.IsCancellationRequested) return;
        CommitTurn(session);
    }

    private void CommitTurn(Session session)
    {
        string text;
        lock (_turnGate)
        {
            text = _turnBuffer.ToString().Trim();
            _turnBuffer.Clear();
        }

        if (text.Length == 0) return;

        AppendTranscript("You", text);
        DispatchPartial(string.Empty);

        if (InterviewerFiller.IsOnlyFiller(text))
        {
            AppendTranscript("System", "Ignored interviewer filler — no answer needed.");
            SetStatus(
                _muted ? AssistantStatus.Muted : AssistantStatus.Listening,
                _muted ? "Reply muted — answers still appear in the transcript." : "Listening…");
            return;
        }

        SetStatus(AssistantStatus.Thinking, "Generating an AI answer…");

        try { session.ResponseCancellation?.Cancel(); } catch { }
        session.ResponseCancellation?.Dispose();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        session.ResponseCancellation = cts;
        _responding = true;
        var generation = Interlocked.Increment(ref _responseGeneration);
        DispatchAction(() => { if (session == _session && generation == _responseGeneration) AnswerStarted?.Invoke(text); });
        _ = RespondAsync(text, session, cts.Token, generation);
    }

    private async Task RespondAsync(string question, Session session, CancellationToken cancellationToken, int generation)
    {
        var answer = new StringBuilder();
        var interrupted = false;
        var voiceErrorReported = false;
        var streamedAnswer = new StringBuilder();
        var answerTruncated = false;

        try
        {
            await foreach (var sentence in _answers.GenerateSentencesAsync(
                               question, session.Profile, cancellationToken, delta =>
                               {
                                   streamedAnswer.Append(delta);
                                   var current = streamedAnswer.ToString();
                                   DispatchAction(() =>
                                   {
                                       if (session == _session && generation == _responseGeneration && !cancellationToken.IsCancellationRequested)
                                           AnswerUpdated?.Invoke(current);
                                   });
                               }, () => answerTruncated = true))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (answer.Length > 0) answer.Append(' ');
                answer.Append(sentence);

                if (_muted) continue;

                byte[] wav;
                try
                {
                    wav = await _tts.SynthesizeAsync(
                        sentence, session.VoiceName, session.SpeakingRate, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (!voiceErrorReported)
                    {
                        voiceErrorReported = true;
                        AppendTranscript("System", $"Voice output error: {ex.Message}");
                    }
                    continue;
                }

                if (cancellationToken.IsCancellationRequested) break;
                if (_muted) continue;

                session.Playback.Enqueue(wav);
                ReplyAudioReady?.Invoke(wav);
                SetStatus(AssistantStatus.Speaking, $"Speaking through {session.ReplyName}…");
            }
            if (answerTruncated && !cancellationToken.IsCancellationRequested)
            {
                const string warning = "[Answer ended early. Please ask again or use a more focused question.]";
                AppendTranscript("System", warning);
                var finalText = streamedAnswer.ToString() + "\n\n" + warning;
                DispatchAction(() => { if (session == _session && generation == _responseGeneration && !cancellationToken.IsCancellationRequested) AnswerUpdated?.Invoke(finalText); });
            }
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception ex)
        {
            AppendTranscript("System", $"Assistant error: {ex.Message}");
            DispatchAction(() => { if (session == _session && generation == _responseGeneration) AnswerError?.Invoke(ex.Message); });
            SetStatus(AssistantStatus.Error, ex.Message);
        }
        finally
        {
            if (session == _session && generation == _responseGeneration)
            {
                _responding = false;

                if (answer.Length > 0)
                {
                    AppendTranscript("Assistant", answer + (interrupted ? "  [reply stopped]" : string.Empty));
                }

                if (!interrupted)
                {
                    try { await session.Playback.WaitForIdleAsync(CancellationToken.None); } catch { }
                }

                if (session == _session)
                {
                    SetStatus(
                        _muted ? AssistantStatus.Muted : AssistantStatus.Listening,
                        _muted ? "Reply muted — answers still appear in the transcript." : "Listening…");
                }
            }
        }
    }

    private async Task SpeakGreetingAsync(Session session)
    {
        if (session != _session || _muted) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        session.GreetingCancellation = cts;
        session.GreetingActive = true;

        try
        {
            SetStatus(AssistantStatus.Thinking, "Preparing the greeting…");
            var wav = await _tts.SynthesizeAsync(
                session.Profile.Greeting, session.VoiceName, session.SpeakingRate, cts.Token);

            if (session != _session || _muted || cts.IsCancellationRequested) return;

            session.Playback.Enqueue(wav);
            ReplyAudioReady?.Invoke(wav);
            AppendTranscript("Assistant", session.Profile.Greeting);
            SetStatus(AssistantStatus.Speaking, $"Greeting through {session.ReplyName}…");
            await session.Playback.WaitForIdleAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Customer interrupted or the session stopped.
        }
        catch (Exception ex)
        {
            if (session == _session)
            {
                AppendTranscript("System", $"Greeting voice error: {ex.Message}");
            }
        }
        finally
        {
            session.GreetingActive = false;
            if (session == _session && !_responding && !_muted && !session.Playback.IsSpeaking)
            {
                SetStatus(AssistantStatus.Listening, "Listening…");
            }
        }
    }

    private void OnSpeakingChanged(Session session, bool speaking)
    {
        if (session != _session) return;

        if (speaking)
        {
            session.SpeakingStartedAt = DateTime.UtcNow;
            if (!_muted) SetStatus(AssistantStatus.Speaking, $"Speaking through {session.ReplyName}…");
        }
        else
        {
            session.SuppressUntil = DateTime.UtcNow.AddMilliseconds(350);
            if (!_responding && !session.GreetingActive && !_muted)
            {
                SetStatus(AssistantStatus.Listening, "Listening…");
            }
        }
    }

    private void OnLevel(Session session, double level)
    {
        if (session != _session) return;
        DispatchLevel(level);

        if (session.SameDevice || _muted || !session.Playback.IsSpeaking)
        {
            _loudSince = default;
            return;
        }

        if (DateTime.UtcNow - session.SpeakingStartedAt < TimeSpan.FromMilliseconds(400)) return;

        if (level > 0.028)
        {
            if (_loudSince == default)
            {
                _loudSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _loudSince > TimeSpan.FromMilliseconds(450))
            {
                _loudSince = default;
                StopReplyForBargeIn(session);
            }
        }
        else if (level < 0.012)
        {
            _loudSince = default;
        }
    }

    private void OnSpeechError(Session session, string message)
    {
        if (session != _session) return;
        AppendTranscript("System", $"Speech recognition error: {message}");
        SetStatus(AssistantStatus.Error, message);
    }

    private void OnCaptureError(Session session, string message)
    {
        if (session != _session) return;
        AppendTranscript("System", $"Audio capture error: {message}");
        SetStatus(AssistantStatus.Error, message);
    }

    private void OnPlaybackError(Session session, string message)
    {
        if (session != _session) return;
        AppendTranscript("System", message);
        SetStatus(AssistantStatus.Error, message);
    }

    /// <summary>Updates the wait after speech ends for the running session (and future ones).</summary>
    public void SetTurnDelayMs(int delayMs)
    {
        var session = _session;
        if (session is not null) session.TurnDelayMs = Math.Clamp(delayMs, 200, 5000);
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        var session = _session;
        if (session is null) return;

        session.Playback.Muted = muted;

        if (muted)
        {
            try { session.GreetingCancellation?.Cancel(); } catch { }
            session.Playback.StopAndClear();
            ReplyStopped?.Invoke();
            SetStatus(AssistantStatus.Muted, "Reply muted — answers still appear in the transcript.");
        }
        else
        {
            SetStatus(AssistantStatus.Listening, "Listening…");
        }
    }

    public async Task StopAsync()
    {
        var session = _session;
        if (session is null) return;

        _session = null;
        Interlocked.Increment(ref _responseGeneration);
        _responding = false;

        try { _turnDebounce?.Cancel(); } catch { }
        try { session.Cancellation.Cancel(); } catch { }

        session.Playback.StopAndClear();
        ReplyStopped?.Invoke();
        session.Playback.Dispose();
        session.Capture.Dispose();

        AppendTranscript("System", "Session stopped.");
        SessionStopped?.Invoke();
        SetStatus(AssistantStatus.Idle, "Stopped. Select devices and start again.");
        DispatchAction(() => SessionEnded?.Invoke());

        var stt = session.Stt;
        try { await stt.DisposeAsync(); } catch { }

        session.ResponseCancellation?.Dispose();
        session.GreetingCancellation?.Dispose();
        session.Cancellation.Dispose();
        _turnDebounce?.Dispose();
        _turnDebounce = null;

        lock (_turnGate) _turnBuffer.Clear();
    }

    /// <summary>Best-effort synchronous cleanup for window close.</summary>
    public void Shutdown()
    {
        _shuttingDown = true;
        var session = _session;
        _session = null;
        if (session is null) return;

        Interlocked.Increment(ref _responseGeneration);
        try { session.Cancellation.Cancel(); } catch { }
        try { session.Playback.Dispose(); } catch { }
        try { session.Capture.Dispose(); } catch { }
        _ = Task.Run(async () =>
        {
            try { await session.Stt.DisposeAsync(); } catch { }
        });
    }

    private void SetStatus(AssistantStatus status, string detail)
    {
        DispatchAction(() => StatusChanged?.Invoke(status, detail));
    }

    private void AppendTranscript(string speaker, string text)
    {
        DispatchAction(() => TranscriptAdded?.Invoke(speaker, text));
    }

    private void DispatchPartial(string text)
    {
        DispatchAction(() => PartialTranscriptChanged?.Invoke(text));
    }

    private void DispatchLevel(double level)
    {
        DispatchAction(() => LevelChanged?.Invoke(level));
    }

    private void DispatchAction(Action action)
    {
        if (_shuttingDown) return;

        try
        {
            if (_dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _dispatcher.BeginInvoke(action);
            }
        }
        catch
        {
            // Window is closing.
        }
    }
}
