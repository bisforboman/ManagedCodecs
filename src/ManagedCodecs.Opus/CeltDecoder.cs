namespace ManagedCodecs.Opus;

/// <summary>
/// CELT's decoder (RFC 6716 4.3; celt.c's celt_decode_with_ec): one frame of 2.5 to 20 ms from its range decoder, the
/// state carried between frames (energies, the synthesis history the post-filter reads, the overlap, de-emphasis). The
/// output is float in [-1, 1] (the reference's signal scale of 32768 divided out), not clipped.
/// </summary>
internal sealed class CeltDecoder
{
    private const int BitRes = RangeDecoder.BitRes;
    private const int Bands = CeltTables.Bands;
    private const int Overlap = CeltTables.Overlap;
    private const int DecodeBufferSize = 2048;
    private const int MaxPeriod = 1024;
    private const int CombFilterMinPeriod = 15;
    private const int LpcOrder = 24;
    private const float SignalScale = 32768f;
    private const float PreEmphasis = 0.85000610f;

    // The pitch post-filter's taps, by tapset (4.3.7.1).
    private static ReadOnlySpan<float> CombGains =>
    [
        0.3066406250f, 0.2170410156f, 0.1296386719f,
        0.4638671875f, 0.2680664062f, 0f,
        0.7998046875f, 0.1000976562f, 0f,
    ];

    // Inter-frame energy prediction (4.3.2.1): by LM, and intra frames' beta.
    private static ReadOnlySpan<float> PredCoef => [29440 / 32768f, 26112 / 32768f, 21248 / 32768f, 16384 / 32768f];

    private static ReadOnlySpan<float> BetaCoef => [30147 / 32768f, 22282 / 32768f, 12124 / 32768f, 6554 / 32768f];

    private const float BetaIntra = 4915 / 32768f;

    private readonly int _channels;
    private readonly float[][] _decodeMem;
    private readonly float[] _oldBandE = new float[2 * Bands];
    private readonly float[] _oldLogE = new float[2 * Bands];
    private readonly float[] _oldLogE2 = new float[2 * Bands];
    private readonly float[] _backgroundLogE = new float[2 * Bands];
    private readonly float[] _preemphMem = new float[2];
    private uint _rng;
    private int _postfilterPeriod;
    private int _postfilterPeriodOld;
    private float _postfilterGain;
    private float _postfilterGainOld;
    private int _postfilterTapset;
    private int _postfilterTapsetOld;
    private readonly float[][] _lpc;
    private int _lossCount;
    private int _lastPitchIndex;
    private int _end = Bands;

    // A frame's working buffers, kept between frames (cleared before each use) rather than allocated per packet.
    private const int MaxFrame = 960;
    private const int MaxBins = 8 * 100;
    private readonly float[] _x = new float[2 * MaxFrame];
    private readonly float[] _freq = new float[2 * MaxFrame];
    private readonly float[] _bandE = new float[2 * Bands];
    private readonly float[] _mdctBuffer = new float[MaxFrame + Overlap];
    private readonly float[] _norm = new float[2 * MaxBins];
    private readonly float[] _bandScratch = new float[8 * (100 - 78)];

    /// <summary>A decoder for <paramref name="channels"/> output channels (1 or 2), whatever each frame codes.</summary>
    public CeltDecoder(int channels)
        : this(channels, new OpusStatistics())
    {
    }

    /// <summary>A decoder for <paramref name="channels"/> output channels, counting into <paramref name="statistics"/>.</summary>
    public CeltDecoder(int channels, OpusStatistics statistics)
    {
        Statistics = statistics;
        _channels = channels;
        _decodeMem = new float[channels][];
        _lpc = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            _decodeMem[c] = new float[DecodeBufferSize + Overlap];
            _lpc[c] = new float[LpcOrder];
        }

