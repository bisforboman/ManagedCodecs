namespace ManagedCodecs.Opus;

/// <summary>
/// One Opus stream (RFC 6716): its packets, frame by frame, through SILK, CELT or both (the reference's
/// opus_decode_frame), with the state each keeps and the switches between them, into interleaved samples at 48 kHz.
/// <see cref="OpusDecoder"/> has one, or one a stream of a multistream packet (RFC 7845 5.1.1).
/// </summary>
internal sealed class OpusStreamDecoder
{
    private const int Short = 120; // 2.5 ms

    private readonly CeltDecoder _celt;
    private readonly SilkDecoder _silk;
    private OpusMode? _prevMode;
    private short[] _silkPcm = [];
    private float[] _pcm = [];
    private int _silkInternalKHz = 16;
    private int _silkStreamChannels = 1;
    private bool _prevRedundancy;
    private int _lastFrameSamples = 960;

    /// <summary>A stream decoded to <paramref name="channels"/> channels (1 or 2), counting what it decodes into <paramref name="statistics"/>.</summary>
    public OpusStreamDecoder(int channels, OpusStatistics statistics)
    {
        Channels = channels;
        Statistics = statistics;
        _celt = new CeltDecoder(channels, statistics);
        _silk = new SilkDecoder(statistics);
    }

    /// <summary>The output channels (1 or 2).</summary>
    public int Channels { get; }

    /// <summary>What the packets decoded so far used.</summary>
    public OpusStatistics Statistics { get; }

    /// <summary>The range decoder's final state after the last frame (the reference's final range check).</summary>
    public uint FinalRange { get; private set; }

    /// <summary>
    /// Decodes the packet at the start of <paramref name="packet"/> (a <paramref name="selfDelimited"/> one in a
    /// multistream packet: <paramref name="length"/> says where it ends) into interleaved samples, <see cref="Channels"/>
    /// a sample, in a buffer this decoder reuses for the next packet; an empty packet is a lost one, concealed for the
    /// last frame's duration. With <paramref name="fec"/>,
    /// what is decoded is the packet lost before this one, from this one's in-band FEC (the reference's decode_fec):
    /// SILK's LBRR frames (RFC 6716 4.2.5) where it has them, concealment elsewhere, as long as this packet.
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is malformed (RFC 6716 3.4) or a frame damaged.</exception>
    public ArraySegment<float> Decode(ReadOnlySpan<byte> packet, bool selfDelimited, bool fec, out int length)
    {
        var statistics = Statistics;
        if (packet.IsEmpty)
        {
            // A lost packet: one frame of the last frame's duration (RFC 6716 4.4), concealed by the last frame's mode.
            var lost = Output(_lastFrameSamples * Channels);
            statistics.LostFrames++;
            Conceal(lost, _lastFrameSamples);
            FinalRange = 0;
            length = 0;
            return lost;
        }

        Span<(int Offset, int Length)> frames = stackalloc (int, int)[48];
        var parsed = OpusPacket.Parse(packet, frames, selfDelimited, out length);
        int code = packet[0] & 3;
        if (!fec)
        {
            // Counted once, when the packet is decoded itself.
            statistics.PacketCodes[code]++;
            if (code == 3 && packet.Length > 1 && (packet[1] & 0x40) != 0)
            {
                statistics.PaddedPackets++;
            }
        }

        int n = parsed.FrameSamples;
        int streamChannels = parsed.IsStereo ? 2 : 1;
        var pcm = Output(n * parsed.FrameCount * Channels);
        for (int f = 0; f < parsed.FrameCount; f++)
        {
            if (!fec && streamChannels == 2)
            {
                statistics.StereoFrames++;
            }
            else if (!fec)
            {
                statistics.MonoFrames++;
            }

            DecodeFrame(parsed.Frame(f), parsed, streamChannels, fec, pcm.AsSpan(f * n * Channels, n * Channels));
        }

        _lastFrameSamples = n;
        return pcm;
    }

