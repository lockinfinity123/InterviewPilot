using System.IO;
using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.Wave;

#pragma warning disable CS0618 // NAudio 3 still ships the proven WasapiOut playback API.

namespace InterviewPilot.Services;

/// <summary>
/// Plays synthesized WAV sentences to one selected render endpoint using WASAPI.
/// The queue can be cleared instantly for barge-in.
/// </summary>
public sealed class ReplyPlaybackService : IDisposable
{
    private readonly MMDevice _device;
    private readonly BlockingCollection<byte[]> _queue = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _worker;
    private WasapiOut? _current;
    private volatile bool _isSpeaking;
    private volatile bool _muted;
    private volatile bool _disposed;
    private bool _disposedDevice;
    private int _stopVersion;

    public event Action<bool>? SpeakingChanged;

    public event Action<string>? PlaybackError;

    public bool IsSpeaking => _isSpeaking;

    public string DeviceName { get; }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            if (value) StopAndClear();
        }
    }

    public ReplyPlaybackService(string deviceId, string deviceName)
    {
        _device = AudioDeviceService.OpenDevice(deviceId)
                  ?? throw new InvalidOperationException("The selected reply device is no longer available.");
        DeviceName = deviceName;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Assistant reply playback"
        };
        _worker.Start();
    }

    public void Enqueue(byte[] wav)
    {
        if (_disposed || _muted || wav.Length == 0) return;
        try
        {
            _queue.Add(wav);
        }
        catch (ObjectDisposedException)
        {
            // The service was disposed while a sentence was being queued.
        }
        catch (InvalidOperationException)
        {
            // The queue was completed during shutdown.
        }
    }

    public void StopAndClear()
    {
        try
        {
            while (_queue.TryTake(out _)) { }
        }
        catch (ObjectDisposedException)
        {
            // Shutdown has already disposed the queue.
        }

        WasapiOut? current;
        lock (_gate)
        {
            // Bumping the version closes the race where the worker has already picked
            // up a sentence but has not started its WasapiOut yet.
            Interlocked.Increment(ref _stopVersion);
            current = _current;
        }

        try { current?.Stop(); } catch { }
        SetSpeaking(false);
    }

    public async Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_disposed)
        {
            int queued;
            try
            {
                queued = _queue.Count;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!_isSpeaking && queued == 0) return;

            try
            {
                await Task.Delay(80, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            byte[]? wav;
            try
            {
                if (!_queue.TryTake(out wav, 200, _cts.Token))
                {
                    if (_queue.Count == 0) SetSpeaking(false);
                    continue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // CompleteAdding was called while the worker was waiting.
                break;
            }

            if (_muted) continue;

            var version = Volatile.Read(ref _stopVersion);
            SetSpeaking(true);
            try
            {
                PlayOne(wav, version);
            }
            catch (Exception ex)
            {
                PlaybackError?.Invoke($"Could not play the assistant reply: {ex.Message}");
            }
        }

        SetSpeaking(false);
    }

    private void PlayOne(byte[] wav, int version)
    {
        using var stream = new MemoryStream(wav, writable: false);
        using var reader = new WaveFileReader(stream);
        using var output = new WasapiOut(_device, AudioClientShareMode.Shared, false, 100);
        using var stopped = new ManualResetEventSlim(false);

        output.PlaybackStopped += (_, _) => stopped.Set();

        try
        {
            lock (_gate)
            {
                // StopAndClear may have run after the worker dequeued this sentence.
                if (version != Volatile.Read(ref _stopVersion)) return;

                _current = output;
                output.Init(reader);
                output.Play();
            }

            stopped.Wait();
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_current, output)) _current = null;
            }

            try { output.Stop(); } catch { }
        }
    }

    private void SetSpeaking(bool value)
    {
        if (_isSpeaking == value) return;
        _isSpeaking = value;
        SpeakingChanged?.Invoke(value);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopAndClear();
        try { _queue.CompleteAdding(); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _worker.Join(1500); } catch { }

        if (!_disposedDevice)
        {
            _disposedDevice = true;
            try { _device.Dispose(); } catch { }
        }

        _cts.Dispose();
        _queue.Dispose();
    }
}
