using ManagedCodecs.Aac;
using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Aac;

/// <summary>
/// HE-AAC decoded with spectral band replication against FFmpeg's output (name.sbr.f32: at the SBR rate, without the
/// encoder delay of an MP4 file's iTunSMPB tag, a mono stream in stereo).
/// </summary>
/// <remarks>
/// <para>
/// FFmpeg runs SBR in single precision, and the HF generator's prediction coefficients solve a 2x2 system that is
/// nearly singular where a subband holds one sinusoid (as the samples' test tones do): there FFmpeg's coefficients, and
/// so its output, move by up to about 5e-3 of the signal's peak around noise bursts, as much as this decoder's own output
/// moves when the coefficients are computed in single precision instead (the same frames, the same size). Elsewhere the
/// two agree to about 1e-6. So the comparison bounds the largest difference loosely (1e-2 of the channel's peak, or of
/// full scale) and the mean one tightly: a wrong formula, even a small one, moves the output in every frame it touches. An LFE, which SBR leaves without a high band, goes through
/// the QMF banks alone and agrees to 1e-6.
/// </para>
/// <para>
/// Parametric stereo (HE-AAC v2) comes out as stereo, as FFmpeg's does, and is held to the same bounds (it agrees to
/// about 5e-4 at most, 7e-6 on average, with phase parameters too); its mean is held tighter, since a decay slope of 0.06 instead of 0.05 stays
/// within the SBR bound.
/// </para>
/// </remarks>
public class SbrConformanceTests
{
    private const double MaxTolerance = 1e-2;
    private const double MeanTolerance = 1e-4;

    // Parametric stereo agrees to 3e-6 on average; a decay slope of 0.06 instead of 0.05 gives 1e-4.
    private const double ParametricStereoMeanTolerance = 2e-5;
    private const double QmfOnlyTolerance = 1e-6;

    public static TheoryData<string> Samples() => new(TestSamples.WithReference(".sbr.f32"));

    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpeg(string sampleName)
    {
        var bytes = File.ReadAllBytes(TestSamples.ReferenceOf(sampleName, ".sbr.f32"));
        var reference = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, reference, 0, bytes.Length);

        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio!;
        var decoder = new AacDecoder(audio);
        int channels = decoder.Channels;
        if (sampleName.EndsWith(".mp4", StringComparison.Ordinal))
        {
            // The config signals SBR, so the track reports the output's rate, as FFmpeg does.
            Assert.Equal(decoder.SampleRate, audio.SampleRate);
            Assert.Equal(decoder.Channels, audio.Channels);
        }

        int referenceChannels = channels == 1 ? 2 : channels; // FFmpeg's mono HE-AAC is stereo
        bool downsampled = sampleName.Contains("downsampled", StringComparison.Ordinal);
        if (downsampled)
        {
            Assert.Equal(44100, decoder.SampleRate); // the core's, which the config also gives SBR
        }

        var worst = new double[channels];
        var sum = new double[channels];
        var peak = new double[channels];
        int position = 0;
        int packets = 0;
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            var decoded = decoder.Decode(packet);
            packets++;
            Assert.Equal(decoder.SampleRate, decoded.SampleRate);
            if (downsampled && !packet.Discard)
            {
                // At the core's rate: 1024 samples a frame, less what the start trims.
                Assert.True(decoded.SampleCount <= 1024);
            }

            for (int i = 0; i < decoded.SampleCount; i++)
            {
                int offset = (position + i) * referenceChannels;
                Assert.True(offset < reference.Length, $"More samples than FFmpeg's {reference.Length / referenceChannels}.");
                for (int c = 0; c < channels; c++)
                {
                    double diff = Math.Abs(reference[offset + c] - decoded.Samples[c][i]);
                    worst[c] = Math.Max(worst[c], diff);
                    sum[c] += diff;
                    peak[c] = Math.Max(peak[c], Math.Abs(reference[offset + c]));
                }
            }

