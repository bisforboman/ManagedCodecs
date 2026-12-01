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
/// edit list), running on into the next packets, and the last <see cref="Packet.SkipEndSamples"/>. An empty packet is a
/// lost one: its frame is concealed, by SILK's concealment (the reference's) and, for CELT and hybrid's upper band, the
/// previous frame's fading overlap (concealment is not normative: RFC 6716 4.4). Not supported yet: more than two
/// channels.
/// </remarks>
public sealed class OpusDecoder : IAudioDecoder
{
    private const int OutputRate = 48000;

    private readonly Rational? _timeBase;
    private const int Short = 120; // 2.5 ms

    private readonly CeltDecoder _celt;
    private readonly SilkDecoder _silk;
    private OpusMode? _prevMode;
    private int _silkInternalKHz = 16;
    private int _silkStreamChannels = 1;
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
    public AudioFrame Decode(ReadOnlySpan<byte> packet)
    {
        var statistics = _celt.Statistics;
        if (packet.IsEmpty)
        {
            // A lost packet: one frame of the last frame's duration (RFC 6716 4.4), concealed by the last frame's mode.
            var lost = new float[_lastFrameSamples * Channels];
            statistics.LostFrames++;
            Conceal(lost, _lastFrameSamples);
            FinalRange = 0;
            return ToFrame(lost, _lastFrameSamples);
        }

        Span<(int Offset, int Length)> frames = stackalloc (int, int)[48];
        var parsed = OpusPacket.Parse(packet, frames);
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

            DecodeFrame(parsed.Frame(f), parsed, streamChannels, pcm.AsSpan(f * n * Channels, n * Channels));
        }

