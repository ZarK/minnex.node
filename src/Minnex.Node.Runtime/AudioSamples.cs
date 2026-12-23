using System.Text;

namespace Minnex.Node.Runtime;

/// <summary>Sound as the speech models take it: mono samples from -1 to 1.</summary>
public static class AudioSamples
{
    private const int LowestRate = 4000;
    private const int HighestRate = 192000;

    /// <summary>The samples of a WAV file, mixed to mono, and their rate. Other formats need a decoder that Node does not carry.</summary>
    public static (float[] Samples, int Rate) ReadWav(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[..4].SequenceEqual("RIFF"u8) || !file.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("The audio is not a WAV file.");
        int format = 0, channels = 0, rate = 0, bits = 0;
        for (long next = 12; next + 8 <= file.Length;)
        {
            var at = (int)next;
            // A stream of unknown length has a size near 4 GB: its data goes to the end of the file.
            var size = BitConverter.ToUInt32(file.Slice(at + 4, 4));
            var body = at + 8;
            if (file.Slice(at, 4).SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > file.Length) throw new InvalidDataException("The WAV file is damaged.");
                format = BitConverter.ToUInt16(file.Slice(body, 2));
                channels = BitConverter.ToUInt16(file.Slice(body + 2, 2));
                rate = BitConverter.ToInt32(file.Slice(body + 4, 4));
                bits = BitConverter.ToUInt16(file.Slice(body + 14, 2));
                // WAVE_FORMAT_EXTENSIBLE names the real format at the start of its sub-format.
                if (format == 0xFFFE && size >= 26 && body + 26 <= file.Length) format = BitConverter.ToUInt16(file.Slice(body + 24, 2));
            }
            else if (file.Slice(at, 4).SequenceEqual("data"u8))
            {
                if (rate == 0 || channels <= 0) throw new InvalidDataException("The WAV file has no format before its data.");
                if (rate is < LowestRate or > HighestRate) throw new InvalidDataException($"A sample rate of {rate} is not read; it must be {LowestRate} to {HighestRate}.");
                return (Mono(file.Slice(body, (int)Math.Min(size, file.Length - body)), format, channels, bits), rate);
            }
            next = body + (long)size + (size & 1);
        }
        throw new InvalidDataException("The WAV file has no data.");
    }

    static float[] Mono(ReadOnlySpan<byte> data, int format, int channels, int bits)
    {
        var bytes = bits / 8;
        Func<int, float> sample;
        var copy = data.ToArray();
        switch (format, bits)
        {
            case (1, 16):
                sample = at => BitConverter.ToInt16(copy, at) / 32768f;
                break;
            case (1, 24):
                sample = at => ((copy[at] << 8 | copy[at + 1] << 16 | copy[at + 2] << 24) >> 8) / 8388608f;
                break;
            case (1, 32):
                sample = at => BitConverter.ToInt32(copy, at) / 2147483648f;
                break;
            case (3, 32):
                sample = at => BitConverter.ToSingle(copy, at);
                break;
            default:
                throw new InvalidDataException($"WAV format {format} with {bits} bits is not read.");
        }
        var frames = copy.Length / (bytes * channels);
        var mono = new float[frames];
        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            for (var channel = 0; channel < channels; channel++) sum += sample((frame * channels + channel) * bytes);
            mono[frame] = sum / channels;
        }
        return mono;
    }

    /// <summary>Samples at another rate. Going down, each new sample averages the old ones that it stands for.</summary>
    public static float[] Resample(float[] samples, int from, int to)
    {
        if (from == to) return samples;
        var step = (double)from / to;
        var result = new float[(int)(samples.Length / step)];
        for (var i = 0; i < result.Length; i++)
        {
            var center = i * step;
            if (step <= 1)
            {
                var low = (int)center;
                var high = Math.Min(low + 1, samples.Length - 1);
                var part = (float)(center - low);
                result[i] = samples[low] * (1 - part) + samples[high] * part;
                continue;
            }
            var first = (int)center;
            var last = Math.Min(samples.Length, (int)Math.Ceiling(center + step));
            var sum = 0f;
            for (var at = first; at < last; at++) sum += samples[at];
            result[i] = sum / Math.Max(1, last - first);
        }
        return result;
    }

    /// <summary>The header of a 16-bit mono WAV stream of unknown length: the sizes say "to the end".</summary>
    public static byte[] WavHeader(int rate, uint dataBytes = uint.MaxValue - 36)
    {
        using var stream = new MemoryStream(44);
        using var w = new BinaryWriter(stream, Encoding.ASCII);
        w.Write("RIFF"u8);
        w.Write(dataBytes + 36);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(dataBytes);
        w.Flush();
        return stream.ToArray();
    }

    public static byte[] Pcm16(ReadOnlySpan<float> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), (short)Math.Clamp(samples[i] * 32767f, -32768f, 32767f));
        return bytes;
    }
}