            position += decoded.SampleCount;
        }

        Assert.Equal(reference.Length / referenceChannels, position);
        var stats = decoder.Statistics;
        for (int c = 0; c < channels; c++)
        {
            Assert.True(worst[c] <= MaxTolerance * Math.Max(1, peak[c]), $"Channel {c}: off by up to {worst[c]:E3} (peak {peak[c]:F3}).");
            Assert.True(sum[c] / position <= (channels == 2 && decoder.Statistics.PsAppliedFrames > 0 ? ParametricStereoMeanTolerance : MeanTolerance), $"Channel {c}: off by {sum[c] / position:E3} on average.");
        }

        if (sampleName.StartsWith("heaacv2", StringComparison.Ordinal))
        {
            // A mono core made stereo, every frame by its own parameters, transients ducked.
            Assert.Equal(2, channels);
            Assert.Equal(stats.PsFrames, stats.PsAppliedFrames);
            Assert.Equal(packets, stats.PsAppliedFrames);
            Assert.True(stats.PsDuckedSlots > 0, "No transients ducked.");

            // Rb from the first header on: a frame before it is mixed with the defaults (ICC 0, rho 1, where Ra and Rb agree).
            if (sampleName.Contains("-rb", StringComparison.Ordinal))
            {
                Assert.InRange(stats.PsRbFrames, stats.PsAppliedFrames - 1, stats.PsAppliedFrames);
            }
            else
            {
                Assert.Equal(0, stats.PsRbFrames);
            }

            // The 34-band sample: after its first 8 frames with envelopes in 20 bands (and the encoder's 2 before them), 8 of
            // every 32 in 20, the rest in 34, switching 4 times; FFmpeg processes the same 48 frames in 34 bands.
            bool is34 = sampleName.Contains("-34", StringComparison.Ordinal);
            Assert.Equal(is34 ? 48 : 0, stats.Ps34Frames);
            Assert.Equal(is34 ? 4 : 0, stats.PsLayoutSwitches);

            // Phase parameters in every frame of the IPD sample but its first (the encoder's, without envelopes or
            // extension), none elsewhere.
            Assert.Equal(sampleName.Contains("-ipd", StringComparison.Ordinal) ? stats.PsFrames - 1 : 0, stats.PsIpdOpdFrames);
        }

        if (channels == 1)
        {
            for (int i = 0; i < reference.Length; i += 2)
            {
                Assert.Equal(reference[i], reference[i + 1]);
            }
        }

        if (sampleName.Contains("5.1", StringComparison.Ordinal))
        {
            Assert.True(worst[3] <= QmfOnlyTolerance, $"LFE: off by up to {worst[3]:E3}.");
        }

        Assert.True(stats.SbrChirpBands > 0, "The HF generator never filtered.");
        Assert.True(stats.SbrLimitedGains > 0, "The limiter never cut a gain.");
        if (sampleName.Contains("header2", StringComparison.Ordinal))
        {
            // The header's second part, with settings other than the defaults.
            Assert.True(stats.SbrSmoothedEnvelopes > 0, "No gains smoothed over time.");
            Assert.True(stats.SbrUninterpolatedHeaders > 0, "No headers without frequency interpolation.");
            Assert.Equal((1 << 3, 1 << 0), (stats.SbrLimiterBands, stats.SbrLimiterGains));
        }
        else
        {
            Assert.Equal((0, 1 << 2, 1 << 2), (stats.SbrSmoothedEnvelopes, stats.SbrLimiterBands, stats.SbrLimiterGains));
        }

        if (sampleName.Contains("stereo-44k", StringComparison.Ordinal))
        {
            Assert.True(stats.SbrTransientEnvelopes > 0, "No transient envelopes.");
            Assert.True(stats.SbrSinusoids > 0, "No sinusoids added.");
        }
    }

    /// <summary>
    /// Decoding with <see cref="AacDecoder.Threads"/> gives the samples of decoding on one thread, to the bit, and the
    /// same counts of the tools used: each channel goes through the filterbank and SBR with state of its own, so no
    /// channel reads another's work and no ordering between them can show (unlike H.264's frame threading, which needs
    /// random delays to make races show).
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void ThreadsGiveTheSameSamples(string sampleName)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio!;
        var one = new AacDecoder(audio);
        var four = new AacDecoder(audio) { Threads = 4 };
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            var expected = one.Decode(packet);
            var actual = four.Decode(packet);
            for (int c = 0; c < expected.Channels; c++)
            {
                Assert.Equal(expected.Samples[c].Select(BitConverter.SingleToInt32Bits), actual.Samples[c].Select(BitConverter.SingleToInt32Bits));
            }
        }

        var (s1, s4) = (one.Statistics, four.Statistics);
        Assert.Equal(
            (s1.SbrChirpBands, s1.SbrTransientEnvelopes, s1.SbrSmoothedEnvelopes, s1.SbrSinusoids, s1.SbrLimitedGains, s1.SbrFrames),
            (s4.SbrChirpBands, s4.SbrTransientEnvelopes, s4.SbrSmoothedEnvelopes, s4.SbrSinusoids, s4.SbrLimitedGains, s4.SbrFrames));
    }

    /// <summary>
    /// The decoder has no Flush to end its threads with: they end by themselves soon after its last frame, and are no more
    /// than the channels, or the processors, have work for.
    /// </summary>
    [Fact]
    public void ThreadsEndSoonAfterTheLastFrame()
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf("heaac-stereo-44k.mp4"));
        var decoder = new AacDecoder(demuxer.Audio!) { Threads = 8 };
        foreach (var packet in demuxer.ReadPackets())
        {
            decoder.Decode(packet);
            Assert.InRange(decoder.LiveThreads, 0, Math.Min(2, Environment.ProcessorCount) - 1);
        }

        Assert.True(SpinWait.SpinUntil(() => decoder.LiveThreads == 0, TimeSpan.FromSeconds(1.5)), "The threads did not end.");
    }
}