        _lastFrameSamples = n;
        return ToFrame(pcm, n * parsed.FrameCount);
    }

    /// <summary>
    /// One frame of any mode (RFC 6716 4.5, the reference's opus_decode_frame): SILK's part (SILK and hybrid), the
    /// redundant CELT frame a mode switch may carry (4.5.1), CELT's part (from band 17 in hybrid, on SILK's range
    /// decoder), the fades a switch takes, and the final range. A frame of one byte or none is a lost one.
    /// </summary>
    private void DecodeFrame(ReadOnlySpan<byte> data, OpusPacket parsed, int streamChannels, Span<float> pcm)
    {
        var statistics = _celt.Statistics;
        int n = parsed.FrameSamples;
        int ch = Channels;
        if (data.Length <= 1)
        {
            statistics.LostFrames++;
            Conceal(pcm, n);
            FinalRange = 0;
            return;
        }

        var mode = parsed.Mode;
        int end = parsed.EndBand;
        CountFrame(parsed, mode, n, end);

        // A switch to or from CELT without a redundant frame fades from the last mode's concealment (4.5.2; not
        // normative). Into CELT, the concealment comes first, from the old mode's state.
        bool transition = _prevMode is { } prev
            && ((mode == OpusMode.Celt && prev != OpusMode.Celt && !_prevRedundancy) || (mode != OpusMode.Celt && prev == OpusMode.Celt));
        var concealed = new float[Math.Min(2 * Short, n) * ch];
        if (transition && mode == OpusMode.Celt)
        {
            Conceal(concealed, concealed.Length / ch);
        }

        var dec = new RangeDecoder(data);
        int len = data.Length;
        short[]? silk = null;
        if (mode != OpusMode.Celt)
        {
            if (_prevMode == OpusMode.Celt)
            {
                _silk.Reset();
            }

            int internalKHz = mode == OpusMode.Hybrid ? 16 : OpusPacket.Bandwidth(parsed.Config) switch { 0 => 8, 1 => 12, _ => 16 };
            silk = new short[n * ch];
            int decoded = 0;
            while (decoded < n)
            {
                decoded += _silk.Decode(ref dec, internalKHz, n / 48, streamChannels, ch, decoded == 0, false, silk.AsSpan(decoded * ch));
            }

            _silkInternalKHz = internalKHz;
            _silkStreamChannels = streamChannels;
        }

        // A redundant CELT frame (4.5.1.1, 4.5.1.2): in SILK, whatever 17 bits or more are left; in hybrid, a flag and
        // its length. Its bytes come off the end, before CELT's raw bits.
        bool redundancy = false;
        bool celtToSilk = false;
        int redundancyBytes = 0;
        if (mode != OpusMode.Celt && dec.Tell + 17 + (mode == OpusMode.Hybrid ? 20 : 0) <= 8 * len)
        {
            redundancy = mode != OpusMode.Hybrid || dec.BitLogp(12);
            if (redundancy)
            {
                celtToSilk = dec.BitLogp(1);
                redundancyBytes = mode == OpusMode.Hybrid ? (int)dec.DecodeUint(256) + 2 : len - ((dec.Tell + 7) >> 3);
                len -= redundancyBytes;
                if (len * 8 < dec.Tell)
                {
                    len = 0;
                    redundancyBytes = 0;
                    redundancy = false;
                }

                dec.Shrink(redundancyBytes);
            }
        }

        if (redundancy)
        {
            statistics.RedundantFrames++;
            transition = false;
        }

        if (transition && mode != OpusMode.Celt)
        {
            Conceal(concealed, concealed.Length / ch);
        }

        uint redundantRange = 0;
        var redundant = new float[2 * Short * ch];
        if (redundancy && celtToSilk)
        {
            // CELT to SILK: the redundant frame continues CELT's state, before it is reset below.
            _celt.Decode(data.Slice(len, redundancyBytes), streamChannels, end, 2 * Short, redundant);
            redundantRange = _celt.FinalRange;
        }

        if (mode != OpusMode.Silk)
        {
            // CELT from a clean state at a switch, unless a redundant frame ended the last one in CELT.
            if (_prevMode is { } last && mode != last && !_prevRedundancy)
            {
                _celt.Reset();
            }

            _celt.Decode(ref dec, len, mode == OpusMode.Hybrid ? 17 : 0, streamChannels, end, Math.Min(n, 960), pcm);
        }
        else if (_prevMode == OpusMode.Hybrid && !(redundancy && celtToSilk && _prevRedundancy))
        {
            // Hybrid to SILK: CELT's upper band fades out through a silent frame's overlap.
            _celt.Decode([0xFF, 0xFF], streamChannels, end, Short, pcm[..(Short * ch)]);
        }

        if (silk is not null)
        {
            for (int i = 0; i < pcm.Length; i++)
            {
                pcm[i] += silk[i] / 32768f;
            }
        }

        if (redundancy && !celtToSilk)
        {
            // SILK to CELT: the frame's last 2.5 ms fade into the redundant frame's second half, from a clean CELT.
            _celt.Reset();
            _celt.Decode(data.Slice(len, redundancyBytes), streamChannels, end, 2 * Short, redundant);
            redundantRange = _celt.FinalRange;
            SmoothFade(pcm[(ch * (n - Short))..], redundant.AsSpan(ch * Short), pcm[(ch * (n - Short))..], Short, ch);
        }
        else if (redundancy)
        {
            // CELT to SILK: the redundant frame's first 2.5 ms, then a fade from its second half.
            redundant.AsSpan(0, ch * Short).CopyTo(pcm);
            SmoothFade(redundant.AsSpan(ch * Short), pcm[(ch * Short)..], pcm[(ch * Short)..], Short, ch);
        }

        if (transition)
        {
            statistics.Transitions++;
            Transition(concealed, pcm, n);
        }

        FinalRange = dec.Range ^ redundantRange;
        _prevMode = mode;
        _prevRedundancy = redundancy && !celtToSilk;
    }

    private void CountFrame(OpusPacket parsed, OpusMode mode, int n, int end)
    {
        var statistics = _celt.Statistics;
        if (mode != OpusMode.Silk)
        {
            int lm = n switch { 120 => 0, 240 => 1, 480 => 2, _ => 3 };
            statistics.FramesBySize[lm]++;
            statistics.EndBands[end] = statistics.EndBands.GetValueOrDefault(end) + 1;
        }

        if (mode == OpusMode.Hybrid)
        {
            statistics.HybridFrames++;
        }
        else if (mode == OpusMode.Silk)
        {
            statistics.SilkFrames++;
            statistics.SilkBandwidths[OpusPacket.Bandwidth(parsed.Config)]++;
        }
    }

    /// <summary>
    /// A lost frame of <paramref name="n"/> samples, concealed by the last frame's mode (4.4; not normative): SILK's
    /// concealment (the reference's, so its samples are the reference decoder's), CELT's fading overlap for CELT and
    /// hybrid's upper band; nothing before the first frame.
    /// </summary>
    private void Conceal(Span<float> pcm, int n)
    {
        pcm.Clear();
        if (_prevMode is not { } mode)
        {
            return;
        }

        short[]? silk = null;
        if (mode != OpusMode.Celt)
        {
            // SILK conceals at least 10 ms a call, as many calls as the frame takes: past a shorter frame's end, unused.
            silk = new short[Math.Max(n, 480) * Channels];
            var none = new RangeDecoder(default);
            int payloadMs = Math.Max(10, n / 48);
            for (int decoded = 0; decoded < n;)
            {
                decoded += _silk.Decode(ref none, _silkInternalKHz, payloadMs, _silkStreamChannels, Channels, decoded == 0, true, silk.AsSpan(decoded * Channels));
            }
        }

        if (mode != OpusMode.Silk)
        {
            // CELT conceals at most 20 ms at a time.
            for (int done = 0; done < n;)
            {
                int chunk = Math.Min(960, n - done);
                chunk = chunk >= 960 ? 960 : chunk >= 480 ? 480 : chunk >= 240 ? 240 : 120;
                _celt.DecodeLost(chunk, pcm.Slice(done * Channels, chunk * Channels));
                done += chunk;
            }
        }

        if (silk is not null)
        {
            for (int i = 0; i < pcm.Length; i++)
            {
                pcm[i] += silk[i] / 32768f;
            }
        }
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