        // OPUS_RESET_STATE: the energy histories at -28 (log2), the rest zero.
        Array.Fill(_oldLogE, -28f);
        Array.Fill(_oldLogE2, -28f);
    }

    /// <summary>OPUS_RESET_STATE: the state of a new decoder (at a mode switch, RFC 6716 4.5.2).</summary>
    public void Reset()
    {
        foreach (var memory in _decodeMem)
        {
            Array.Clear(memory);
        }

        foreach (var lpc in _lpc)
        {
            Array.Clear(lpc);
        }

        _lossCount = 0;
        _lastPitchIndex = 0;

        Array.Clear(_oldBandE);
        Array.Clear(_backgroundLogE);
        Array.Clear(_preemphMem);
        Array.Fill(_oldLogE, -28f);
        Array.Fill(_oldLogE2, -28f);
        _rng = 0;
        _postfilterPeriod = 0;
        _postfilterPeriodOld = 0;
        _postfilterGain = 0;
        _postfilterGainOld = 0;
        _postfilterTapset = 0;
        _postfilterTapsetOld = 0;
    }

    /// <summary>The range decoder's final state after the last frame (the reference's final range, for tests).</summary>
    public uint FinalRange { get; private set; }

    /// <summary>What the last frames reached (statistics for the conformance tests).</summary>
    public OpusStatistics Statistics { get; }

    /// <summary>
    /// Decodes one frame: <paramref name="data"/> (empty or one byte: lost, concealed), coded in
    /// <paramref name="streamChannels"/> channels, bands below <paramref name="end"/>, <paramref name="n"/> samples
    /// (120, 240, 480 or 960) a channel, written interleaved to <paramref name="pcm"/>.
    /// </summary>
    public void Decode(ReadOnlySpan<byte> data, int streamChannels, int end, int n, Span<float> pcm)
    {
        if (data.Length <= 1)
        {
            DecodeLost(n, 0, pcm);
            return;
        }

        var dec = new RangeDecoder(data);
        Decode(ref dec, data.Length, 0, streamChannels, end, n, pcm);
    }

    /// <summary>
    /// A lost frame of <paramref name="n"/> samples a channel (4.4; not normative: the reference's celt_decode_lost, so
    /// that a lossy stream comes out as the reference decoder's). The first four losses in a row repeat the history's
    /// last pitch period, through its linear prediction, decaying as the history did; from the fifth, or in hybrid
    /// (bands from <paramref name="start"/> = 17), noise shaped by the last energies, which fall 1.5 dB at the first loss
    /// and 0.5 dB a loss after, down to the background's at the fifth.
    /// </summary>
    /// <param name="n">The samples a channel.</param>
    /// <param name="start">The first band (0, or 17 in hybrid).</param>
    /// <param name="pcm">The output, interleaved.</param>
    /// <param name="end">The band past the last (the bandwidth's), or the last frame's when not given.</param>
    public void DecodeLost(int n, int start, Span<float> pcm, int? end = null)
    {
        _end = end ?? _end;
        int lm = n switch { 120 => 0, 240 => 1, 480 => 2, 960 => 3, _ => throw new ArgumentOutOfRangeException(nameof(n)) };
        if (_lossCount >= 5 || start != 0)
        {
            ConcealWithNoise(n, lm, start);
        }
        else
        {
            ConcealWithPitch(n);
        }

        Deemphasis(n, _channels, pcm);
        _lossCount++;
        Statistics.ConcealedCeltFrames++;
    }

    /// <summary>Noise in each band from <paramref name="start"/> at the decayed (or background) energies, through the inverse MDCT; the history doesn't move.</summary>
    private void ConcealWithNoise(int n, int lm, int start)
    {
        int cc = _channels;
        int end = _end;
        int effEnd = Math.Min(end, Bands);
        var edges = CeltTables.BandEdges;
        var bandE = new float[Bands * cc];
        if (_lossCount >= 5)
        {
            Log2Amp(bandE, _backgroundLogE, start, end, cc);
        }
        else
        {
            float decay = _lossCount == 0 ? 1.5f : .5f;
            for (int c = 0; c < cc; c++)
            {
                for (int i = start; i < end; i++)
                {
                    _oldBandE[(c * Bands) + i] -= decay;
                }
            }

            Log2Amp(bandE, _oldBandE, start, end, cc);
        }

        var x = new float[cc * n];
        uint seed = _rng;
        for (int c = 0; c < cc; c++)
        {
            for (int i = start; i < Bands; i++)
            {
                int at = (c * n) + (edges[i] << lm);
                int length = (edges[i + 1] - edges[i]) << lm;
                for (int j = 0; j < length; j++)
                {
                    seed = CeltBands.LcgRand(seed);
                    x[at + j] = (int)seed >> 20;
                }

                CeltBands.Renormalise(x.AsSpan(at, length), 1f);
            }

            x.AsSpan((c * n) + (edges[end] << lm), n - (edges[end] << lm)).Clear();
        }

        _rng = seed;

        // denormalise_bands over every band, then nothing below the start band or above the last coded one.
        var freq = new float[cc * n];
        for (int c = 0; c < cc; c++)
        {
            for (int i = 0; i < Bands; i++)
            {
                float g = bandE[(c * Bands) + i];
                for (int j = edges[i] << lm; j < edges[i + 1] << lm; j++)
                {
                    freq[(c * n) + j] = x[(c * n) + j] * g;
                }
            }

            freq.AsSpan(c * n, edges[start] << lm).Clear();
            freq.AsSpan((c * n) + (edges[effEnd] << lm), n - (edges[effEnd] << lm)).Clear();
        }

        InverseMdcts(freq, false, lm, n, cc);
    }

    /// <summary>
    /// The pitch-based concealment: the history whitened by its linear prediction (worked out at the first loss), the
    /// last pitch period of that excitation repeated, decaying as the last two periods did (and by 0.8 a loss after the
    /// first), through the prediction filter again, its energy no more than the history's; the history moved on with it,
    /// its overlap blended by TDAC and the post-filter's pre-filter, as a decoded frame's would be.
    /// </summary>
    private void ConcealWithPitch(int n)
    {
        const int at = DecodeBufferSize - MaxPeriod; // out_mem: the history's last MaxPeriod samples
        int len = n + Overlap;
        var window = CeltTables.Window;
        float fade = 1f;
        int pitchIndex;
        if (_lossCount == 0)
        {
            // A pitch of at most 720 samples (67 Hz) and at least 100 (480 Hz), from the whole history at half the rate.
            const int pitchOffset = 720;
            var pitchBuffer = new float[DecodeBufferSize >> 1];
            CeltPitch.Downsample(_decodeMem, pitchBuffer, DecodeBufferSize, _channels);
            pitchIndex = CeltPitch.Search(pitchBuffer.AsSpan(pitchOffset >> 1), pitchBuffer, DecodeBufferSize - pitchOffset, pitchOffset - 100);
            pitchIndex = pitchOffset - pitchIndex;
            _lastPitchIndex = pitchIndex;
        }
        else
        {
            pitchIndex = _lastPitchIndex;
            fade = .8f;
        }

        var exc = new float[MaxPeriod];
        var e = new float[MaxPeriod + (2 * Overlap)];
        Span<float> ac = stackalloc float[LpcOrder + 1];
        Span<float> mem = stackalloc float[LpcOrder];
        for (int c = 0; c < _channels; c++)
        {
            var outMem = _decodeMem[c];
            var lpc = _lpc[c];
            int offset = MaxPeriod - pitchIndex;
            Array.Copy(outMem, at, exc, 0, MaxPeriod);
            if (_lossCount == 0)
            {
                CeltPitch.Autocorrelation(exc, ac, window, Overlap, LpcOrder);

                // A noise floor of -40 dB, and lag windowing.
                ac[0] *= 1.0001f;
                for (int i = 1; i <= LpcOrder; i++)
                {
                    ac[i] -= ac[i] * (.008f * i) * (.008f * i);
                }

                CeltPitch.Lpc(lpc, ac, LpcOrder);
            }

            for (int i = 0; i < LpcOrder; i++)
            {
                mem[i] = outMem[at + MaxPeriod - 1 - i];
            }

            CeltPitch.Fir(exc, lpc, mem, LpcOrder);

            // How fast the waveform decays: the energies of its last two pitch periods (at most half the history each).
            float decay;
            {
                float e1 = 1;
                float e2 = 1;
                int period = pitchIndex <= MaxPeriod / 2 ? pitchIndex : MaxPeriod / 2;
                for (int i = 0; i < period; i++)
                {
                    e1 += exc[MaxPeriod - period + i] * exc[MaxPeriod - period + i];
                    e2 += exc[MaxPeriod - (2 * period) + i] * exc[MaxPeriod - (2 * period) + i];
                }

                if (e1 > e2)
                {
                    e1 = e2;
                }

                decay = (float)Math.Sqrt(e1 / e2);
            }

            // The last period repeated, the decay squared each time round; the history's energy over the same span.
            float s1 = 0;
            for (int i = 0; i < len + Overlap; i++)
            {
                if (offset + i >= MaxPeriod)
                {
                    offset -= pitchIndex;
                    decay *= decay;
                }

                e[i] = decay * exc[offset + i];
                float tmp = outMem[at + offset + i];
                s1 += tmp * tmp;
            }

            for (int i = 0; i < LpcOrder; i++)
            {
                mem[i] = outMem[at + MaxPeriod - 1 - i];
            }

            for (int i = 0; i < len + Overlap; i++)
            {
                e[i] = fade * e[i];
            }

            CeltPitch.Iir(e.AsSpan(0, len + Overlap), lpc, mem, LpcOrder);

            // An "explosion" in the synthesis is silenced; more energy than the history's is scaled down to it.
            {
                float s2 = 0;
                for (int i = 0; i < len + Overlap; i++)
                {
                    s2 += e[i] * e[i];
                }

                if (!(s1 > 0.2f * s2))
                {
                    Array.Clear(e, 0, len + Overlap);
                }
                else if (s1 < s2)
                {
                    float ratio = (float)Math.Sqrt((s1 + 1) / (s2 + 1));
                    for (int i = 0; i < len + Overlap; i++)
                    {
                        e[i] = ratio * e[i];
                    }
                }
            }

            // The post-filter on the last frame's overlap, then the history moved on by the frame.
            CombFilterPlain(outMem, at + MaxPeriod, outMem, at + MaxPeriod, _postfilterPeriod, Overlap, _postfilterGain, _postfilterTapset);
            Array.Copy(outMem, at + n, outMem, at, MaxPeriod + Overlap - n);

            // TDAC: the concealed signal's overlap folded as an MDCT's would be, so that it blends with the next frame.
            for (int i = 0; i < Overlap / 2; i++)
            {
                float tmp = (window[i] * e[n + Overlap - 1 - i]) + (window[Overlap - i - 1] * e[n + i]);
                outMem[at + MaxPeriod + i] = window[Overlap - i - 1] * tmp;
                outMem[at + MaxPeriod + Overlap - i - 1] = window[i] * tmp;
            }

            Array.Copy(e, 0, outMem, at + MaxPeriod - n, n);

            // The pre-filter on the overlap for the next frame, whose post-filter undoes it.
            CombFilterPlain(e, 0, outMem, at + MaxPeriod, _postfilterPeriod, Overlap, -_postfilterGain, _postfilterTapset);
            Array.Copy(e, 0, outMem, at + MaxPeriod, Overlap);
        }
    }

    /// <summary>log2Amp: each band's amplitude from its log energy in <paramref name="logE"/>, bands <paramref name="start"/> to <paramref name="end"/> (capped at 2^32, RFC 8251 8).</summary>
    private static void Log2Amp(float[] bandE, float[] logE, int start, int end, int channels)
    {
        for (int c = 0; c < channels; c++)
        {
            for (int i = start; i < end; i++)
            {
                float lg = Math.Min(32f, logE[(c * Bands) + i] + CeltTables.EnergyMeans[i]);
                bandE[(c * Bands) + i] = OpusMath.Exp2(lg);
            }
        }
    }

    /// <summary>
    /// Decodes one frame from <paramref name="dec"/>, which may have read SILK's part of the frame already (hybrid, RFC
    /// 6716 4.5): <paramref name="len"/> bytes in all, bands from <paramref name="start"/> (0, or 17 in hybrid) below
    /// <paramref name="end"/>, otherwise as <see cref="Decode(ReadOnlySpan{byte}, int, int, int, Span{float})"/>.
    /// </summary>
    public void Decode(ref RangeDecoder dec, int len, int start, int streamChannels, int end, int n, Span<float> pcm)
    {
        int lm = n switch { 120 => 0, 240 => 1, 480 => 2, 960 => 3, _ => throw new ArgumentOutOfRangeException(nameof(n)) };
        int m = 1 << lm;
        int cc = _channels;
        int c2 = streamChannels;
        var edges = CeltTables.BandEdges;
        int effEnd = Math.Min(end, Bands);

        var x = _x;
        var freq = _freq;
        var bandE = _bandE;
        Array.Clear(x, 0, c2 * n);
        Array.Clear(freq, 0, Math.Max(cc, c2) * n);
        Array.Clear(bandE, 0, Bands * c2);

        // Each channel's synthesis buffer: its last DecodeBufferSize samples (the post-filter's history), then the overlap.
        for (int c = 0; c < cc; c++)
        {
            Array.Copy(_decodeMem[c], n, _decodeMem[c], 0, DecodeBufferSize - n);
        }

        if (c2 == 1)
        {
            // A mono frame after stereo: the louder of the two energies as the prediction.
            for (int i = 0; i < Bands; i++)
            {
                _oldBandE[i] = Math.Max(_oldBandE[i], _oldBandE[Bands + i]);
            }
        }

        int totalBits = len * 8;
        int tell = dec.Tell;
        bool silence = tell >= totalBits || (tell == 1 && dec.BitLogp(15));
        if (silence)
        {
            // As if every bit had been read: what follows decodes to its defaults.
            Statistics.SilenceFrames++;
            dec.SkipToEnd();
            tell = len * 8;
        }

        // The pitch post-filter's period, gain and taps (4.3.7.1); none in hybrid frames.
        float postfilterGain = 0;
        int postfilterPitch = 0;
        int postfilterTapset = 0;
        if (start == 0 && tell + 16 <= totalBits)
        {
            if (dec.BitLogp(1))
            {
                int octave = (int)dec.DecodeUint(6);
                postfilterPitch = (16 << octave) + (int)dec.Bits(4 + octave) - 1;
                int qg = (int)dec.Bits(3);
                if (dec.Tell + 2 <= totalBits)
                {
                    postfilterTapset = dec.Icdf(CeltTables.TapsetIcdf, 2);
                }

                postfilterGain = 0.09375f * (qg + 1);
                Statistics.PostFilterFrames++;
            }

            tell = dec.Tell;
        }

        bool isTransient = false;
        if (lm > 0 && tell + 3 <= totalBits)
        {
            isTransient = dec.BitLogp(3);
            tell = dec.Tell;
        }

        if (isTransient)
        {
            Statistics.TransientFrames++;
        }

        bool intraEnergy = tell + 3 <= totalBits && dec.BitLogp(3);
        DecodeCoarseEnergy(ref dec, start, end, intraEnergy, c2, lm);

        Span<int> tfRes = stackalloc int[Bands];
        DecodeTf(ref dec, start, end, isTransient, tfRes, lm);

        tell = dec.Tell;
        int spread = 2; // SPREAD_NORMAL
        if (tell + 4 <= totalBits)
        {
            spread = dec.Icdf(CeltTables.SpreadIcdf, 5);
        }

        Span<int> cap = stackalloc int[Bands];
        Span<int> offsets = stackalloc int[Bands];
        CeltAllocation.InitCaps(cap, lm, c2);

        // Dynamic allocation boosts (4.3.3): a flag a band, each further boost likelier once one is coded.
        int dynallocLogp = 6;
        totalBits <<= BitRes;
        tell = dec.TellFrac;
        for (int i = start; i < end; i++)
        {
            int width = (c2 * (edges[i + 1] - edges[i])) << lm;

            // A boost is 6 bits, but no more than a bit a sample and no less than 1/8 bit a sample.
            int quanta = Math.Min(width << BitRes, Math.Max(6 << BitRes, width));
            int loopLogp = dynallocLogp;
            int boost = 0;
            while (tell + (loopLogp << BitRes) < totalBits && boost < cap[i])
            {
                bool flag = dec.BitLogp(loopLogp);
                tell = dec.TellFrac;
                if (!flag)
                {
                    break;
                }

                boost += quanta;
                totalBits -= quanta;
                loopLogp = 1;
            }

            offsets[i] = boost;
            if (boost > 0)
            {
                dynallocLogp = Math.Max(2, dynallocLogp - 1);
                Statistics.BoostedBands++;
            }
        }

        int allocTrim = tell + (6 << BitRes) <= totalBits ? dec.Icdf(CeltTables.TrimIcdf, 7) : 5;
        int bits = ((len * 8) << BitRes) - dec.TellFrac - 1;
        int antiCollapseRsv = isTransient && lm >= 2 && bits >= (lm + 2) << BitRes ? 1 << BitRes : 0;
        bits -= antiCollapseRsv;

        Span<int> pulses = stackalloc int[Bands];
        Span<int> fineQuant = stackalloc int[Bands];
        Span<int> finePriority = stackalloc int[Bands];
        int codedBands = CeltAllocation.Compute(start, end, offsets, cap, allocTrim, out int intensity, out bool dualStereo, bits, out int balance, pulses, fineQuant, finePriority, c2, lm, ref dec);
        if (intensity > 0 && intensity < codedBands)
        {
            Statistics.IntensityFrames++;
        }

        if (dualStereo)
        {
            Statistics.DualStereoFrames++;
        }

        DecodeFineEnergy(ref dec, start, end, fineQuant, c2);

        Span<byte> collapseMasks = stackalloc byte[c2 * Bands];
        _rng = CeltBands.DecodeAll(ref dec, start, end, x.AsSpan(0, n), c2 == 2 ? x.AsSpan(n, n) : default, collapseMasks, pulses, isTransient, spread, dualStereo, intensity, tfRes, (len * (8 << BitRes)) - antiCollapseRsv, balance, lm, codedBands, _rng, _norm, _bandScratch);

        bool antiCollapseOn = antiCollapseRsv > 0 && dec.Bits(1) != 0;
        FinaliseEnergy(ref dec, start, end, fineQuant, finePriority, (len * 8) - dec.Tell, c2);
        if (antiCollapseOn)
        {
            Statistics.AntiCollapseFrames++;
            AntiCollapse(x, collapseMasks, lm, c2, n, start, end, pulses, _rng);
        }

        // log2Amp: each band's amplitude from its log energy (RFC 8251 8: capped at 2^32, against overflow); none below
        // the start band.
        Log2Amp(bandE, _oldBandE, start, end, c2);

        if (silence)
        {
            for (int i = 0; i < c2 * Bands; i++)
            {
                bandE[i] = 0;
                _oldBandE[i] = -28f;
            }
        }

        // denormalise_bands: the normalized shape times each band's amplitude; nothing above the last coded band.
        for (int c = 0; c < c2; c++)
        {
            for (int i = 0; i < effEnd; i++)
            {
                float g = bandE[(c * Bands) + i];
                for (int j = m * edges[i]; j < m * edges[i + 1]; j++)
                {
                    freq[(c * n) + j] = x[(c * n) + j] * g;
                }
            }
        }

        if (cc == 2 && c2 == 1)
        {
            Array.Copy(freq, 0, freq, n, n);
        }
        else if (cc == 1 && c2 == 2)
        {
            for (int i = 0; i < n; i++)
            {
                freq[i] = 0.5f * (freq[i] + freq[n + i]);
            }
        }

        Synthesize(freq, isTransient, lm, n, cc, postfilterPitch, postfilterGain, postfilterTapset, pcm);

        if (c2 == 1)
        {
            Array.Copy(_oldBandE, 0, _oldBandE, Bands, Bands);
        }

        // The energy history: two frames back, for anti-collapse; a transient frame updates only downwards.
        if (!isTransient)
        {
            Array.Copy(_oldLogE, _oldLogE2, 2 * Bands);
            Array.Copy(_oldBandE, _oldLogE, 2 * Bands);
            for (int i = 0; i < 2 * Bands; i++)
            {
                _backgroundLogE[i] = Math.Min(_backgroundLogE[i] + (m * 0.001f), _oldBandE[i]);
            }
        }
        else
        {
            for (int i = 0; i < 2 * Bands; i++)
            {
                _oldLogE[i] = Math.Min(_oldLogE[i], _oldBandE[i]);
            }
        }

        for (int c = 0; c < 2; c++)
        {
            for (int i = 0; i < start; i++)
            {
                _oldBandE[(c * Bands) + i] = 0;
                _oldLogE[(c * Bands) + i] = _oldLogE2[(c * Bands) + i] = -28f;
            }

            for (int i = end; i < Bands; i++)
            {
                _oldBandE[(c * Bands) + i] = 0;
                _oldLogE[(c * Bands) + i] = _oldLogE2[(c * Bands) + i] = -28f;
            }
        }

        _rng = dec.Range;
        FinalRange = dec.Range;
        _end = end;
        _lossCount = 0;
        if (dec.Tell > 8 * len)
        {
            throw new InvalidDataException("A CELT frame read past its end (RFC 6716 4.3).");
        }
    }

    /// <summary>
    /// The inverse MDCTs, the pitch post-filter and de-emphasis: <paramref name="freq"/> (each channel's N bins) into
    /// <paramref name="pcm"/>, and the post-filter's parameters moved on.
    /// </summary>
    private void Synthesize(float[] freq, bool shortBlocks, int lm, int n, int cc, int pitch, float gain, int tapset, Span<float> pcm)
    {
        InverseMdcts(freq, shortBlocks, lm, n, cc);
        for (int c = 0; c < cc; c++)
        {
            var mem = _decodeMem[c];
            int outSyn = DecodeBufferSize - n;

            // The post-filter (4.3.7.1), in place: the first short block crossfades from the last frame's parameters.
            _postfilterPeriod = Math.Max(_postfilterPeriod, CombFilterMinPeriod);
            _postfilterPeriodOld = Math.Max(_postfilterPeriodOld, CombFilterMinPeriod);
            CombFilter(mem, outSyn, _postfilterPeriodOld, _postfilterPeriod, CeltTables.ShortMdctSize, _postfilterGainOld, _postfilterGain, _postfilterTapsetOld, _postfilterTapset);
            if (lm != 0)
            {
                CombFilter(mem, outSyn + CeltTables.ShortMdctSize, _postfilterPeriod, pitch, n - CeltTables.ShortMdctSize, _postfilterGain, gain, _postfilterTapset, tapset);
            }
        }

        _postfilterPeriodOld = _postfilterPeriod;
        _postfilterGainOld = _postfilterGain;
        _postfilterTapsetOld = _postfilterTapset;
        _postfilterPeriod = pitch;
        _postfilterGain = gain;
        _postfilterTapset = tapset;
        if (lm != 0)
        {
            _postfilterPeriodOld = _postfilterPeriod;
            _postfilterGainOld = _postfilterGain;
            _postfilterTapsetOld = _postfilterTapset;
        }

        Deemphasis(n, cc, pcm);
    }

    /// <summary>
    /// compute_inv_mdcts: each channel's <paramref name="n"/> bins into the end of its history (its last
    /// <paramref name="n"/> samples), the first overlap's added to the last frame's tail, the new tail kept after it.
    /// </summary>
    private void InverseMdcts(float[] freq, bool shortBlocks, int lm, int n, int cc)
    {
        int blocks = shortBlocks ? 1 << lm : 1;
        int blockSize = shortBlocks ? CeltTables.ShortMdctSize : n;
        var mdct = CeltMdct.Of(2 * blockSize);
        var buffer = _mdctBuffer;
        for (int c = 0; c < cc; c++)
        {
            var mem = _decodeMem[c];
            Array.Clear(buffer, 0, n + Overlap);
            for (int b = 0; b < blocks; b++)
            {
                // Short blocks' bins are interleaved: block b's from bin b, every B-th.
                mdct.Backward(freq.AsSpan((c * n) + b), blocks, buffer, blockSize * b);
            }

            // The output goes to the end of the history; its overlap is added to the last frame's tail.
            int outSyn = DecodeBufferSize - n;
            for (int j = 0; j < Overlap; j++)
            {
                mem[outSyn + j] = buffer[j] + mem[DecodeBufferSize + j];
            }

            for (int j = Overlap; j < n; j++)
            {
                mem[outSyn + j] = buffer[j];
            }

            for (int j = 0; j < Overlap; j++)
            {
                mem[DecodeBufferSize + j] = buffer[n + j];
            }
        }
    }

    /// <summary>De-emphasis (4.3.7.2): the inverse of the encoder's pre-emphasis filter, 1 / (1 - 0.85 z^-1), on the history's last <paramref name="n"/> samples.</summary>
    private void Deemphasis(int n, int cc, Span<float> pcm)
    {
        int outSyn = DecodeBufferSize - n;
        if (cc == 2)
        {
            // Both channels in one loop: two independent filters, whose steps overlap.
            var left = _decodeMem[0];
            var right = _decodeMem[1];
            float memoryL = _preemphMem[0];
            float memoryR = _preemphMem[1];
            for (int j = 0; j < n; j++)
            {
                float tmpL = left[outSyn + j] + 1e-30f + memoryL;
                float tmpR = right[outSyn + j] + 1e-30f + memoryR;
                memoryL = PreEmphasis * tmpL;
                memoryR = PreEmphasis * tmpR;
                pcm[2 * j] = tmpL * (1f / SignalScale);
                pcm[(2 * j) + 1] = tmpR * (1f / SignalScale);
            }

            _preemphMem[0] = memoryL;
            _preemphMem[1] = memoryR;
            return;
        }

        var mem = _decodeMem[0];
        float memory = _preemphMem[0];
        for (int j = 0; j < n; j++)
        {
            // 1e-30 keeps the memory out of the subnormals as it decays in silence (0.85 a sample), where each step
            // costs a hundred cycles or more; libopus adds it too. It is far below a 16-bit step.
            float tmp = mem[outSyn + j] + 1e-30f + memory;
            memory = PreEmphasis * tmp;
            pcm[j] = tmp * (1f / SignalScale);
        }

        _preemphMem[0] = memory;
    }

    /// <summary>
    /// comb_filter (4.3.7.1): y[i] = x[i] + g (a0 x[i-T] + a1 (x[i-T-1] + x[i-T+1]) + a2 (x[i-T-2] + x[i-T+2])),
    /// in place over <paramref name="n"/> samples from <paramref name="at"/>, the first overlap's samples crossfading from
    /// the old period, gain and taps to the new ones by the window's square.
    /// </summary>
    private static void CombFilter(float[] x, int at, int t0, int t1, int n, float g0, float g1, int tapset0, int tapset1)
    {
        // Both gains 0 (the filter off): every tap adds 0, so the samples stay as they are (libopus returns here too).
        if (g0 == 0 && g1 == 0)
        {
            return;
        }

        var window = CeltTables.Window;
        var gains = CombGains;
        float g00 = g0 * gains[tapset0 * 3];
        float g01 = g0 * gains[(tapset0 * 3) + 1];
        float g02 = g0 * gains[(tapset0 * 3) + 2];
        float g10 = g1 * gains[tapset1 * 3];
        float g11 = g1 * gains[(tapset1 * 3) + 1];
        float g12 = g1 * gains[(tapset1 * 3) + 2];
        int i = 0;
        for (; i < Overlap && i < n; i++)
        {
            int p = at + i;
            float f = window[i] * window[i];
            float o = 1f - f;
            x[p] = x[p]
                + (o * g00 * x[p - t0])
                + (o * g01 * x[p - t0 - 1])
                + (o * g01 * x[p - t0 + 1])
                + (o * g02 * x[p - t0 - 2])
                + (o * g02 * x[p - t0 + 2])
                + (f * g10 * x[p - t1])
                + (f * g11 * x[p - t1 - 1])
                + (f * g11 * x[p - t1 + 1])
                + (f * g12 * x[p - t1 - 2])
                + (f * g12 * x[p - t1 + 2]);
        }

        for (; i < n; i++)
        {
            int p = at + i;
            x[p] = x[p]
                + (g10 * x[p - t1])
                + (g11 * x[p - t1 - 1])
                + (g11 * x[p - t1 + 1])
                + (g12 * x[p - t1 - 2])
                + (g12 * x[p - t1 + 2]);
        }
    }

    /// <summary>
    /// comb_filter without the crossfade (the concealment's): <paramref name="n"/> samples of <paramref name="y"/> from
    /// <paramref name="yAt"/>, each the one of <paramref name="x"/> at <paramref name="xAt"/> plus the filter's taps on
    /// <paramref name="x"/>'s samples a period <paramref name="t"/> before.
    /// </summary>
    private static void CombFilterPlain(float[] y, int yAt, float[] x, int xAt, int t, int n, float g, int tapset)
    {
        // No filter (its period is 0 then, before any frame set one): a copy.
        if (g == 0)
        {
            Array.Copy(x, xAt, y, yAt, n);
            return;
        }

        var gains = CombGains;
        float g10 = g * gains[tapset * 3];
        float g11 = g * gains[(tapset * 3) + 1];
        float g12 = g * gains[(tapset * 3) + 2];
        for (int i = 0; i < n; i++)
        {
            int p = xAt + i;
            y[yAt + i] = x[p]
                + (g10 * x[p - t])
                + (g11 * x[p - t - 1])
                + (g11 * x[p - t + 1])
                + (g12 * x[p - t - 2])
                + (g12 * x[p - t + 2]);
        }
    }

    /// <summary>tf_decode (4.3.4.5): each band's time-frequency change, from a flag a band and tf_select.</summary>
    private static void DecodeTf(ref RangeDecoder dec, int start, int end, bool isTransient, scoped Span<int> tfRes, int lm)
    {
        int budget = dec.Length * 8;
        int tell = dec.Tell;
        int logp = isTransient ? 2 : 4;
        int tfSelectRsv = lm > 0 && tell + logp + 1 <= budget ? 1 : 0;
        budget -= tfSelectRsv;
        int changed = 0;
        int curr = 0;
        for (int i = start; i < end; i++)
        {
            if (tell + logp <= budget)
            {
                curr ^= dec.BitLogp(logp) ? 1 : 0;
                tell = dec.Tell;
                changed |= curr;
            }

            tfRes[i] = curr;
            logp = isTransient ? 4 : 5;
        }

        int transient = isTransient ? 1 : 0;
        var table = CeltTables.TfSelect;
        int tfSelect = 0;
        if (tfSelectRsv != 0 && table[(lm * 8) + (4 * transient) + 0 + changed] != table[(lm * 8) + (4 * transient) + 2 + changed])
        {
            tfSelect = dec.BitLogp(1) ? 1 : 0;
        }

        for (int i = start; i < end; i++)
        {
            tfRes[i] = table[(lm * 8) + (4 * transient) + (2 * tfSelect) + tfRes[i]];
        }
    }

    /// <summary>unquant_coarse_energy (4.3.2.1): each band's log energy, a Laplace residual on a time-and-frequency prediction.</summary>
    private void DecodeCoarseEnergy(ref RangeDecoder dec, int start, int end, bool intra, int channels, int lm)
    {
        var model = CeltTables.EnergyModel[(((lm * 2) + (intra ? 1 : 0)) * 42)..];
        float coef = intra ? 0 : PredCoef[lm];
        float beta = intra ? BetaIntra : BetaCoef[lm];
        Span<float> prev = stackalloc float[2];
        int budget = dec.Length * 8;
        for (int i = start; i < end; i++)
        {
            for (int c = 0; c < channels; c++)
            {
                int tell = dec.Tell;
                int qi;
                if (budget - tell >= 15)
                {
                    int pi = 2 * Math.Min(i, 20);
                    qi = dec.Laplace((uint)model[pi] << 7, model[pi + 1] << 6);
                }
                else if (budget - tell >= 2)
                {
                    qi = dec.Icdf(CeltTables.SmallEnergyIcdf, 2);
                    qi = (qi >> 1) ^ -(qi & 1);
                }
                else if (budget - tell >= 1)
                {
                    qi = dec.BitLogp(1) ? -1 : 0;
                }
                else
                {
                    qi = -1;
                }

                float q = qi;
                int k = i + (c * Bands);
                _oldBandE[k] = Math.Max(-9f, _oldBandE[k]);
                _oldBandE[k] = (coef * _oldBandE[k]) + prev[c] + q;
                prev[c] = prev[c] + q - (beta * q);
            }
        }
    }

    /// <summary>unquant_fine_energy (4.3.2.2): each band's fine energy bits, a uniform refinement.</summary>
    private void DecodeFineEnergy(ref RangeDecoder dec, int start, int end, scoped ReadOnlySpan<int> fineQuant, int channels)
    {
        for (int i = start; i < end; i++)
        {
            if (fineQuant[i] <= 0)
            {
                continue;
            }

            for (int c = 0; c < channels; c++)
            {
                int q2 = (int)dec.Bits(fineQuant[i]);
                float offset = ((q2 + 0.5f) * (1 << (14 - fineQuant[i])) * (1f / 16384)) - 0.5f;
                _oldBandE[i + (c * Bands)] += offset;
            }
        }
    }

    /// <summary>unquant_energy_finalise (4.3.2.2): the bits left after PVQ, one more fine bit a band by priority.</summary>
    private void FinaliseEnergy(ref RangeDecoder dec, int start, int end, scoped ReadOnlySpan<int> fineQuant, scoped ReadOnlySpan<int> finePriority, int bitsLeft, int channels)
    {
        for (int prio = 0; prio < 2; prio++)
        {
            for (int i = start; i < end && bitsLeft >= channels; i++)
            {
                if (fineQuant[i] >= CeltAllocation.MaxFineBits || finePriority[i] != prio)
                {
                    continue;
                }

                for (int c = 0; c < channels; c++)
                {
                    int q2 = (int)dec.Bits(1);
                    float offset = (q2 - 0.5f) * (1 << (14 - fineQuant[i] - 1)) * (1f / 16384);
                    _oldBandE[i + (c * Bands)] += offset;
                    bitsLeft--;
                }
            }
        }
    }

    /// <summary>
    /// anti_collapse (4.3.5): a short block of a transient frame that got no pulse is filled with noise at the band's
    /// recent minimum energy, so the band doesn't collapse to silence between transients.
    /// </summary>
    private void AntiCollapse(float[] x, ReadOnlySpan<byte> collapseMasks, int lm, int channels, int size, int start, int end, ReadOnlySpan<int> pulses, uint seed)
    {
        var edges = CeltTables.BandEdges;
        for (int i = start; i < end; i++)
        {
            int n0 = edges[i + 1] - edges[i];

            // The depth in 1/8 bit.
            int depth = (1 + pulses[i]) / (n0 << lm);
            float thresh = 0.5f * OpusMath.Exp2(-0.125f * depth);
            float sqrt1 = 1f / MathF.Sqrt(n0 << lm);
            for (int c = 0; c < channels; c++)
            {
                float prev1 = _oldLogE[(c * Bands) + i];
                float prev2 = _oldLogE2[(c * Bands) + i];
                if (channels == 1)
                {
                    prev1 = Math.Max(prev1, _oldLogE[Bands + i]);
                    prev2 = Math.Max(prev2, _oldLogE2[Bands + i]);
                }

                float ediff = Math.Max(0, _oldBandE[(c * Bands) + i] - Math.Min(prev1, prev2));

                // Short blocks have less energy than long ones: twice, or 2 sqrt(2) times at LM 3.
                float r = 2f * OpusMath.Exp2(-ediff);
                if (lm == 3)
                {
                    r *= 1.41421356f;
                }

                r = Math.Min(thresh, r);
                r *= sqrt1;
                int at = (c * size) + (edges[i] << lm);
                bool renormalize = false;
                for (int k = 0; k < 1 << lm; k++)
                {
                    if ((collapseMasks[(i * channels) + c] & (1 << k)) == 0)
                    {
                        for (int j = 0; j < n0; j++)
                        {
                            seed = CeltBands.LcgRand(seed);
                            x[at + (j << lm) + k] = (seed & 0x8000) != 0 ? r : -r;
                        }

                        renormalize = true;
                    }
                }

                if (renormalize)
                {
                    CeltBands.Renormalise(x.AsSpan(at, n0 << lm), 1f);
                }
            }
        }
    }
}
