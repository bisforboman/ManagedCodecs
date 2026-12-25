using System.Buffers.Binary;

namespace ManagedCodecs.Opus;

/// <summary>
/// Decodes Opus (RFC 6716) to 32-bit float samples at 48 kHz, one or two channels, in all three of its modes: CELT
/// (music and fullband: every frame size, bandwidth and stereo coding, as WebM files and most music carry it), SILK
/// (speech at 8, 12 and 16 kHz, 10 to 60 ms frames, mono and stereo, as VoIP carries it) and hybrid (SILK below 8 kHz,
/// CELT above), and the switches between them. Checked against libopus, the reference implementation, and the RFC's
/// test vectors
/// (docs/decisions/2026-11-29-opus-decoder.md).
/// </summary>
/// <remarks>
/// Each packet holds one to 48 frames (RFC 6716 3.2). Every packet yields its samples whole, the encoder's pre-skip
/// included; <see cref="Decode(Packet)"/> drops what <see cref="Packet.SkipSamples"/> says (the container's codec delay or
/// edit list), running on into the next packets, and the last <see cref="Packet.SkipEndSamples"/>. A packet with a
/// <see cref="Packet.NewCodecPrivate"/> (a chained Ogg file's next link) starts the decoder afresh with that
/// <c>OpusHead</c>, as opusdec decodes a chain, in the same output channels: a mono link in both of two, a stereo one
/// mixed down into one; a link of other channels than the output's beyond that throws
/// <see cref="NotSupportedException"/>. An empty packet is a
/// lost one: its frame is concealed as the reference decoder conceals it, by SILK's concealment and, for CELT and
/// hybrid's upper band, CELT's (the last pitch period repeated, then noise; concealment is not normative: RFC 6716
/// 4.4). Three to eight channels come as RFC
/// 7845's channel mapping family 1 has them (several streams in a packet, the first ones self-delimited), in WAVE's
/// order with their speakers named, as FFmpeg's libopus decoding orders them. Ambisonics (RFC 8486: (n + 1)² channels for
/// an order n up to 14, or 2 more for a non-diegetic stereo pair) come in ACN order, from family 2's mapping table or
/// family 3's demixing matrix, as libopus decodes them. Family 255's undefined channels throw
/// <see cref="NotSupportedException"/>.
/// </remarks>
public sealed class OpusDecoder : IAudioDecoder
{
    private const int OutputRate = 48000;

    // RFC 7845 5.1.1.2's channel orders (Vorbis's) to WAVE's, by channel count: for each output channel, the Vorbis
    // channel it is. 3: L C R; 4: FL FR RL RR; 5: FL C FR RL RR; 6: FL C FR RL RR LFE; 7: FL C FR SL SR RC LFE;
    // 8: FL C FR SL SR RL RR LFE. And the speakers in WAVE's order (FFmpeg's layouts for them: 3.0, quad, 5.0, 5.1,
    // 6.1, 7.1).
    private static readonly int[][] VorbisToWave =
    [
        [0], [0, 1], [0, 2, 1], [0, 1, 2, 3], [0, 2, 1, 3, 4], [0, 2, 1, 5, 3, 4], [0, 2, 1, 6, 5, 3, 4], [0, 2, 1, 7, 5, 6, 3, 4],
    ];

    private static readonly ulong[] Speakers = [0, 0, 0x7, 0x33, 0x37, 0x3F, 0x70F, 0x63F];

