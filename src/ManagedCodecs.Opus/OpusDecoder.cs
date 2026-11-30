using System.Buffers.Binary;

namespace ManagedCodecs.Opus;

/// <summary>
/// Decodes Opus (RFC 6716) to 32-bit float samples at 48 kHz, one or two channels: so far its CELT mode (music and
/// fullband: every frame size, bandwidth and stereo coding, as WebM files and most music carry it) and its SILK mode
/// (speech at 8, 12 and 16 kHz, 10 to 60 ms frames, mono and stereo, as VoIP carries it), and switches between them.
/// Checked against libopus, the reference implementation, and the RFC's test vectors
/// (docs/decisions/2026-11-29-opus-decoder.md).
/// </summary>
/// <remarks>
/// Each packet holds one to 48 frames (RFC 6716 3.2). Every packet yields its samples whole, the encoder's pre-skip
/// included; <see cref="Decode(Packet)"/> drops what <see cref="Packet.SkipSamples"/> says (the container's codec delay or
/// edit list), running on into the next packets, and the last <see cref="Packet.SkipEndSamples"/>. An empty packet is a
/// lost one: after CELT, its frame comes out as the previous frame's fading overlap; after SILK, as silence (SILK's
/// concealment is not written yet). Not supported yet: hybrid packets (SILK below 8 kHz and CELT above: super-wideband
/// and fullband speech), which throw <see cref="NotSupportedException"/>, and more than two channels.
/// </remarks>
public sealed class OpusDecoder : IAudioDecoder
{
    private const int OutputRate = 48000;

    private readonly Rational? _timeBase;
    private const int Short = 120; // 2.5 ms

