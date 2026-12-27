using Microsoft.CognitiveServices.Speech;
using Microsoft.CognitiveServices.Speech.Audio;

namespace InterviewPilot.Services;

/// <summary>
/// Azure Speech credentials. Values come from the AI Settings tab (saved in the
/// local settings file); environment variables are still read as a fallback.
/// </summary>
public static class SpeechCredentials
{
    public static string Key { get; private set; } = Environment.GetEnvironmentVariable("AZURE_SPEECH_KEY") ?? string.Empty;

    public static string Region { get; private set; } = Environment.GetEnvironmentVariable("AZURE_SPEECH_REGION") ?? string.Empty;

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Key) && !string.IsNullOrWhiteSpace(Region);

    public static void Configure(string? key, string? region)
    {
        Key = !string.IsNullOrWhiteSpace(key)
            ? key.Trim()
            : (Environment.GetEnvironmentVariable("AZURE_SPEECH_KEY") ?? string.Empty).Trim();
        Region = !string.IsNullOrWhiteSpace(region)
            ? region.Trim()
            : (Environment.GetEnvironmentVariable("AZURE_SPEECH_REGION") ?? string.Empty).Trim();
    }
}

/// <summary>
/// Streams 16 kHz mono PCM to Azure Speech-to-text in continuous recognition mode.
/// Azure's silence segmentation marks the end of each spoken utterance.
/// </summary>
public sealed class SpeechToTextService : IAsyncDisposable
{
    private readonly object _writeLock = new();
    private PushAudioInputStream? _pushStream;
    private AudioConfig? _audioConfig;
    private SpeechRecognizer? _recognizer;
    private bool _writeErrorReported;
    private bool _stopping;
    private bool _disposed;

    public event Action<string>? Partial;

    public event Action<string>? Final;

    public event Action<string>? Error;

    public async Task StartAsync()
    {
        if (!SpeechCredentials.IsConfigured)
        {
            throw new InvalidOperationException(
                "Azure Speech is not configured. Enter the speech key and region in AI Settings, then save.");
        }

        var config = SpeechConfig.FromSubscription(SpeechCredentials.Key, SpeechCredentials.Region);
        config.SpeechRecognitionLanguage = "en-IN";
        config.OutputFormat = OutputFormat.Simple;
        config.SetProperty(PropertyId.Speech_SegmentationSilenceTimeoutMs, "650");
        config.SetProperty(PropertyId.SpeechServiceConnection_InitialSilenceTimeoutMs, "20000");

        _pushStream = AudioInputStream.CreatePushStream(AudioStreamFormat.GetWaveFormatPCM(16000, 16, 1));
        _audioConfig = AudioConfig.FromStreamInput(_pushStream);
        _recognizer = new SpeechRecognizer(config, _audioConfig);

        _recognizer.Recognizing += OnRecognizing;
        _recognizer.Recognized += OnRecognized;
        _recognizer.Canceled += OnCanceled;

        await _recognizer.StartContinuousRecognitionAsync();
    }

    public void WritePcm(byte[] buffer, int count)
    {
        if (_disposed || count <= 0) return;

        lock (_writeLock)
        {
            var push = _pushStream;
            if (push is null) return;

            try
            {
                push.Write(buffer, count);
            }
            catch (ObjectDisposedException)
            {
                // Session is shutting down.
            }
            catch (Exception ex)
            {
                if (_writeErrorReported) return;
                _writeErrorReported = true;
                Error?.Invoke($"Could not stream audio to speech recognition: {ex.Message}");
            }
        }
    }

    private void OnRecognizing(object? sender, SpeechRecognitionEventArgs e)
    {
        var text = e.Result.Text;
        if (!string.IsNullOrWhiteSpace(text)) Partial?.Invoke(text.Trim());
    }

    private void OnRecognized(object? sender, SpeechRecognitionEventArgs e)
    {
        if (e.Result.Reason != ResultReason.RecognizedSpeech) return;
        var text = e.Result.Text;
        if (!string.IsNullOrWhiteSpace(text)) Final?.Invoke(text.Trim());
    }

    private void OnCanceled(object? sender, SpeechRecognitionCanceledEventArgs e)
    {
        if (_stopping || e.Reason != CancellationReason.Error) return;
        var details = e.ErrorDetails;
        if (details.Length > 500) details = details[..500];
        Error?.Invoke($"Speech recognition error ({e.ErrorCode}): {details}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping = true;

        var recognizer = _recognizer;
        _recognizer = null;
        if (recognizer is not null)
        {
            recognizer.Recognizing -= OnRecognizing;
            recognizer.Recognized -= OnRecognized;
            recognizer.Canceled -= OnCanceled;

            try
            {
                await recognizer.StopContinuousRecognitionAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore shutdown races and network timeouts.
            }

            try { recognizer.Dispose(); } catch { }
        }

        lock (_writeLock)
        {
            try { _audioConfig?.Dispose(); } catch { }
            try { _pushStream?.Dispose(); } catch { }
            _audioConfig = null;
            _pushStream = null;
        }
    }
}
