using NAudio.Wave;

namespace InterviewPilot.Services;

internal enum RawSampleEncoding
{
    Pcm8,
    Pcm16,
    Pcm24,
    Pcm32,
    Float32
}

/// <summary>
/// Decodes the WASAPI capture format (usually 32-bit float, stereo) into mono
/// IEEE-float samples so it can be resampled to 16 kHz for speech recognition.
/// </summary>
internal sealed class RawMonoFloatProvider : ISampleProvider
{
    private readonly IWaveProvider _source;
    private readonly int _channels;
    private readonly int _blockAlign;
    private readonly int _bytesPerSample;
    private readonly RawSampleEncoding _encoding;
    private byte[] _buffer = Array.Empty<byte>();

    public WaveFormat WaveFormat { get; }

    public RawMonoFloatProvider(IWaveProvider source)
    {
        _source = source;
        var sourceFormat = source.WaveFormat;
        _channels = Math.Max(1, sourceFormat.Channels);
        _blockAlign = Math.Max(1, sourceFormat.BlockAlign);
        _bytesPerSample = Math.Max(1, _blockAlign / _channels);
        _encoding = DetectEncoding(sourceFormat);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sourceFormat.SampleRate, 1);
    }

    public int Read(float[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public int Read(Span<float> buffer)
    {
        if (buffer.Length == 0) return 0;

        var bytesNeeded = buffer.Length * _blockAlign;
        if (_buffer.Length < bytesNeeded) _buffer = new byte[bytesNeeded];

        var bytesRead = _source.Read(_buffer.AsSpan(0, bytesNeeded));
        var frames = bytesRead / _blockAlign;

        for (var frame = 0; frame < frames; frame++)
        {
            var frameOffset = frame * _blockAlign;
            float sum = 0;

            for (var channel = 0; channel < _channels; channel++)
            {
                var p = frameOffset + channel * _bytesPerSample;
                sum += DecodeSample(p);
            }

            buffer[frame] = Math.Clamp(sum / _channels, -1f, 1f);
        }

        return frames;
    }

    private float DecodeSample(int p)
    {
        return _encoding switch
        {
            RawSampleEncoding.Float32 => BitConverter.ToSingle(_buffer, p),
            RawSampleEncoding.Pcm16 => BitConverter.ToInt16(_buffer, p) / 32768f,
            RawSampleEncoding.Pcm24 => Decode24(p),
            RawSampleEncoding.Pcm32 => BitConverter.ToInt32(_buffer, p) / 2147483648f,
            RawSampleEncoding.Pcm8 => (_buffer[p] - 128) / 128f,
            _ => 0f
        };
    }

    private float Decode24(int p)
    {
        var value = _buffer[p] | (_buffer[p + 1] << 8) | (_buffer[p + 2] << 16);
        if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
        return value / 8388608f;
    }

    private static RawSampleEncoding DetectEncoding(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return RawSampleEncoding.Float32;
        }

        if (format.Encoding == WaveFormatEncoding.Extensible)
        {
            if (format is WaveFormatExtensible extensible)
            {
                if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT)
                {
                    return RawSampleEncoding.Float32;
                }

                if (extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM)
                {
                    return extensible.BitsPerSample switch
                    {
                        8 => RawSampleEncoding.Pcm8,
                        16 => RawSampleEncoding.Pcm16,
                        24 => RawSampleEncoding.Pcm24,
                        32 => RawSampleEncoding.Pcm32,
                        _ => throw new NotSupportedException(
                            $"Unsupported capture format: {format.Encoding}, {format.BitsPerSample} bits, {format.Channels} channel(s).")
                    };
                }
            }

            if (format.BitsPerSample == 32)
            {
                // A few drivers do not populate the extensible GUID. Shared-mode WASAPI
                // mix formats are normally IEEE float in that case.
                return RawSampleEncoding.Float32;
            }
        }

        return format.BitsPerSample switch
        {
            8 => RawSampleEncoding.Pcm8,
            16 => RawSampleEncoding.Pcm16,
            24 => RawSampleEncoding.Pcm24,
            32 => RawSampleEncoding.Pcm32,
            _ => throw new NotSupportedException(
                $"Unsupported capture format: {format.Encoding}, {format.BitsPerSample} bits, {format.Channels} channel(s).")
        };
    }
}
