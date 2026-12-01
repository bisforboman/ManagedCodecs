using ManagedCodecs.Containers;
using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// Decodes the Opus track of every sample with a name.opus.f32 reference (libopus's float output through FFmpeg, every
/// packet whole) and name.opus.trim.f32 (the pre-skip dropped, as FFmpeg gives it), and compares sample values. Samples
/// with hybrid packets (libopus's default application at speech rates) wait for slice 3.
/// </summary>
/// <remarks>
/// Both decoders are float implementations of one normative algorithm, whose integer decisions (energies' quantization,
/// allocation, PVQ) read the same bits: they differ only in rounding, and the FFT's and MDCT's factorization. The
/// references are 16-bit values (Ubuntu's libopus 1.4 through FFmpeg 6.1: every one is a multiple of 1/32768), so the
/// tolerance is one 16-bit step: every sample measured 2^-16, the references' own rounding, plus about 1e-7 (2026-11-29).
/// A wrong table entry or band edge shows at 1e-2 and above.
/// </remarks>
public class OpusConformanceTests
{
    private const double Tolerance = 1.0 / (1 << 15);

    public static TheoryData<string> Samples() => new(TestSamples.WithReference(".opus.f32").Where(IsDecodable));

    public static TheoryData<string> TrimmedSamples() => new(TestSamples.WithReference(".opus.trim.f32").Where(IsDecodable));

    /// <summary>Every packet decoded whole: every sample as libopus's, no more and no fewer.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesLibopus(string sampleName)
    {
        var reference = File.ReadAllBytes(TestSamples.ReferenceOf(sampleName, ".opus.f32"));
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio!;
        Assert.Equal(CodecIds.Opus, audio.Codec);
        var decoder = new OpusDecoder(audio);

        int position = 0;
        double worst = 0;
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            var decoded = decoder.Decode(packet.Data.Span);
            worst = Math.Max(worst, Compare(reference, decoded, position, decoder.Channels));
            position += decoded.SampleCount;
        }

        Assert.Equal(reference.Length / 4 / decoder.Channels, position);
        Assert.True(worst <= Tolerance, $"The largest difference from libopus is {worst:g3}.");
    }

    /// <summary><see cref="OpusDecoder.Decode(Packet)"/>: the container's pre-skip dropped, as FFmpeg gives it.</summary>
    [Theory]
    [MemberData(nameof(TrimmedSamples))]
    public void MatchesLibopusTrimmed(string sampleName)
    {
        var reference = File.ReadAllBytes(TestSamples.ReferenceOf(sampleName, ".opus.trim.f32"));
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio!;
        var decoder = new OpusDecoder(audio);

        int position = 0;
        double worst = 0;
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            var decoded = decoder.Decode(packet);
            worst = Math.Max(worst, Compare(reference, decoded, position, decoder.Channels));
            position += decoded.SampleCount;
        }

        Assert.Equal(reference.Length / 4 / decoder.Channels, position);
        Assert.True(worst <= Tolerance, $"The largest difference from libopus is {worst:g3}.");
    }

    /// <summary>Whether every packet of a sample's Opus track is CELT (TOC configurations 16 to 31).</summary>
    /// <summary>Whether a sample's packets are CELT or SILK only: hybrid ones wait for slice 3.</summary>
    internal static bool IsDecodable(string sampleName)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio;
        return audio is not null && audio.Codec == CodecIds.Opus
            && demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex).All(p => p.Data.Length == 0 || p.Data.Span[0] >> 3 is < 12 or >= 16);
    }

    /// <summary>The largest difference of <paramref name="frame"/> from the reference's samples at <paramref name="position"/>.</summary>
    private static double Compare(byte[] reference, AudioFrame frame, int position, int channels)
    {
        double worst = 0;
        int available = (reference.Length / 4 / channels) - position;
        for (int i = 0; i < Math.Min(frame.SampleCount, available); i++)
        {
            for (int c = 0; c < channels; c++)
            {
                float expected = BitConverter.ToSingle(reference, 4 * (((position + i) * channels) + c));
                worst = Math.Max(worst, Math.Abs(frame.Samples[c][i] - expected));
            }
        }

        return worst;
    }
}