    /// <summary>The output buffer's first <paramref name="count"/> samples, cleared (SILK's are added to them).</summary>
    private ArraySegment<float> Output(int count)
    {
        if (_pcm.Length < count)
        {
            _pcm = new float[count];
        }

        Array.Clear(_pcm, 0, count);
        return new ArraySegment<float>(_pcm, 0, count);
    }

    /// <summary>
    /// One frame of any mode (RFC 6716 4.5, the reference's opus_decode_frame): SILK's part (SILK and hybrid), the
    /// redundant CELT frame a mode switch may carry (4.5.1), CELT's part (from band 17 in hybrid, on SILK's range
    /// decoder), the fades a switch takes, and the final range. A frame of one byte or none is a lost one. With
    /// <paramref name="fec"/>, the frame lost before it: SILK's from its LBRR frames, no redundant frame, CELT's concealed.
    /// </summary>
    private void DecodeFrame(ReadOnlySpan<byte> data, OpusPacket parsed, int streamChannels, bool fec, Span<float> pcm)
    {
        var statistics = Statistics;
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
        if (!fec)
        {
            CountFrame(parsed, mode, n, end);
        }

        // A switch to or from CELT without a redundant frame fades from the last mode's concealment (4.5.2; not
        // normative). Into CELT, the concealment comes first, from the old mode's state.
        bool transition = _prevMode is { } prev
            && ((mode == OpusMode.Celt && prev != OpusMode.Celt && !_prevRedundancy) || (mode != OpusMode.Celt && prev == OpusMode.Celt));
        float[] concealed = transition ? new float[Math.Min(2 * Short, n) * ch] : [];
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

            // Reused between frames, cleared as a new one was.
            if (_silkPcm.Length < n * ch)
            {
                _silkPcm = new short[n * ch];
            }

            silk = _silkPcm;
            Array.Clear(silk, 0, n * ch);
            int decoded = 0;
            while (decoded < n)
            {
                decoded += _silk.Decode(ref dec, internalKHz, n / 48, streamChannels, ch, decoded == 0, fec ? SilkDecoder.Lbrr : SilkDecoder.Normal, silk.AsSpan(decoded * ch));
            }

            _silkInternalKHz = internalKHz;
            _silkStreamChannels = streamChannels;
        }

        // A redundant CELT frame (4.5.1.1, 4.5.1.2): in SILK, whatever 17 bits or more are left; in hybrid, a flag and
        // its length. Its bytes come off the end, before CELT's raw bits.
        bool redundancy = false;
        bool celtToSilk = false;
        int redundancyBytes = 0;
        if (!fec && mode != OpusMode.Celt && dec.Tell + 17 + (mode == OpusMode.Hybrid ? 20 : 0) <= 8 * len)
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
        float[] redundant = redundancy ? new float[2 * Short * ch] : [];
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

            if (fec)
            {
                _celt.DecodeLost(Math.Min(n, 960), mode == OpusMode.Hybrid ? 17 : 0, pcm, end);
            }
            else
            {
                _celt.Decode(ref dec, len, mode == OpusMode.Hybrid ? 17 : 0, streamChannels, end, Math.Min(n, 960), pcm);
            }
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
        var statistics = Statistics;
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
    /// concealment and CELT's for CELT and hybrid's upper band (the reference's: SILK's samples are the reference
    /// decoder's, CELT's near them); nothing before the first frame.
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
                decoded += _silk.Decode(ref none, _silkInternalKHz, payloadMs, _silkStreamChannels, Channels, decoded == 0, SilkDecoder.Lost, silk.AsSpan(decoded * Channels));
            }
        }

        if (mode != OpusMode.Silk)
        {
            // CELT conceals at most 20 ms at a time.
            for (int done = 0; done < n;)
            {
                int chunk = Math.Min(960, n - done);
                chunk = chunk >= 960 ? 960 : chunk >= 480 ? 480 : chunk >= 240 ? 240 : 120;
                _celt.DecodeLost(chunk, mode == OpusMode.Hybrid ? 17 : 0, pcm.Slice(done * Channels, chunk * Channels));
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
}
