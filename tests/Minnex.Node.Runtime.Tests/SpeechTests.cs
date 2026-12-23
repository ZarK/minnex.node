using System.Text;
using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

/// <summary>The parts of speech that need no model: sound files, sentences, numbers, and spelling.</summary>
public sealed class SpeechTests
{
    private static byte[] Wav(short bits, short format, short channels, int rate, byte[] data)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.ASCII);
        w.Write("RIFF"u8);
        w.Write(36 + data.Length);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write(format);
        w.Write(channels);
        w.Write(rate);
        w.Write(rate * channels * bits / 8);
        w.Write((short)(channels * bits / 8));
        w.Write(bits);
        w.Write("data"u8);
        w.Write(data.Length);
        w.Write(data);
        w.Flush();
        return stream.ToArray();
    }

    [Fact]
    public void A_wav_file_is_read_to_mono()
    {
        var (samples, rate) = AudioSamples.ReadWav(Wav(16, 1, 2, 8000, AudioSamples.Pcm16([0.5f, -0.5f, 0.25f, 0.25f])));
        Assert.Equal(8000, rate);
        Assert.Equal(2, samples.Length);
        Assert.Equal(0f, samples[0], 3);
        Assert.Equal(0.25f, samples[1], 3);
    }

    [Theory]
    [InlineData("not audio at all")]
    [InlineData("RIFFxxxxWAVEdata")]
    public void What_is_no_wav_file_is_refused(string text) =>
        Assert.Throws<InvalidDataException>(() => AudioSamples.ReadWav(Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void An_unknown_format_is_refused() =>
        Assert.Throws<InvalidDataException>(() => AudioSamples.ReadWav(Wav(8, 1, 1, 8000, [1, 2, 3])));

    [Theory]
    [InlineData(1)]
    [InlineData(-8000)]
    [InlineData(1000000)]
    public void A_sample_rate_that_no_sound_has_is_refused(int rate) =>
        Assert.Throws<InvalidDataException>(() => AudioSamples.ReadWav(Wav(16, 1, 1, rate, [0, 0, 0, 0])));

    [Fact]
    public void A_chunk_larger_than_the_file_is_refused()
    {
        var file = Wav(16, 1, 1, 8000, [0, 0]);
        "junk"u8.CopyTo(file.AsSpan(36));
        BitConverter.TryWriteBytes(file.AsSpan(40), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => AudioSamples.ReadWav(file));
    }

    [Fact]
    public void A_stream_of_unknown_length_is_read_to_its_end()
    {
        var (samples, rate) = AudioSamples.ReadWav([.. AudioSamples.WavHeader(24000), .. new byte[100]]);
        Assert.Equal(24000, rate);
        Assert.Equal(50, samples.Length);
    }

    [Fact]
    public void Resampling_keeps_the_length_of_the_sound()
    {
        var second = new float[8000];
        Assert.Equal(16000, AudioSamples.Resample(second, 8000, 16000).Length);
        Assert.Equal(4000, AudioSamples.Resample(second, 8000, 4000).Length);
        Assert.Same(second, AudioSamples.Resample(second, 8000, 8000));
    }

    [Fact]
    public void The_stream_header_says_sixteen_bit_mono()
    {
        var header = AudioSamples.WavHeader(24000, 100);
        var (samples, rate) = AudioSamples.ReadWav([.. header, .. new byte[100]]);
        Assert.Equal(44, header.Length);
        Assert.Equal(24000, rate);
        Assert.Equal(50, samples.Length);
    }

    [Fact]
    public void Text_is_spoken_in_sentences_and_a_long_sentence_in_clauses()
    {
        Assert.Equal(["Hello there.", "How are you?"], KokoroVoice.Sentences("Hello there.  How are you?"));
        var clauses = KokoroVoice.Sentences("The quick brown fox jumps over the lazy dog, and then it rests beside the river.").ToArray();
        Assert.Equal(["The quick brown fox jumps over the lazy dog,", "and then it rests beside the river."], clauses);
        Assert.Single(KokoroVoice.Sentences("Yes, of course."));
    }

    [Theory]
    [InlineData(0, "zero")]
    [InlineData(13, "thirteen")]
    [InlineData(42, "forty two")]
    [InlineData(100, "one hundred")]
    [InlineData(2026, "two thousand twenty six")]
    [InlineData(1000001, "one million one")]
    public void Numbers_are_said_out(long number, string words) => Assert.Equal(words, string.Join(' ', KokoroVoice.NumberWords(number)));

    [Fact]
    public void An_unknown_word_is_read_by_its_spelling()
    {
        Assert.Equal("mˈɪnnɛks", KokoroVoice.Spelled("minnex"));
        Assert.Equal("ʃˈip", KokoroVoice.Spelled("sheep"));
        Assert.Equal("ɡlˈɪmp", KokoroVoice.Spelled("glimpe"));
    }
}