    private readonly Rational? _timeBase;
    private float _gain = 1f;
    private OpusStreamDecoder[] _streams = [];
    private ArraySegment<float>[] _decoded = [];
    private (int Stream, int Channel)[] _sources = []; // each output channel's, in WAVE's order; stream -1: silent
    private ulong _channelMask;
    private bool _ambisonic;
    private float[]? _demixing; // family 3: each output channel's weight of each stream channel, output channels fastest
    private (int Stream, int Channel)[] _inputs = []; // family 3: the stream channels the matrix mixes, in order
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
        _streams = [new OpusStreamDecoder(channels, Statistics)];
        _sources = channels == 1 ? [(0, 0)] : [(0, 0), (0, 1)];
    }

    /// <summary>
    /// A decoder for a demuxer's audio stream: its channels, and its <c>OpusHead</c> (the stream's codec private data:
    /// RFC 7845 5.1) for the output gain and the channel mapping; the time base converts the samples dropped at the
    /// start into timestamps.
    /// </summary>
    /// <exception cref="NotSupportedException">A channel mapping family other than 0 to 3, or more than eight channels in family 1.</exception>
    /// <exception cref="InvalidDataException">An <c>OpusHead</c> that is too short, of an unknown version, or whose mapping or demixing matrix is malformed.</exception>
    public OpusDecoder(AudioStreamInfo stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _timeBase = stream.TimeBase;
        Channels = Configure(stream.CodecPrivate.Span, stream.Channels);
    }

    // Sets the streams, the gain and the channels' sources from an OpusHead (RFC 7845 5.1), or for none from the
    // channels; the output's channels, which a link after the first (output above 0) keeps.
    private int Configure(ReadOnlySpan<byte> head, int channels, int output = 0)
    {
        int family = 0;
        int streams = 1;
        float gainFactor = 1f;
        ReadOnlySpan<byte> demixing = default;
        int coupled = channels == 2 ? 1 : 0;
        ReadOnlySpan<byte> mapping = channels == 2 ? [0, 1] : [0];
        if (head.Length >= 8 && head[..8].SequenceEqual("OpusHead"u8))
        {
            // RFC 7845 5.1: version, channels, pre-skip, input rate, output gain (Q7.8 dB), mapping family, and for a
            // family other than 0 the streams, the coupled (stereo) ones, and each output channel's mapping.
            if (head.Length < 19 || head[8] >> 4 != 0)
            {
                throw new InvalidDataException("An OpusHead is too short or of an unknown version (RFC 7845 5.1).");
            }

            channels = head[9];
            int gain = BinaryPrimitives.ReadInt16LittleEndian(head[16..]);
            gainFactor = gain == 0 ? 1f : (float)Math.Pow(10, gain / (20.0 * 256));
            family = head[18];
            if (family == 0)
            {
                coupled = channels == 2 ? 1 : 0;
                mapping = channels == 2 ? [0, 1] : [0];
            }
            else if (family is 1 or 2)
            {
                // Family 2 (RFC 8486 3.1): ambisonics, its channels mapped as family 1's, in ACN order.
                if (head.Length < 21 + channels)
                {
                    throw new InvalidDataException("An OpusHead's channel mapping table is cut short (RFC 7845 5.1.1).");
                }

                streams = head[19];
                coupled = head[20];
                mapping = head.Slice(21, channels);
            }
            else if (family == 3)
            {
                // Family 3 (RFC 8486 3.2): ambisonics through a demixing matrix in place of the mapping table, one
                // 16-bit (Q15) weight for each output channel of each stream channel, column by column.
                streams = head[19];
                coupled = head[20];
                if (head.Length < 21 + (2 * channels * (streams + coupled)))
                {
                    throw new InvalidDataException("An OpusHead's demixing matrix is cut short (RFC 8486 3.2).");
                }

                demixing = head.Slice(21, 2 * channels * (streams + coupled));
            }
            else
            {
                throw new NotSupportedException($"Opus with channel mapping family {family} is not supported.");
            }
        }

        if (channels < 1 || (family == 0 && channels > 2) || (family == 1 && channels > 8))
        {
            throw new NotSupportedException($"Opus with {channels} channels (channel mapping family {family}) is not supported.");
        }

        if (family is 2 or 3 && !IsAmbisonic(channels))
        {
            // RFC 8486 3.1: (n + 1)² channels for order n up to 14, and two non-diegetic ones or none.
            throw new InvalidDataException($"Ambisonic Opus can't have {channels} channels (RFC 8486 3.1).");
        }

        if (streams < 1 || coupled > streams || streams + coupled > 255)
        {
            throw new InvalidDataException($"An OpusHead's {streams} streams, {coupled} of them coupled, are malformed (RFC 7845 5.1.1).");
        }

        if (output > 0 && channels != output)
        {
            // A chained link of another channel count: libopus's decoder for the output's one or two channels decodes
            // a stream of either (a mono one into both channels, a stereo one mixed down).
            if (family != 0 || output > 2)
            {
                throw new NotSupportedException($"An Opus stream of {channels} channels after one of {output} is not supported.");
            }

            channels = output;
            coupled = channels == 2 ? 1 : 0;
            mapping = channels == 2 ? [0, 1] : [0];
        }

        _gain = gainFactor;
        _streams = new OpusStreamDecoder[streams];
        for (int s = 0; s < streams; s++)
        {
            _streams[s] = new OpusStreamDecoder(s < coupled ? 2 : 1, Statistics);
        }

        _ambisonic = family is 2 or 3;
        _channelMask = family == 1 ? Speakers[channels - 1] : 0;
        if (family == 3)
        {
            // The stream channels in order (each coupled stream's two, then the uncoupled ones), mixed into the output
            // channels: the weight as a fraction of 32768, as libopus's projection decoder takes it.
            int inputs = streams + coupled;
            _inputs = new (int, int)[inputs];
            for (int k = 0; k < inputs; k++)
            {
                _inputs[k] = k < 2 * coupled ? (k / 2, k % 2) : (k - coupled, 0);
            }

            _demixing = new float[channels * inputs];
            for (int i = 0; i < _demixing.Length; i++)
            {
                _demixing[i] = 1f / 32768f * BinaryPrimitives.ReadInt16LittleEndian(demixing[(2 * i)..]);
            }

            _sources = [];
            return channels;
        }

        _demixing = null;

        // Each output channel's source: a coupled stream's left or right, an uncoupled stream, or silence (255).
        var vorbis = new (int, int)[channels];
        for (int c = 0; c < channels; c++)
        {
            int index = mapping[c];
            if (index == 255)
            {
                vorbis[c] = (-1, 0);
            }
            else if (index < 2 * coupled)
            {
                vorbis[c] = (index / 2, index % 2);
            }
            else if (index < streams + coupled)
            {
                vorbis[c] = (index - coupled, 0);
            }
            else
            {
                throw new InvalidDataException($"An OpusHead maps a channel to stream index {index}, past its {streams + coupled} (RFC 7845 5.1.1).");
            }
        }

        // Family 1's in WAVE's order; family 2's in ACN order, as they come.
        _sources = new (int, int)[channels];
        for (int c = 0; c < channels; c++)
        {
            _sources[c] = vorbis[family == 1 ? VorbisToWave[channels - 1][c] : c];
        }

        return channels;
    }

    // RFC 8486 3.1's channel counts: (n + 1)² for an order n of 0 to 14, plus 2 or not.
    private static bool IsAmbisonic(int channels)
    {
        for (int n = 0; n <= 14; n++)
        {
            int square = (n + 1) * (n + 1);
            if (channels == square || channels == square + 2)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The output rate: always 48 kHz, whatever bandwidth the stream codes.</summary>
    public int SampleRate => OutputRate;

    /// <summary>The output channels (1 to 8; ambisonics: (n + 1)², or 2 more, up to 227).</summary>
    public int Channels { get; }

    /// <summary>For tests: what the packets decoded so far used, every stream's.</summary>
    internal OpusStatistics Statistics { get; } = new();

    /// <summary>For tests: the range decoder's final state after the last packet, every stream's XORed (as libopus's multistream decoder gives it).</summary>
    internal uint FinalRange
    {
        get
        {
            uint range = 0;
            foreach (var stream in _streams)
            {
                range ^= stream.FinalRange;
            }

            return range;
        }
    }

    /// <inheritdoc/>
    public AudioFrame Decode(Packet packet)
    {
        if (!packet.NewCodecPrivate.IsEmpty)
        {
            // A chained Ogg file's next link: a stream of its own, decoded from a fresh state.
            Configure(packet.NewCodecPrivate.Span, Channels, Channels);
            _pendingSkip = 0;
        }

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

    /// <summary>
    /// Decodes one packet's frames into one audio frame of all their samples; of a multistream packet, every stream's
    /// packet in turn (all but the last self-delimited: RFC 7845 5.1.1), which must all be as long. An empty packet is a
    /// lost one, concealed.
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is malformed (RFC 6716 3.4) or a frame damaged.</exception>
    public AudioFrame Decode(ReadOnlySpan<byte> packet) => Decode(packet, fec: false);

    /// <summary>
    /// Decodes the packet lost just before <paramref name="nextPacket"/> from <paramref name="nextPacket"/>'s in-band
    /// forward error correction (RFC 6716 4.2.5, the reference's decode_fec): the lower-rate copies of its SILK frames
    /// that an encoder with FEC on adds, the concealment where it has none (CELT, or a packet without them). The audio is
    /// as long as <paramref name="nextPacket"/>, which is then decoded itself with <see cref="Decode(ReadOnlySpan{byte})"/>.
    /// A packet lost before that one is concealed with an empty packet first. An empty <paramref name="nextPacket"/>
    /// conceals.
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is malformed (RFC 6716 3.4) or a frame damaged.</exception>
    public AudioFrame Recover(ReadOnlySpan<byte> nextPacket) => Decode(nextPacket, fec: true);

    private AudioFrame Decode(ReadOnlySpan<byte> packet, bool fec)
    {
        var decoded = _decoded.Length == _streams.Length ? _decoded : _decoded = new ArraySegment<float>[_streams.Length];
        int samples = -1;
        int at = 0;
        for (int s = 0; s < _streams.Length; s++)
        {
            var data = packet.IsEmpty ? default : packet[at..];
            if (!packet.IsEmpty && data.IsEmpty)
            {
                throw new InvalidDataException($"An Opus multistream packet ends before its stream {s} (RFC 7845 5.1.1).");
            }

            decoded[s] = _streams[s].Decode(data, s < _streams.Length - 1, fec, out int length);
            at += length;
            int count = decoded[s].Count / _streams[s].Channels;
            if (samples >= 0 && count != samples)
            {
                throw new InvalidDataException("An Opus multistream packet's streams are of different durations (RFC 7845 5.1.1).");
            }

            samples = count;
        }

        var frame = new AudioFrame(OutputRate, Channels, samples) { ChannelMask = _channelMask, Ambisonic = _ambisonic };
        if (_demixing is { } matrix)
        {
            // Each output channel the matrix's mix of the stream channels, added in their order as libopus adds them.
            for (int k = 0; k < _inputs.Length; k++)
            {
                var (stream, channel) = _inputs[k];
                var pcm = decoded[stream];
                int width = _streams[stream].Channels;
                for (int c = 0; c < Channels; c++)
                {
                    float weight = matrix[(k * Channels) + c];
                    var plane = frame.Samples[c];
                    for (int i = 0; i < samples; i++)
                    {
                        plane[i] += weight * pcm[(i * width) + channel];
                    }
                }
            }

            if (_gain != 1f)
            {
                foreach (var plane in frame.Samples)
                {
                    for (int i = 0; i < samples; i++)
                    {
                        plane[i] *= _gain;
                    }
                }
            }

            return frame;
        }

        for (int c = 0; c < Channels; c++)
        {
            var (stream, channel) = _sources[c];
            if (stream < 0)
            {
                continue; // a silent channel
            }

            var plane = frame.Samples[c];
            var pcm = decoded[stream];
            int width = _streams[stream].Channels;
            for (int i = 0; i < samples; i++)
            {
                plane[i] = pcm[(i * width) + channel] * _gain;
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
