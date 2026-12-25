namespace ManagedCodecs;

/// <summary>Decoded audio: one array of 32-bit float samples per channel, nominally in [-1, 1].</summary>
/// <remarks>Samples are not clipped; values slightly outside [-1, 1] are kept as decoded.</remarks>
public sealed class AudioFrame
{
    /// <summary>A frame of <paramref name="channels"/> channels of <paramref name="sampleCount"/> samples each, all 0.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The rate or channel count is not positive, or the sample count is negative.</exception>
    public AudioFrame(int sampleRate, int channels, int sampleCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);

        SampleRate = sampleRate;
        Samples = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            Samples[c] = new float[sampleCount];
        }
    }

    /// <summary>Samples per second (per channel).</summary>
    public int SampleRate { get; }

    /// <summary>Number of channels, in the order the decoder gives them (AAC: as FFmpeg orders them).</summary>
    public int Channels => Samples.Length;

    /// <summary>Samples per channel in this frame.</summary>
    public int SampleCount => Samples[0].Length;

    /// <summary>Samples[channel][index].</summary>
    public float[][] Samples { get; }

    /// <summary>
    /// Presentation timestamp of the first sample, in the stream's time base: the packet's, moved by the samples the
    /// decoder dropped from its start (priming, as the container says); 0 for frames decoded without a packet.
    /// </summary>
    public long Pts { get; set; }

    /// <summary>
    /// Which speaker each channel is, as WAVE's channel mask (bit 0 front left, 1 front right, 2 front centre, 3 LFE, 4
    /// and 5 back left and right, 6 and 7 front left and right of centre, 8 back centre, 9 and 10 side left and right,
    /// then the top speakers), the channels in the order of its bits; 0 where the decoder doesn't know, which is then
    /// FFmpeg's default layout for the count (docs/decisions/2026-11-17-more-than-two-channels.md).
    /// </summary>
    internal ulong ChannelMask { get; set; }

    /// <summary>
    /// The channels are ambisonic (RFC 8486's Opus channel mapping families 2 and 3): ACN order, SN3D normalization
    /// (AmbiX), and two non-diegetic channels (a head-locked stereo pair) after them where their count is
    /// (n + 1)² + 2; no speakers.
    /// </summary>
    internal bool Ambisonic { get; set; }

    /// <summary>
    /// This frame without its first <paramref name="start"/> samples and its last <paramref name="end"/> (all of them if
    /// it has fewer).
    /// </summary>
    internal AudioFrame Drop(int start, int end)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(end);
        if (start == 0 && end == 0)
        {
            return this;
        }

        int first = Math.Min(start, SampleCount);
        int count = Math.Max(0, SampleCount - first - end);
        var trimmed = new AudioFrame(SampleRate, Channels, count) { ChannelMask = ChannelMask, Ambisonic = Ambisonic, };
        for (int c = 0; c < Channels; c++)
        {
            Samples[c].AsSpan(first, count).CopyTo(trimmed.Samples[c]);
        }

        return trimmed;
    }
}
