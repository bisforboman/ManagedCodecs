using ManagedCodecs.Containers;
using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// Decodes the Opus track of every sample with a name.opus.f32 reference (libopus's float output through FFmpeg, every
/// packet whole) and name.opus.trim.f32 (the pre-skip dropped, as FFmpeg gives it), and compares sample values.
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

    public static TheoryData<string> Samples() => new(TestSamples.WithReference(".opus.f32").Where(IsOpus));

    public static TheoryData<string> TrimmedSamples() => new(TestSamples.WithReference(".opus.trim.f32").Where(IsOpus));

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

    /// <summary>
    /// A chained Ogg file (Ogg Opus files one after another, RFC 3533 4) as opusdec decodes it: each link afresh with its
    /// own <c>OpusHead</c>, its pre-skip dropped and its end trimmed, in the first link's channels (a mono link after a
    /// stereo one in both, as opusdec's <c>--force-stereo</c> gives it; a stereo one after a mono one mixed down, as
    /// libopus's mono decoder does), the links' audio one after the other with continuous times. So the reference is each
    /// link's own name.opus.trim.f32 (opusdec 0.2's output for such a chain was measured to be the links' libopus output
    /// concatenated, within 1.5e-5). FFmpeg is no reference here: it keeps one decoder across links, which glitches at
    /// each join.
    /// </summary>
    [Theory]
    [InlineData("opus-ogg-stereo.opus", "opus-ogg-mono.opus")]
    [InlineData("opus-ogg-mono.opus", "opus-ogg-stereo.opus")]
    [InlineData("opus-ogg-stereo.opus", "opus-ogg-120ms.opus", "opus-ogg-stereo.opus")]
    public void ChainedLinksDecodeAsEachAlone(params string[] links)
    {
        if (!links.All(link => File.Exists(TestSamples.ReferenceOf(link, ".opus.trim.f32"))))
        {
            return;
        }

        var file = links.SelectMany(link => File.ReadAllBytes(TestSamples.PathOf(link))).ToArray();
        using var demuxer = Demuxer.Open(new MemoryStream(file));
        var decoder = new OpusDecoder(demuxer.Audio!);
        int channels = decoder.Channels;

        // Each link's reference in the first link's channels.
        var reference = new List<float>();
        foreach (var link in links)
        {
            var bytes = File.ReadAllBytes(TestSamples.ReferenceOf(link, ".opus.trim.f32"));
            using var alone = Demuxer.Open(TestSamples.PathOf(link));
            int width = alone.Audio!.Channels;
            for (int i = 0; i < bytes.Length / 4 / width; i++)
            {
                float left = BitConverter.ToSingle(bytes, 4 * i * width);
                float right = width == 2 ? BitConverter.ToSingle(bytes, (4 * i * width) + 4) : left;
                if (channels == 2)
                {
                    reference.Add(left);
                    reference.Add(right);
                }
                else
                {
                    reference.Add((left + right) / 2);
                }
            }
        }

        var expected = reference.SelectMany(BitConverter.GetBytes).ToArray();
        int position = 0;
        double worst = 0;
        long next = 0;
        foreach (var packet in demuxer.ReadPackets())
        {
            var decoded = decoder.Decode(packet);
            Assert.Equal(channels, decoded.Channels);
            if (decoded.SampleCount > 0)
            {
                Assert.Equal(next, decoded.Pts);
                next = decoded.Pts + decoded.SampleCount;
            }

            worst = Math.Max(worst, Compare(expected, decoded, position, channels));
            position += decoded.SampleCount;
        }

        Assert.Equal(reference.Count / channels, position);
        Assert.True(worst <= Tolerance, $"The largest difference from libopus is {worst:g3}.");
    }

    /// <summary>Whether a sample's audio is Opus.</summary>
    internal static bool IsOpus(string sampleName)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        return demuxer.Audio?.Codec == CodecIds.Opus;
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
