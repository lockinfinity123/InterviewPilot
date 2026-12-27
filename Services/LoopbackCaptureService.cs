using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // NAudio 3 still ships the proven device-level WASAPI loopback capture API.

namespace InterviewPilot.Services;

/// <summary>
/// Captures Windows playback (WASAPI loopback) from one render endpoint and
/// produces 16 kHz, 16-bit, mono PCM suitable for streaming speech recognition.
/// No physical microphone is required.
/// </summary>
public sealed class LoopbackCaptureService : IDisposable
{
    private const int TargetSampleRate = 16000;
    private readonly MMDevice _device;
    private WasapiLoopbackCapture? _capture;
    private BufferedWaveProvider? _buffer;
    private IWaveProvider? _to16Bit;
    private Thread? _pumpThread;
    private CancellationTokenSource? _cts;
    private volatile bool _running;
    private double _smoothedLevel;
    private long _lastLevelMs;
    private bool _disposed;

    public string DeviceName { get; }

    public event Action<byte[], int>? PcmAvailable;

    public event Action<double>? LevelChanged;

    public event Action<string>? CaptureError;

    public LoopbackCaptureService(MMDevice device, string deviceName)
    {
        _device = device;
        DeviceName = deviceName;
    }

    public void Start()
    {
        if (_running) return;

        _cts = new CancellationTokenSource();
        _capture = new WasapiLoopbackCapture(_device);
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        _buffer = new BufferedWaveProvider(_capture.WaveFormat, TimeSpan.FromSeconds(2))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = false
        };

        var mono = new RawMonoFloatProvider(_buffer);
        ISampleProvider resampled = mono.WaveFormat.SampleRate == TargetSampleRate
            ? mono
            : new WdlResamplingSampleProvider(mono, TargetSampleRate);

        _to16Bit = new SampleToWaveProvider16(resampled);

        _running = true;
        _pumpThread = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "WASAPI loopback PCM pump"
        };
        _pumpThread.Start();

        try
        {
            _capture.StartRecording();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_running || _buffer is null || e.BytesRecorded <= 0) return;
        try
        {
            _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        catch
        {
            // Buffer can be disposed while a final callback is in flight.
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null && _running)
        {
            CaptureError?.Invoke(e.Exception.Message);
        }
    }

    private void PumpLoop()
    {
        var output = new byte[3200]; // 100 ms at 16 kHz mono 16-bit.
        var token = _cts?.Token ?? CancellationToken.None;

        while (_running && !token.IsCancellationRequested)
        {
            try
            {
                var provider = _to16Bit;
                if (provider is null) break;

                var read = provider.Read(output.AsSpan());
                read -= read % 2;
                if (read <= 0)
                {
                    Thread.Sleep(8);
                    continue;
                }

                PcmAvailable?.Invoke(output, read);
                UpdateLevel(output, read);
            }
            catch (Exception ex)
            {
                if (_running) CaptureError?.Invoke($"Audio conversion failed: {ex.Message}");
                break;
            }
        }
    }

    private void UpdateLevel(byte[] buffer, int count)
    {
        if (count < 2) return;

        double sum = 0;
        var samples = count / 2;
        for (var i = 0; i < count; i += 2)
        {
            short sample = BitConverter.ToInt16(buffer, i);
            sum += (double)sample * sample;
        }

        var rms = Math.Sqrt(sum / samples) / 32768.0;
        _smoothedLevel = _smoothedLevel * 0.72 + rms * 0.28;

        var now = Environment.TickCount64;
        if (now - _lastLevelMs < 50) return;
        _lastLevelMs = now;
        LevelChanged?.Invoke(Math.Clamp(_smoothedLevel, 0, 1));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        try { _cts?.Cancel(); } catch { }

        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            try { _capture.StopRecording(); } catch { }
        }

        try { _pumpThread?.Join(1500); } catch { }
        try { _capture?.Dispose(); } catch { }

        _to16Bit = null;
        _buffer = null;
        _capture = null;
        _pumpThread = null;

        try { _device.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