    private readonly CeltDecoder _celt;
    private readonly SilkDecoder _silk;
    private OpusMode? _prevMode;
    private bool _prevRedundancy;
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
        _silk = new SilkDecoder(_celt.Statistics);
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
        _silk = new SilkDecoder(_celt.Statistics);
    }

    /// <summary>The output rate: always 48 kHz, whatever bandwidth the stream codes.</summary>
    public int SampleRate => OutputRate;

    /// <summary>The output channels (1 or 2).</summary>
    public int Channels { get; }

    /// <summary>For tests: what the packets decoded so far used.</summary>
    internal OpusStatistics Statistics => _celt.Statistics;

    /// <summary>For tests: the range decoder's final state after the last frame (the reference's final range check).</summary>
    internal uint FinalRange { get; private set; }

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
    /// <exception cref="NotSupportedException">A hybrid packet.</exception>
    public AudioFrame Decode(ReadOnlySpan<byte> packet)
    {
        var statistics = _celt.Statistics;
        if (packet.IsEmpty)
        {
            // A lost packet: one frame of the last frame's duration (RFC 6716 4.4).
            var lost = new float[_lastFrameSamples * Channels];
            if (_prevMode == OpusMode.Silk)
            {
                // SILK's concealment is not written yet: silence.
                statistics.LostFrames++;
            }
            else
            {
                _celt.Decode(default, Channels, CeltTables.Bands, _lastFrameSamples, lost);
            }

            FinalRange = 0;
            return ToFrame(lost, _lastFrameSamples);
        }

        Span<(int Offset, int Length)> frames = stackalloc (int, int)[48];
        var parsed = OpusPacket.Parse(packet, frames);
        if (parsed.Mode == OpusMode.Hybrid)
        {
            throw new NotSupportedException($"Opus's hybrid mode is not supported yet (TOC configuration {parsed.Config}).");
        }

        int code = packet[0] & 3;
        statistics.PacketCodes[code]++;
        if (code == 3 && packet.Length > 1 && (packet[1] & 0x40) != 0)
        {
            statistics.PaddedPackets++;
        }

        int n = parsed.FrameSamples;
        int streamChannels = parsed.IsStereo ? 2 : 1;
        var pcm = new float[n * parsed.FrameCount * Channels];
        for (int f = 0; f < parsed.FrameCount; f++)
        {
            if (streamChannels == 2)
            {
                statistics.StereoFrames++;
            }
            else
            {
                statistics.MonoFrames++;
            }

            var output = pcm.AsSpan(f * n * Channels, n * Channels);
            if (parsed.Mode == OpusMode.Silk)
            {
                DecodeSilkFrame(parsed.Frame(f), parsed, streamChannels, output);
            }
            else
            {
                DecodeCeltFrame(parsed.Frame(f), parsed, streamChannels, output);
            }
        }

        _lastFrameSamples = n;
        return ToFrame(pcm, n * parsed.FrameCount);
    }

    /// <summary>A CELT frame (RFC 6716 4.3), after a switch from SILK faded in from that mode's concealment (4.5.2).</summary>
    private void DecodeCeltFrame(ReadOnlySpan<byte> data, OpusPacket parsed, int streamChannels, Span<float> pcm)
    {
        var statistics = _celt.Statistics;
        int n = parsed.FrameSamples;
        int lm = n switch { 120 => 0, 240 => 1, 480 => 2, _ => 3 };
        int end = parsed.EndBand;
        statistics.FramesBySize[lm]++;
        statistics.EndBands[end] = statistics.EndBands.GetValueOrDefault(end) + 1;
        bool transition = _prevMode == OpusMode.Silk && !_prevRedundancy;
        if (transition)
        {
            // A switch without a redundant frame: CELT from a clean state.
            _celt.Reset();
        }

        _celt.Decode(data, streamChannels, end, n, pcm);
        FinalRange = _celt.FinalRange;
        if (transition)
        {
            // The first 2.5 ms are SILK's concealment of this frame (not normative), then a fade to CELT over the next
            // 2.5 ms. The concealment is silence here: SILK's is not written yet.
            statistics.Transitions++;
            var concealed = new float[Math.Min(n, 2 * Short) * Channels];
            Transition(concealed, pcm, n);
        }

        _prevMode = OpusMode.Celt;
        _prevRedundancy = false;
    }

    /// <summary>
    /// A SILK frame (RFC 6716 4.2), 10 to 60 ms, and the redundant CELT frame that may follow it (4.5.1): 5 ms of CELT
    /// at a switch, decoded from the frame's last bytes, faded into or out of the SILK.
    /// </summary>
    private void DecodeSilkFrame(ReadOnlySpan<byte> data, OpusPacket parsed, int streamChannels, Span<float> pcm)
    {
        var statistics = _celt.Statistics;
        int n = parsed.FrameSamples;
        statistics.SilkFrames++;
        statistics.SilkBandwidths[OpusPacket.Bandwidth(parsed.Config)]++;
        bool transition = _prevMode == OpusMode.Celt;
        if (transition)
        {
            _silk.Reset();
        }

        var dec = new RangeDecoder(data);
        int internalKHz = OpusPacket.Bandwidth(parsed.Config) switch { 0 => 8, 1 => 12, _ => 16 };
        var silk = new short[n * Channels];
        int decoded = 0;
        while (decoded < n)
        {
            decoded += _silk.Decode(ref dec, internalKHz, n / 48, streamChannels, Channels, decoded == 0, silk.AsSpan(decoded * Channels));
        }

        // What the SILK frames leave: a redundant CELT frame if 17 bits or more (4.5.1.1, 4.5.1.2).
        int len = data.Length;
        bool redundancy = false;
        bool celtToSilk = false;
        int redundancyBytes = 0;
        if (dec.Tell + 17 <= 8 * len)
        {
            redundancy = true;
            celtToSilk = dec.BitLogp(1);
            redundancyBytes = len - ((dec.Tell + 7) >> 3);
            len -= redundancyBytes;
            if (len * 8 < dec.Tell)
            {
                len = 0;
                redundancyBytes = 0;
                redundancy = false;
            }
        }

        uint redundantRange = 0;
        int end = parsed.EndBand;
        Span<float> redundant = stackalloc float[2 * Short * 2];
        redundant = redundant[..(2 * Short * Channels)];
        if (redundancy)
        {
            statistics.RedundantFrames++;
            transition = false;
            if (!celtToSilk)
            {
                _celt.Reset();
            }

            _celt.Decode(data.Slice(len, redundancyBytes), streamChannels, end, 2 * Short, redundant);
            redundantRange = _celt.FinalRange;
        }

        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = silk[i] / 32768f;
        }

        int ch = Channels;
        if (redundancy && !celtToSilk)
        {
            // SILK to CELT: the frame's last 2.5 ms fade into the redundant frame's second half.
            SmoothFade(pcm[(ch * (n - Short))..], redundant[(ch * Short)..], pcm[(ch * (n - Short))..], Short, ch);
        }
        else if (redundancy)
        {
            // CELT to SILK: the redundant frame's first 2.5 ms, then a fade from its second half into SILK.
            redundant[..(ch * Short)].CopyTo(pcm);
            SmoothFade(redundant[(ch * Short)..], pcm[(ch * Short)..], pcm[(ch * Short)..], Short, ch);
        }

        if (transition)
        {
            // A switch without a redundant frame: CELT's concealment of this frame for the fade (not normative: 4.5.2).
            statistics.Transitions++;
            var concealed = new float[Math.Min(n, 2 * Short) * Channels];
            _celt.Decode(default, Channels, CeltTables.Bands, concealed.Length / Channels, concealed);
            Transition(concealed, pcm, n);
        }

        FinalRange = dec.Range ^ redundantRange;
        _prevMode = OpusMode.Silk;
        _prevRedundancy = redundancy && !celtToSilk;
    }

    /// <summary>A mode switch without a redundant frame (4.5.2): the concealment's first 2.5 ms, then a fade into the new mode's.</summary>
    private void Transition(ReadOnlySpan<float> concealed, Span<float> pcm, int n)
    {
        int ch = Channels;
        if (n >= 2 * Short)
        {
            concealed[..(ch * Short)].CopyTo(pcm);
            SmoothFade(concealed[(ch * Short)..], pcm[(ch * Short)..], pcm[(ch * Short)..], Short, ch);
        }
        else
        {
            SmoothFade(concealed, pcm, pcm, Short, ch);
        }
    }

    /// <summary>smooth_fade: from <paramref name="in1"/> to <paramref name="in2"/> by the squared CELT window.</summary>
    private static void SmoothFade(ReadOnlySpan<float> in1, ReadOnlySpan<float> in2, Span<float> output, int overlap, int channels)
    {
        var window = CeltTables.Window;
        for (int c = 0; c < channels; c++)
        {
            for (int i = 0; i < overlap; i++)
            {
                float w = window[i] * window[i];
                output[(i * channels) + c] = (w * in2[(i * channels) + c]) + ((1f - w) * in1[(i * channels) + c]);
            }
        }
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
