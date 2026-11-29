using System.Buffers.Binary;

namespace ManagedCodecs.Opus;

/// <summary>
/// Decodes Opus (RFC 6716) to 32-bit float samples at 48 kHz, one or two channels: so far its CELT mode, the music and
/// fullband one (every frame size, bandwidth and stereo coding), as WebM files and most music carry it. Checked against
/// libopus, the reference implementation, and the RFC's test vectors (docs/decisions/2026-11-29-opus-decoder.md).
/// </summary>
/// <remarks>
/// Each packet holds one to 48 frames (RFC 6716 3.2). Every packet yields its samples whole, the encoder's pre-skip
/// included; <see cref="Decode(Packet)"/> drops what <see cref="Packet.SkipSamples"/> says (the container's codec delay or
/// edit list), running on into the next packets, and the last <see cref="Packet.SkipEndSamples"/>. An empty packet is a
/// lost one: its frame comes out as the previous frame's fading overlap. Not supported yet: SILK and hybrid packets
/// (speech), which throw <see cref="NotSupportedException"/>, and more than two channels.
/// </remarks>
public sealed class OpusDecoder : IAudioDecoder
{
    private const int OutputRate = 48000;

    private readonly Rational? _timeBase;
    private readonly CeltDecoder _celt;
    private readonly float _gain = 1f;
    private int _lastFrameSamples = 960;
    private int _pendingSkip;

    /// <summary>A decoder for <paramref name="channels"/> output channels (1 or 2), for packets without a container (RTP's opus/48000/2).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channels"/> is not 1 or 2.</exception>
    public OpusDecoder(int channels)
    {
        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Opus decodes to one or two channels here.");
        }

        Channels = channels;
        _celt = new CeltDecoder(channels);
    }

    /// <summary>
    /// A decoder for a demuxer's audio stream: its channels, and its <c>OpusHead</c> (the stream's codec private data:
    /// RFC 7845 5.1) for the output gain; the time base converts the samples dropped at the start into timestamps.
    /// </summary>
    /// <exception cref="NotSupportedException">More than two channels (channel mapping family 1, RFC 7845 5.1.1).</exception>
    /// <exception cref="InvalidDataException">An <c>OpusHead</c> that is too short or of an unknown version.</exception>
    public OpusDecoder(AudioStreamInfo stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _timeBase = stream.TimeBase;
        int channels = stream.Channels;
        var head = stream.CodecPrivate.Span;
        if (head.Length >= 8 && head[..8].SequenceEqual("OpusHead"u8))
        {
            // RFC 7845 5.1: version, channels, pre-skip, input rate, output gain (Q7.8 dB), mapping family.
            if (head.Length < 19 || head[8] >> 4 != 0)
            {
                throw new InvalidDataException("An OpusHead is too short or of an unknown version (RFC 7845 5.1).");
            }

            channels = head[9];
            int gain = BinaryPrimitives.ReadInt16LittleEndian(head[16..]);
            _gain = gain == 0 ? 1f : (float)Math.Pow(10, gain / (20.0 * 256));
            if (head[18] != 0 && channels > 2)
            {
                throw new NotSupportedException($"Opus with {channels} channels (channel mapping family {head[18]}) is not supported yet.");
            }
        }

        if (channels is not (1 or 2))
        {
            throw new NotSupportedException($"Opus with {channels} channels is not supported yet.");
        }

        Channels = channels;
        _celt = new CeltDecoder(channels);
    }

    /// <summary>The output rate: always 48 kHz, whatever bandwidth the stream codes.</summary>
    public int SampleRate => OutputRate;

    /// <summary>The output channels (1 or 2).</summary>
    public int Channels { get; }

    /// <summary>For tests: what the packets decoded so far used.</summary>
    internal OpusStatistics Statistics => _celt.Statistics;

    /// <summary>For tests: the range decoder's final state after the last frame (the reference's final range check).</summary>
    internal uint FinalRange => _celt.FinalRange;

    /// <inheritdoc/>
    public AudioFrame Decode(Packet packet)
    {
        var frame = Decode(packet.Data.Span);
        int dropped;
        if (packet.Discard)
        {
            dropped = frame.SampleCount;
        }
        else
        {
            int skip = _pendingSkip + Math.Max(0, packet.SkipSamples);
            dropped = Math.Min(skip, frame.SampleCount);
            _pendingSkip = skip - dropped;
        }

        var output = frame.Drop(dropped, packet.Discard ? 0 : packet.SkipEndSamples);
        output.Pts = packet.Pts + SamplesToTime(dropped);
        return output;
    }

    /// <summary>Decodes one packet's frames into one audio frame of all their samples.</summary>
    /// <exception cref="InvalidDataException">The packet is malformed (RFC 6716 3.4) or a frame damaged.</exception>
    /// <exception cref="NotSupportedException">A SILK or hybrid packet.</exception>
    public AudioFrame Decode(ReadOnlySpan<byte> packet)
    {
        var statistics = _celt.Statistics;
        if (packet.IsEmpty)
        {
            // A lost packet: one frame of the last frame's duration (RFC 6716 4.4).
            var lost = new float[_lastFrameSamples * Channels];
            _celt.Decode(default, Channels, CeltTables.Bands, _lastFrameSamples, lost);
            return ToFrame(lost, _lastFrameSamples);
        }

        Span<(int Offset, int Length)> frames = stackalloc (int, int)[48];
        var parsed = OpusPacket.Parse(packet, frames);
        if (parsed.Mode != OpusMode.Celt)
        {
            throw new NotSupportedException($"Opus's {(parsed.Mode == OpusMode.Silk ? "SILK" : "hybrid")} mode is not supported yet (TOC configuration {parsed.Config}).");
        }

        int code = packet[0] & 3;
        statistics.PacketCodes[code]++;
        if (code == 3 && packet.Length > 1 && (packet[1] & 0x40) != 0)
        {
            statistics.PaddedPackets++;
        }

        int n = parsed.FrameSamples;
        int lm = n switch { 120 => 0, 240 => 1, 480 => 2, _ => 3 };
        int streamChannels = parsed.IsStereo ? 2 : 1;
        int end = parsed.EndBand;
        var pcm = new float[n * parsed.FrameCount * Channels];
        for (int f = 0; f < parsed.FrameCount; f++)
        {
            statistics.FramesBySize[lm]++;
            if (streamChannels == 2)
            {
                statistics.StereoFrames++;
            }
            else
            {
                statistics.MonoFrames++;
            }

            statistics.EndBands[end] = statistics.EndBands.GetValueOrDefault(end) + 1;
            _celt.Decode(parsed.Frame(f), streamChannels, end, n, pcm.AsSpan(f * n * Channels, n * Channels));
        }

        _lastFrameSamples = n;
        return ToFrame(pcm, n * parsed.FrameCount);
    }

    /// <summary>Interleaved samples to an audio frame's planes, the output gain applied.</summary>
    private AudioFrame ToFrame(float[] interleaved, int samples)
    {
        var frame = new AudioFrame(OutputRate, Channels, samples);
        for (int c = 0; c < Channels; c++)
        {
            var plane = frame.Samples[c];
            for (int i = 0; i < samples; i++)
            {
                plane[i] = interleaved[(i * Channels) + c] * _gain;
            }
        }

        return frame;
    }

    private long SamplesToTime(int samples)
    {
        if (samples == 0)
        {
            return 0;
        }

        var timeBase = _timeBase ?? new Rational(1, OutputRate);
        long numerator = (long)samples * timeBase.Denominator;
        long denominator = (long)OutputRate * timeBase.Numerator;
        return (numerator + (denominator / 2)) / denominator;
    }
}
