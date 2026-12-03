using static ManagedCodecs.Opus.SilkMath;

namespace ManagedCodecs.Opus;

/// <summary>
/// One channel of SILK (RFC 6716 4.2.7): a frame's side information and excitation from the range decoder, its LPC and
/// LTP parameters, and the synthesis (the inverse noise shaping quantizer) into 16-bit samples at the internal rate.
/// Integer throughout, as the RFC's code computes it, so its samples are the reference's. Packet loss concealment and
/// comfort noise are not here yet: without loss they leave the samples as they are.
/// </summary>
internal sealed class SilkChannelDecoder
{
    /// <summary>Signal types (RFC 6716 4.2.7.3).</summary>
    public const int NoVoiceActivity = 0;

    /// <summary>Unvoiced speech.</summary>
    public const int Unvoiced = 1;

    /// <summary>Voiced speech: with pitch lags and LTP.</summary>
    public const int Voiced = 2;

    /// <summary>Conditional coding (RFC 6716 4.2.7.4): the first gain coded on its own, LTP scaling read.</summary>
    public const int CodeIndependently = 0;

    /// <summary>The first gain coded on its own, without LTP scaling (a side frame after mid-only ones).</summary>
    public const int CodeIndependentlyNoLtpScaling = 1;

    /// <summary>The first gain coded against the previous frame's.</summary>
    public const int CodeConditionally = 2;

    private const int MaxFrameLength = 320;
    private const int MaxSubframeLength = 80;
    private const int MaxLpcOrder = 16;
    private const int LtpOrder = 5;
    private const int ShellBlock = 16;
    private const int MaxPulses = 16;
    private const int QuantLevelAdjustQ10 = 80;
    private const int NLevelsQGain = 64;
    private const int MinDeltaGainQuant = -4;
    private const int MaxDeltaGainQuant = 36;
    private const int GainOffset = (2 * 128 / 6) + (16 * 128); // MIN_QGAIN_DB = 2
    private const int GainInvScaleQ16 = 65536 * ((88 - 2) * 128 / 6) / (NLevelsQGain - 1); // MAX_QGAIN_DB = 88

    // The decoder's state (silk_decoder_state), as silk_init_decoder leaves it: zero but for the few below.
    private readonly int[] _excQ14 = new int[MaxFrameLength];
    private readonly int[] _sLpcQ14 = new int[MaxLpcOrder];
    private readonly short[] _outBuf = new short[MaxFrameLength + (2 * MaxSubframeLength)];
    private readonly short[] _prevNlsfQ15 = new short[MaxLpcOrder];
    private int _prevGainQ16 = 65536;
    private int _lagPrev;
    private int _lastGainIndex;
    private int _subframeLength;
    private int _ltpMemLength;
    private int _lpcOrder;
    private bool _firstFrameAfterReset = true;
    private int _ecPrevSignalType;
    private int _ecPrevLagIndex;
    private SilkNlsfCodebook _codebook = SilkNlsfCodebook.NarrowAndMedium;
    private int _prevSignalType;
    private int _lossCount;

    // Packet loss concealment (silk_PLC_struct; RFC 6716 4.4, not normative: the reference's).
    private readonly short[] _plcLtpCoefQ14 = new short[LtpOrder];
    private readonly short[] _plcPrevLpcQ12 = new short[MaxLpcOrder];
    private readonly int[] _plcPrevGainQ16 = new int[2];
    private int _plcPitchLQ8;
    private bool _plcLastFrameLost;
    private int _plcRandSeed;
    private short _plcRandScaleQ14;
    private int _plcConcEnergy;
    private int _plcConcEnergyShift;
    private int _plcPrevLtpScaleQ14;
    private int _plcFsKHz;
    private int _plcSubframes;
    private int _plcSubframeLength;

    // Comfort noise (silk_CNG_struct): its excitation, smoothed NLSFs and gain, kept up while frames come, used when lost.
    private readonly int[] _cngExcBufQ14 = new int[MaxFrameLength];
    private readonly short[] _cngSmoothNlsfQ15 = new short[MaxLpcOrder];
    private readonly int[] _cngSynthState = new int[MaxLpcOrder];
    private int _cngSmoothGainQ16;
    private int _cngRandSeed;
    private int _cngFsKHz;
    private int _resamplerInputKHz; // the internal rate the resampler was set up for (0: none yet)

    // The frame's quantization indices (SideInfoIndices).
    private readonly int[] _gainIndices = new int[4];
    private readonly sbyte[] _nlsfIndices = new sbyte[MaxLpcOrder + 1];
    private readonly int[] _ltpIndex = new int[4];
    private int _signalType;
    private int _quantOffsetType;
    private int _nlsfInterpCoefQ2;
    private int _lagIndex;
    private int _contourIndex;
    private int _perIndex;
    private int _ltpScaleIndex;
    private int _seed;

    // The frame's parameters (silk_decoder_control), and scratch.
    private readonly int[] _pitchL = new int[4];
    private readonly int[] _gainsQ16 = new int[4];
    private readonly short[][] _predCoefQ12 = [new short[MaxLpcOrder], new short[MaxLpcOrder]];
    private readonly short[] _ltpCoefQ14 = new short[4 * LtpOrder];
    private readonly int[] _pulses = new int[MaxFrameLength + ShellBlock];
    private readonly short[] _sLtp = new short[MaxFrameLength];
    private readonly int[] _sLtpQ15 = new int[2 * MaxFrameLength];
    private readonly int[] _resQ14 = new int[MaxSubframeLength];
    private readonly int[] _lpcScratchQ14 = new int[MaxSubframeLength + MaxLpcOrder];
    private int _ltpScaleQ14;

    /// <summary>The last frame's signal type (<see cref="NoVoiceActivity"/>, <see cref="Unvoiced"/> or <see cref="Voiced"/>).</summary>
    public int SignalType => _signalType;

    /// <summary>The internal rate, in kHz (8, 12 or 16; 0 before the first frame).</summary>
    public int SampleRateKHz { get; private set; }

    /// <summary>The subframes a frame (2 or 4: 10 or 20 ms).</summary>
    public int Subframes { get; set; } = 4;

    /// <summary>The samples a frame at the internal rate.</summary>
    public int FrameLength { get; private set; }

    /// <summary>The SILK frames in the current packet (1 to 3).</summary>
    public int FramesPerPacket { get; set; }

    /// <summary>The frames of the current packet decoded so far.</summary>
    public int FramesDecoded { get; set; }

    /// <summary>Each frame's voice activity flag.</summary>
    public bool[] VadFlags { get; } = new bool[3];

    /// <summary>Whether the packet has LBRR (redundant) frames for this channel.</summary>
    public bool LbrrFlag { get; set; }

    /// <summary>Which of the packet's frames have an LBRR frame.</summary>
    public bool[] LbrrFlags { get; } = new bool[3];

    /// <summary>The resampler to the output rate.</summary>
    public SilkResampler Resampler { get; set; } = new();

    /// <summary>silk_init_decoder: the state of a new decoder.</summary>
    public void Reset()
    {
        Array.Clear(_excQ14);
        Array.Clear(_sLpcQ14);
        Array.Clear(_outBuf);
        Array.Clear(_prevNlsfQ15);
        _prevGainQ16 = 65536;
        _lagPrev = 0;
        _lastGainIndex = 0;
        SampleRateKHz = 0;
        FrameLength = 0;
        _subframeLength = 0;
        _ltpMemLength = 0;
        _lpcOrder = 0;
        _firstFrameAfterReset = true;
        _ecPrevSignalType = 0;
        _ecPrevLagIndex = 0;
        FramesPerPacket = 0;
        FramesDecoded = 0;
        Subframes = 0;
        _resamplerInputKHz = 0;
        Resampler = new SilkResampler();
        _prevSignalType = NoVoiceActivity;
        Array.Clear(VadFlags);
        Array.Clear(LbrrFlags);
        LbrrFlag = false;
        _lossCount = 0;
        Array.Clear(_plcLtpCoefQ14);
        Array.Clear(_plcPrevLpcQ12);
        _plcLastFrameLost = false;
        _plcRandSeed = 0;
        _plcRandScaleQ14 = 0;
        _plcConcEnergy = 0;
        _plcConcEnergyShift = 0;
        _plcPrevLtpScaleQ14 = 0;
        _plcFsKHz = 0;
        Array.Clear(_cngExcBufQ14);
        Array.Clear(_cngSynthState);
        _cngFsKHz = 0;
        ResetConcealment();
        ResetComfortNoise();
    }

    /// <summary>The last gain index forgotten after a loss, so the energy does not bounce back (dec_API.c).</summary>
    public void ForgetGain() => _lastGainIndex = 10;

    /// <summary>silk_PLC_Reset.</summary>
    private void ResetConcealment()
    {
        _plcPitchLQ8 = FrameLength << 7;
        _plcPrevGainQ16[0] = 1 << 16;
        _plcPrevGainQ16[1] = 1 << 16;
        _plcSubframeLength = 20;
        _plcSubframes = 2;
    }

    /// <summary>silk_CNG_Reset: the smoothed NLSFs evenly spaced.</summary>
    private void ResetComfortNoise()
    {
        int step = short.MaxValue / (_lpcOrder + 1);
        int acc = 0;
        for (int i = 0; i < _lpcOrder; i++)
        {
            acc += step;
            _cngSmoothNlsfQ15[i] = (short)acc;
        }

        _cngSmoothGainQ16 = 0;
        _cngRandSeed = 3176576;
    }

    /// <summary>Clears what a side channel predicts from, for its first frame after mid-only ones (dec_API.c).</summary>
    public void ResetPrediction()
    {
        Array.Clear(_outBuf);
        Array.Clear(_sLpcQ14);
        _lagPrev = 100;
        _lastGainIndex = 10;
        _prevSignalType = NoVoiceActivity;
        _firstFrameAfterReset = true;
    }

    /// <summary>silk_decoder_set_fs: the internal rate (8, 12 or 16 kHz) and frame length, for the output at 48 kHz.</summary>
    public void SetSampleRate(int fsKHz)
    {
        _subframeLength = 5 * fsKHz;
        int frameLength = Subframes * _subframeLength;
        if (_resamplerInputKHz != fsKHz)
        {
            Resampler = new SilkResampler(fsKHz);
            _resamplerInputKHz = fsKHz;
        }

        if (SampleRateKHz != fsKHz || frameLength != FrameLength)
        {
            if (SampleRateKHz != fsKHz)
            {
                _ltpMemLength = 20 * fsKHz;
                _codebook = fsKHz == 16 ? SilkNlsfCodebook.Wide : SilkNlsfCodebook.NarrowAndMedium;
                _lpcOrder = _codebook.Order;
                _firstFrameAfterReset = true;
                _lagPrev = 100;
                _lastGainIndex = 10;
                _prevSignalType = NoVoiceActivity;
                Array.Clear(_outBuf);
                Array.Clear(_sLpcQ14);
            }

            SampleRateKHz = fsKHz;
            FrameLength = frameLength;
        }
    }

    /// <summary>
    /// silk_decode_indices and silk_decode_pulses for an LBRR frame of a normal decode: read past, its values unused but
    /// the conditional coding state updated as the reference updates it.
    /// </summary>
    public void SkipLbrrFrame(ref RangeDecoder dec, int frameIndex, int condCoding)
    {
        DecodeIndices(ref dec, frameIndex, true, condCoding);
        DecodePulses(ref dec);
    }

    /// <summary>silk_decode_frame without loss: one frame (10 or 20 ms) into <paramref name="output"/>, <see cref="FrameLength"/> samples.</summary>
    public void DecodeFrame(ref RangeDecoder dec, Span<short> output, int condCoding, bool lbrr = false)
    {
        DecodeIndices(ref dec, FramesDecoded, lbrr, condCoding);
        DecodePulses(ref dec);
        DecodeParameters(condCoding);
        DecodeCore(output);
        CheckConcealmentRate();
        UpdateConcealment();
        _lossCount = 0;
        _prevSignalType = _signalType;
        _firstFrameAfterReset = false;
        FinishFrame(output);
    }

    /// <summary>silk_decode_frame for a lost frame: <see cref="FrameLength"/> samples concealed (4.4; not normative).</summary>
    public void DecodeLost(Span<short> output)
    {
        _ltpScaleQ14 = 0;
        CheckConcealmentRate();
        Conceal(output);
        _lossCount++;
        FinishFrame(output);
    }

    /// <summary>The output history (the LTP's re-whitening input), the glue after a loss, comfort noise, the last lag.</summary>
    private void FinishFrame(Span<short> output)
    {
        int moved = _ltpMemLength - FrameLength;
        Array.Copy(_outBuf, FrameLength, _outBuf, 0, moved);
        output[..FrameLength].CopyTo(_outBuf.AsSpan(moved));
        GlueFrames(output[..FrameLength]);
        ComfortNoise(output[..FrameLength]);
        _lagPrev = _pitchL[Subframes - 1];
    }

    private void CheckConcealmentRate()
    {
        if (SampleRateKHz != _plcFsKHz)
        {
            ResetConcealment();
            _plcFsKHz = SampleRateKHz;
        }
    }

    /// <summary>silk_decode_indices (RFC 6716 4.2.7.3 to 4.2.7.7).</summary>
    private void DecodeIndices(ref RangeDecoder dec, int frameIndex, bool lbrr, int condCoding)
    {
        int ix = lbrr || VadFlags[frameIndex]
            ? dec.Icdf(SilkTables.TypeOffsetVad, 8) + 2
            : dec.Icdf(SilkTables.TypeOffsetNoVad, 8);
        _signalType = ix >> 1;
        _quantOffsetType = ix & 1;

        // Gains: the first on its own (its top bits by signal type, then three more) or against the last frame's.
        if (condCoding == CodeConditionally)
        {
            _gainIndices[0] = dec.Icdf(SilkTables.DeltaGain, 8);
        }
        else
        {
            _gainIndices[0] = dec.Icdf(SilkTables.Gain.Slice(_signalType * 8, 8), 8) << 3;
            _gainIndices[0] += dec.Icdf(SilkTables.Uniform8, 8);
        }

        for (int i = 1; i < Subframes; i++)
        {
            _gainIndices[i] = dec.Icdf(SilkTables.DeltaGain, 8);
        }

        // NLSFs: the first stage, then each coefficient's residual (with an escape past ±4).
        _nlsfIndices[0] = (sbyte)dec.Icdf(_codebook.Cb1Icdf.Slice((_signalType >> 1) * SilkNlsfCodebook.Vectors), 8);
        Span<short> ecIx = stackalloc short[MaxLpcOrder];
        Span<byte> predQ8 = stackalloc byte[MaxLpcOrder];
        _codebook.Unpack(ecIx, predQ8, _nlsfIndices[0]);
        for (int i = 0; i < _codebook.Order; i++)
        {
            int value = dec.Icdf(_codebook.EcIcdf.Slice(ecIx[i]), 8);
            if (value == 0)
            {
                value -= dec.Icdf(SilkTables.NlsfExt, 8);
            }
            else if (value == 2 * SilkLpc.NlsfQuantMaxAmplitude)
            {
                value += dec.Icdf(SilkTables.NlsfExt, 8);
            }

            _nlsfIndices[i + 1] = (sbyte)(value - SilkLpc.NlsfQuantMaxAmplitude);
        }

        _nlsfInterpCoefQ2 = Subframes == 4 ? dec.Icdf(SilkTables.NlsfInterpolationFactor, 8) : 4;

        if (_signalType == Voiced)
        {
            // The pitch lag: relative to the last frame's where it was voiced too, else absolute.
            bool absolute = true;
            if (condCoding == CodeConditionally && _ecPrevSignalType == Voiced)
            {
                int delta = dec.Icdf(SilkTables.PitchDelta, 8);
                if (delta > 0)
                {
                    _lagIndex = (short)(_ecPrevLagIndex + (delta - 9));
                    absolute = false;
                }
            }

            if (absolute)
            {
                _lagIndex = dec.Icdf(SilkTables.PitchLag, 8) * (SampleRateKHz >> 1);
                _lagIndex += dec.Icdf(SampleRateKHz switch { 16 => SilkTables.Uniform8, 12 => SilkTables.Uniform6, _ => SilkTables.Uniform4 }, 8);
            }

            _ecPrevLagIndex = _lagIndex;
            var contour = SampleRateKHz == 8
                ? (Subframes == 4 ? SilkTables.PitchContourNb : SilkTables.PitchContour10MsNb)
                : (Subframes == 4 ? SilkTables.PitchContour : SilkTables.PitchContour10Ms);
            _contourIndex = dec.Icdf(contour, 8);

            // LTP: the codebook (periodicity), a vector a subframe, and the scaling.
            _perIndex = dec.Icdf(SilkTables.LtpPerIndex, 8);
            var gainIcdf = _perIndex switch { 0 => SilkTables.LtpGain0, 1 => SilkTables.LtpGain1, _ => SilkTables.LtpGain2 };
            for (int k = 0; k < Subframes; k++)
            {
                _ltpIndex[k] = dec.Icdf(gainIcdf, 8);
            }

            _ltpScaleIndex = condCoding == CodeIndependently ? dec.Icdf(SilkTables.LtpScale, 8) : 0;
        }

        _ecPrevSignalType = _signalType;
        _seed = dec.Icdf(SilkTables.Uniform4, 8);
    }

    /// <summary>silk_decode_pulses (RFC 6716 4.2.7.8): the excitation's pulses, signed.</summary>
    private void DecodePulses(ref RangeDecoder dec)
    {
        var pulses = _pulses;
        int rateLevel = dec.Icdf(SilkTables.RateLevels.Slice((_signalType >> 1) * 9, 9), 8);
        int blocks = (FrameLength + ShellBlock - 1) / ShellBlock;
        Span<int> sumPulses = stackalloc int[(MaxFrameLength / ShellBlock) + 1];
        Span<int> lshifts = stackalloc int[(MaxFrameLength / ShellBlock) + 1];
        var perBlock = SilkTables.PulsesPerBlock;
        for (int i = 0; i < blocks; i++)
        {
            // Each block's pulse count; 17 means one more least significant bit a pulse (and the count again).
            lshifts[i] = 0;
            sumPulses[i] = dec.Icdf(perBlock.Slice(rateLevel * 18, 18), 8);
            while (sumPulses[i] == MaxPulses + 1)
            {
                lshifts[i]++;
                sumPulses[i] = dec.Icdf(perBlock.Slice((9 * 18) + (lshifts[i] == 10 ? 1 : 0), 18 - (lshifts[i] == 10 ? 1 : 0)), 8);
            }
        }

        for (int i = 0; i < blocks; i++)
        {
            var block = pulses.AsSpan(i * ShellBlock, ShellBlock);
            if (sumPulses[i] > 0)
            {
                ShellDecode(ref dec, block, sumPulses[i]);
            }
            else
            {
                block.Clear();
            }
        }

        for (int i = 0; i < blocks; i++)
        {
            if (lshifts[i] > 0)
            {
                var block = pulses.AsSpan(i * ShellBlock, ShellBlock);
                for (int k = 0; k < ShellBlock; k++)
                {
                    int abs = block[k];
                    for (int j = 0; j < lshifts[i]; j++)
                    {
                        abs = (abs << 1) + dec.Icdf(SilkTables.Lsb, 8);
                    }

                    block[k] = abs;
                }

                sumPulses[i] |= lshifts[i] << 5;
            }
        }

        // Signs, a block at a time, their probability by signal type, offset and the block's pulse count.
        Span<byte> icdf = [0, 0];
        var signTable = SilkTables.Sign.Slice(7 * (_quantOffsetType + (_signalType << 1)), 7);
        int signBlocks = (FrameLength + (ShellBlock / 2)) >> 4;
        for (int i = 0; i < signBlocks; i++)
        {
            int p = sumPulses[i];
            if (p > 0)
            {
                icdf[0] = signTable[Math.Min(p & 0x1F, 6)];
                var block = pulses.AsSpan(i * ShellBlock, ShellBlock);
                for (int j = 0; j < ShellBlock; j++)
                {
                    if (block[j] > 0)
                    {
                        block[j] *= (dec.Icdf(icdf, 8) << 1) - 1;
                    }
                }
            }
        }
    }

    /// <summary>silk_shell_decoder: a block's 16 pulse magnitudes, split in halves from the total down.</summary>
    private static void ShellDecode(ref RangeDecoder dec, scoped Span<int> pulses0, int pulses4)
    {
        Span<int> pulses3 = stackalloc int[2];
        Span<int> pulses2 = stackalloc int[4];
        Span<int> pulses1 = stackalloc int[8];
        Split(ref dec, pulses3, 0, pulses4, SilkTables.ShellCodeTable3);
        Split(ref dec, pulses2, 0, pulses3[0], SilkTables.ShellCodeTable2);
        Split(ref dec, pulses1, 0, pulses2[0], SilkTables.ShellCodeTable1);
        Split(ref dec, pulses0, 0, pulses1[0], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses0, 2, pulses1[1], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses1, 2, pulses2[1], SilkTables.ShellCodeTable1);
        Split(ref dec, pulses0, 4, pulses1[2], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses0, 6, pulses1[3], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses2, 2, pulses3[1], SilkTables.ShellCodeTable2);
        Split(ref dec, pulses1, 4, pulses2[2], SilkTables.ShellCodeTable1);
        Split(ref dec, pulses0, 8, pulses1[4], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses0, 10, pulses1[5], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses1, 6, pulses2[3], SilkTables.ShellCodeTable1);
        Split(ref dec, pulses0, 12, pulses1[6], SilkTables.ShellCodeTable0);
        Split(ref dec, pulses0, 14, pulses1[7], SilkTables.ShellCodeTable0);
    }

    private static void Split(ref RangeDecoder dec, scoped Span<int> children, int at, int p, scoped ReadOnlySpan<byte> table)
    {
        if (p > 0)
        {
            children[at] = dec.Icdf(table.Slice(SilkTables.ShellCodeTableOffsets[p]), 8);
            children[at + 1] = p - children[at];
        }
        else
        {
            children[at] = 0;
            children[at + 1] = 0;
        }
    }

    /// <summary>silk_decode_parameters: gains, LPC coefficients (two sets: interpolated, then the frame's), pitch and LTP.</summary>
    private void DecodeParameters(int condCoding)
    {
        DequantizeGains(condCoding == CodeConditionally);

        Span<short> nlsfQ15 = stackalloc short[MaxLpcOrder];
        SilkLpc.NlsfDecode(nlsfQ15, _nlsfIndices, _codebook);
        SilkLpc.NlsfToLpc(_predCoefQ12[1], nlsfQ15, _lpcOrder);
        if (_firstFrameAfterReset)
        {
            _nlsfInterpCoefQ2 = 4;
        }

        if (_nlsfInterpCoefQ2 < 4)
        {
            // The first half's NLSFs between the last frame's and this one's.
            Span<short> nlsf0Q15 = stackalloc short[MaxLpcOrder];
            for (int i = 0; i < _lpcOrder; i++)
            {
                nlsf0Q15[i] = (short)(_prevNlsfQ15[i] + ((_nlsfInterpCoefQ2 * (nlsfQ15[i] - _prevNlsfQ15[i])) >> 2));
            }

            SilkLpc.NlsfToLpc(_predCoefQ12[0], nlsf0Q15, _lpcOrder);
        }
        else
        {
            _predCoefQ12[1].AsSpan(0, _lpcOrder).CopyTo(_predCoefQ12[0]);
        }

        nlsfQ15[.._lpcOrder].CopyTo(_prevNlsfQ15);
        if (_lossCount > 0)
        {
            // The first frame after a loss: its filters' bandwidth widened a little.
            const int BweAfterLossQ16 = 63570;
            SilkLpc.BandwidthExpand(_predCoefQ12[0].AsSpan(0, _lpcOrder), BweAfterLossQ16);
            SilkLpc.BandwidthExpand(_predCoefQ12[1].AsSpan(0, _lpcOrder), BweAfterLossQ16);
        }

        if (_signalType == Voiced)
        {
            DecodePitch();
            var codebook = _perIndex switch { 0 => SilkTables.LtpGainVq0, 1 => SilkTables.LtpGainVq1, _ => SilkTables.LtpGainVq2 };
            for (int k = 0; k < Subframes; k++)
            {
                for (int i = 0; i < LtpOrder; i++)
                {
                    _ltpCoefQ14[(k * LtpOrder) + i] = (short)(codebook[(_ltpIndex[k] * LtpOrder) + i] << 7);
                }
            }

            _ltpScaleQ14 = SilkTables.LtpScalesQ14[_ltpScaleIndex];
        }
        else
        {
            Array.Clear(_pitchL);
            Array.Clear(_ltpCoefQ14);
            _perIndex = 0;
            _ltpScaleQ14 = 0;
        }
    }

    /// <summary>silk_gains_dequant (RFC 6716 4.2.7.4): each subframe's gain, Q16, from its index.</summary>
    private void DequantizeGains(bool conditional)
    {
        for (int k = 0; k < Subframes; k++)
        {
            if (k == 0 && !conditional)
            {
                // At most 16 steps (about 18 dB) down from the last frame's.
                _lastGainIndex = Math.Max(_gainIndices[k], _lastGainIndex - 16);
            }
            else
            {
                int delta = _gainIndices[k] + MinDeltaGainQuant;
                int doubleStepThreshold = (2 * MaxDeltaGainQuant) - NLevelsQGain + _lastGainIndex;
                _lastGainIndex += delta > doubleStepThreshold ? (delta << 1) - doubleStepThreshold : delta;
            }

            _lastGainIndex = Limit(_lastGainIndex, 0, NLevelsQGain - 1);
            _gainsQ16[k] = Log2Lin(Math.Min(Smulwb(GainInvScaleQ16, _lastGainIndex) + GainOffset, 3967));
        }
    }

    /// <summary>silk_decode_pitch: each subframe's lag from the frame's and the contour.</summary>
    private void DecodePitch()
    {
        var table = SampleRateKHz == 8
            ? (Subframes == 4 ? SilkTables.CbLagsStage2 : SilkTables.CbLagsStage2_10Ms)
            : (Subframes == 4 ? SilkTables.CbLagsStage3 : SilkTables.CbLagsStage3_10Ms);
        int size = table.Length / Subframes;

        int minLag = 2 * SampleRateKHz;
        int maxLag = 18 * SampleRateKHz;
        int lag = minLag + _lagIndex;
        for (int k = 0; k < Subframes; k++)
        {
            _pitchL[k] = Limit(lag + table[(k * size) + _contourIndex], minLag, maxLag);
        }
    }

    /// <summary>silk_decode_core (RFC 6716 4.2.7.9): the excitation through the LTP and LPC synthesis filters, scaled by the gains.</summary>
    private void DecodeCore(Span<short> xq)
    {
        int offsetQ10 = SilkTables.QuantizationOffsetsQ10[((_signalType >> 1) * 2) + _quantOffsetType];
        bool nlsfInterpolation = _nlsfInterpCoefQ2 < 4;

        // The excitation: pulses with the quantization offset, signs scrambled by the seed's generator.
        int seed = _seed;
        for (int i = 0; i < FrameLength; i++)
        {
            seed = Rand(seed);
            int e = _pulses[i] << 14;
            if (e > 0)
            {
                e -= QuantLevelAdjustQ10 << 4;
            }
            else if (e < 0)
            {
                e += QuantLevelAdjustQ10 << 4;
            }

            e += offsetQ10 << 4;
            _excQ14[i] = seed < 0 ? -e : e;
            seed += _pulses[i];
        }

        var sLpc = _lpcScratchQ14;
        _sLpcQ14.CopyTo(sLpc, 0);
        var sLtp = _sLtp;
        var sLtpQ15 = _sLtpQ15;
        int sLtpBufIndex = _ltpMemLength;
        int excAt = 0;
        int xqAt = 0;
        Span<short> aQ12 = stackalloc short[MaxLpcOrder];
        for (int k = 0; k < Subframes; k++)
        {
            _predCoefQ12[k >> 1].AsSpan(0, _lpcOrder).CopyTo(aQ12);
            var bQ14 = _ltpCoefQ14.AsSpan(k * LtpOrder, LtpOrder);
            int gainQ16 = _gainsQ16[k];
            int gainQ10 = gainQ16 >> 6;
            int invGainQ31 = Inverse32VarQ(gainQ16, 47);

            // A new gain rescales the LPC filter's state.
            int gainAdjQ16 = 1 << 16;
            if (gainQ16 != _prevGainQ16)
            {
                gainAdjQ16 = Div32VarQ(_prevGainQ16, gainQ16, 16);
                for (int i = 0; i < MaxLpcOrder; i++)
                {
                    sLpc[i] = Smulww(gainAdjQ16, sLpc[i]);
                }
            }

            _prevGainQ16 = gainQ16;

            // After a voiced loss, an unvoiced frame's first half keeps a weak pitch, to avoid an abrupt change.
            int signalType = _signalType;
            if (_lossCount > 0 && _prevSignalType == Voiced && _signalType != Voiced && k < 2)
            {
                bQ14.Clear();
                bQ14[LtpOrder / 2] = 4096; // 0.25 in Q14
                signalType = Voiced;
                _pitchL[k] = _lagPrev;
            }

            int lag = 0;
            if (signalType == Voiced)
            {
                lag = _pitchL[k];

                // Re-whitening: the LTP's history from the output so far, by this subframe's filter.
                if (k == 0 || (k == 2 && nlsfInterpolation))
                {
                    int startIndex = _ltpMemLength - lag - _lpcOrder - (LtpOrder / 2);
                    if (k == 2)
                    {
                        xq[..(2 * _subframeLength)].CopyTo(_outBuf.AsSpan(_ltpMemLength));
                    }

                    SilkLpc.AnalysisFilter(sLtp.AsSpan(startIndex), _outBuf.AsSpan(startIndex + (k * _subframeLength)), aQ12, _ltpMemLength - startIndex, _lpcOrder);
                    if (k == 0)
                    {
                        // LTP scaling, against error propagation from earlier packets.
                        invGainQ31 = Smulwb(invGainQ31, _ltpScaleQ14) << 2;
                    }

                    for (int i = 0; i < lag + (LtpOrder / 2); i++)
                    {
                        sLtpQ15[sLtpBufIndex - i - 1] = Smulwb(invGainQ31, sLtp[_ltpMemLength - i - 1]);
                    }
                }
                else if (gainAdjQ16 != 1 << 16)
                {
                    for (int i = 0; i < lag + (LtpOrder / 2); i++)
                    {
                        sLtpQ15[sLtpBufIndex - i - 1] = Smulww(gainAdjQ16, sLtpQ15[sLtpBufIndex - i - 1]);
                    }
                }
            }

            int[] residual;
            int residualAt;
            if (signalType == Voiced)
            {
                // Long-term prediction: five taps around the lag.
                int lagAt = sLtpBufIndex - lag + (LtpOrder / 2);
                for (int i = 0; i < _subframeLength; i++)
                {
                    int ltpPredQ13 = 2;
                    ltpPredQ13 = Smlawb(ltpPredQ13, sLtpQ15[lagAt], bQ14[0]);
                    ltpPredQ13 = Smlawb(ltpPredQ13, sLtpQ15[lagAt - 1], bQ14[1]);
                    ltpPredQ13 = Smlawb(ltpPredQ13, sLtpQ15[lagAt - 2], bQ14[2]);
                    ltpPredQ13 = Smlawb(ltpPredQ13, sLtpQ15[lagAt - 3], bQ14[3]);
                    ltpPredQ13 = Smlawb(ltpPredQ13, sLtpQ15[lagAt - 4], bQ14[4]);
                    lagAt++;
                    _resQ14[i] = _excQ14[excAt + i] + (ltpPredQ13 << 1);
                    sLtpQ15[sLtpBufIndex] = _resQ14[i] << 1;
                    sLtpBufIndex++;
                }

                residual = _resQ14;
                residualAt = 0;
            }
            else
            {
                residual = _excQ14;
                residualAt = excAt;
            }

            // Short-term prediction, then the gain.
            for (int i = 0; i < _subframeLength; i++)
            {
                int lpcPredQ10 = _lpcOrder >> 1;
                for (int j = 0; j < _lpcOrder; j++)
                {
                    lpcPredQ10 = Smlawb(lpcPredQ10, sLpc[MaxLpcOrder + i - j - 1], aQ12[j]);
                }

                sLpc[MaxLpcOrder + i] = residual[residualAt + i] + (lpcPredQ10 << 4);
                xq[xqAt + i] = (short)Sat16(RshiftRound(Smulww(sLpc[MaxLpcOrder + i], gainQ10), 8));
            }

            Array.Copy(sLpc, _subframeLength, sLpc, 0, MaxLpcOrder);
            excAt += _subframeLength;
            xqAt += _subframeLength;
        }

        Array.Copy(sLpc, _sLpcQ14, MaxLpcOrder);
    }

    /// <summary>silk_PLC_update: what a loss would conceal from, after a good frame: its strongest pitch pulse, filter and gains.</summary>
    private void UpdateConcealment()
    {
        int ltpGainQ14 = 0;
        if (_signalType == Voiced)
        {
            // The last subframe holding a pitch pulse: its LTP taps, if the strongest, and its lag.
            for (int j = 0; j * _subframeLength < _pitchL[Subframes - 1]; j++)
            {
                if (j == Subframes)
                {
                    break;
                }

                int sub = Subframes - 1 - j;
                int gain = 0;
                for (int i = 0; i < LtpOrder; i++)
                {
                    gain += _ltpCoefQ14[(sub * LtpOrder) + i];
                }

                if (gain > ltpGainQ14)
                {
                    ltpGainQ14 = gain;
                    _ltpCoefQ14.AsSpan(sub * LtpOrder, LtpOrder).CopyTo(_plcLtpCoefQ14);
                    _plcPitchLQ8 = _pitchL[sub] << 8;
                }
            }

            // One centre tap of the summed gain, kept between 0.7 and 0.95.
            Array.Clear(_plcLtpCoefQ14);
            _plcLtpCoefQ14[LtpOrder / 2] = (short)ltpGainQ14;
            if (ltpGainQ14 < 11469)
            {
                int scaleQ10 = (11469 << 10) / Math.Max(ltpGainQ14, 1);
                for (int i = 0; i < LtpOrder; i++)
                {
                    _plcLtpCoefQ14[i] = (short)(Smulbb(_plcLtpCoefQ14[i], scaleQ10) >> 10);
                }
            }
            else if (ltpGainQ14 > 15565)
            {
                int scaleQ14 = (15565 << 14) / Math.Max(ltpGainQ14, 1);
                for (int i = 0; i < LtpOrder; i++)
                {
                    _plcLtpCoefQ14[i] = (short)(Smulbb(_plcLtpCoefQ14[i], scaleQ14) >> 14);
                }
            }
        }
        else
        {
            _plcPitchLQ8 = (SampleRateKHz * 18) << 8;
            Array.Clear(_plcLtpCoefQ14);
        }

        _predCoefQ12[1].AsSpan(0, _lpcOrder).CopyTo(_plcPrevLpcQ12);
        _plcPrevLtpScaleQ14 = _ltpScaleQ14;
        _plcPrevGainQ16[0] = _gainsQ16[Subframes - 2];
        _plcPrevGainQ16[1] = _gainsQ16[Subframes - 1];
        _plcSubframeLength = _subframeLength;
        _plcSubframes = Subframes;
    }

    /// <summary>
    /// silk_PLC_conceal: a lost frame from the last good one's pitch (its LTP taps fading) and a noise of its own
    /// excitation, through its filter with bandwidth expansion, at its last gain.
    /// </summary>
    private void Conceal(Span<short> frame)
    {
        ReadOnlySpan<short> harmonicAttenuationQ15 = [32440, 31130]; // 0.99, 0.95
        ReadOnlySpan<short> randomAttenuationVoicedQ15 = [31130, 26214]; // 0.95, 0.8
        ReadOnlySpan<short> randomAttenuationUnvoicedQ15 = [32440, 29491]; // 0.99, 0.9
        const int RandBufSize = 128;
        int prevGain0Q10 = _plcPrevGainQ16[0] >> 6;
        int prevGain1Q10 = _plcPrevGainQ16[1] >> 6;
        if (_firstFrameAfterReset)
        {
            Array.Clear(_plcPrevLpcQ12);
        }

        // The noise: the last two subframes' excitation, the quieter one's region.
        int length = _plcSubframeLength;
        Span<short> excBuf = stackalloc short[2 * MaxSubframeLength];
        for (int k = 0; k < 2; k++)
        {
            for (int i = 0; i < length; i++)
            {
                int q14 = _excQ14[i + ((k + _plcSubframes - 2) * length)];
                excBuf[(k * length) + i] = (short)Sat16(Smulww(q14, k == 0 ? prevGain0Q10 : prevGain1Q10) >> 8);
            }
        }

        var (energy1, shift1) = SumSqrShift(excBuf[..length]);
        var (energy2, shift2) = SumSqrShift(excBuf.Slice(length, length));
        int randAt = (energy1 >> shift2) < (energy2 >> shift1)
            ? Math.Max(0, ((_plcSubframes - 1) * length) - RandBufSize)
            : Math.Max(0, (_plcSubframes * length) - RandBufSize);

        var bQ14 = _plcLtpCoefQ14;
        short randScaleQ14 = _plcRandScaleQ14;
        int attenuation = Math.Min(1, _lossCount);
        int harmGainQ15 = harmonicAttenuationQ15[attenuation];
        int randGainQ15 = _prevSignalType == Voiced ? randomAttenuationVoicedQ15[attenuation] : randomAttenuationUnvoicedQ15[attenuation];
        SilkLpc.BandwidthExpand(_plcPrevLpcQ12.AsSpan(0, _lpcOrder), 64881); // 0.99 in Q16
        Span<short> aQ12 = stackalloc short[MaxLpcOrder];
        _plcPrevLpcQ12.AsSpan(0, _lpcOrder).CopyTo(aQ12);

        if (_lossCount == 0)
        {
            // The first lost frame: less noise after a voiced one, or after a filter of high gain.
            randScaleQ14 = 1 << 14;
            if (_prevSignalType == Voiced)
            {
                for (int i = 0; i < LtpOrder; i++)
                {
                    randScaleQ14 -= bQ14[i];
                }

                randScaleQ14 = Math.Max((short)3277, randScaleQ14); // 0.2
                randScaleQ14 = (short)(Smulbb(randScaleQ14, _plcPrevLtpScaleQ14) >> 14);
            }
            else
            {
                int invGainQ30 = SilkLpc.InversePredictionGain(_plcPrevLpcQ12.AsSpan(0, _lpcOrder), _lpcOrder);
                int downScaleQ30 = Math.Min((1 << 30) >> 3, invGainQ30);
                downScaleQ30 = Math.Max((1 << 30) >> 8, downScaleQ30);
                downScaleQ30 <<= 3;
                randGainQ15 = Smulwb(downScaleQ30, randGainQ15) >> 14;
            }
        }

        int seed = _plcRandSeed;
        int lag = RshiftRound(_plcPitchLQ8, 8);
        int bufIndex = _ltpMemLength;

        // The LTP's history re-whitened by the last filter and scaled by the last gain.
        var sLtp = _sLtp;
        var sLtpQ14 = _sLtpQ15;
        int idx = _ltpMemLength - lag - _lpcOrder - (LtpOrder / 2);
        SilkLpc.AnalysisFilter(sLtp.AsSpan(idx), _outBuf.AsSpan(idx), aQ12, _ltpMemLength - idx, _lpcOrder);
        int invGainQ30b = Math.Min(Inverse32VarQ(_plcPrevGainQ16[1], 46), int.MaxValue >> 1);
        for (int i = idx + _lpcOrder; i < _ltpMemLength; i++)
        {
            sLtpQ14[i] = Smulwb(invGainQ30b, sLtp[i]);
        }

        // LTP synthesis: the pitch fading, the lag drifting up, the noise fading.
        for (int k = 0; k < Subframes; k++)
        {
            int predAt = bufIndex - lag + (LtpOrder / 2);
            for (int i = 0; i < _subframeLength; i++)
            {
                int ltpPredQ12 = 2;
                ltpPredQ12 = Smlawb(ltpPredQ12, sLtpQ14[predAt], bQ14[0]);
                ltpPredQ12 = Smlawb(ltpPredQ12, sLtpQ14[predAt - 1], bQ14[1]);
                ltpPredQ12 = Smlawb(ltpPredQ12, sLtpQ14[predAt - 2], bQ14[2]);
                ltpPredQ12 = Smlawb(ltpPredQ12, sLtpQ14[predAt - 3], bQ14[3]);
                ltpPredQ12 = Smlawb(ltpPredQ12, sLtpQ14[predAt - 4], bQ14[4]);
                predAt++;
                seed = Rand(seed);
                int r = (seed >> 25) & (RandBufSize - 1);
                sLtpQ14[bufIndex] = Smlawb(ltpPredQ12, _excQ14[randAt + r], randScaleQ14) << 2;
                bufIndex++;
            }

            for (int j = 0; j < LtpOrder; j++)
            {
                bQ14[j] = (short)(Smulbb(harmGainQ15, bQ14[j]) >> 15);
            }

            randScaleQ14 = (short)(Smulbb(randScaleQ14, randGainQ15) >> 15);
            _plcPitchLQ8 = Smlawb(_plcPitchLQ8, _plcPitchLQ8, 655); // 0.01 in Q16
            _plcPitchLQ8 = Math.Min(_plcPitchLQ8, (18 * SampleRateKHz) << 8);
            lag = RshiftRound(_plcPitchLQ8, 8);
        }

        // LPC synthesis, in place after the LPC state, at the last gain.
        int lpcAt = _ltpMemLength - MaxLpcOrder;
        _sLpcQ14.CopyTo(sLtpQ14, lpcAt);
        for (int i = 0; i < FrameLength; i++)
        {
            int lpcPredQ10 = _lpcOrder >> 1;
            for (int j = 0; j < _lpcOrder; j++)
            {
                lpcPredQ10 = Smlawb(lpcPredQ10, sLtpQ14[lpcAt + MaxLpcOrder + i - j - 1], aQ12[j]);
            }

            sLtpQ14[lpcAt + MaxLpcOrder + i] += lpcPredQ10 << 4;
            frame[i] = (short)Sat16(RshiftRound(Smulww(sLtpQ14[lpcAt + MaxLpcOrder + i], prevGain1Q10), 8));
        }

        Array.Copy(sLtpQ14, lpcAt + FrameLength, _sLpcQ14, 0, MaxLpcOrder);
        _plcRandSeed = seed;
        _plcRandScaleQ14 = randScaleQ14;
        for (int i = 0; i < 4; i++)
        {
            _pitchL[i] = lag;
        }
    }

    /// <summary>silk_PLC_glue_frames: a good frame after concealed ones fades in from their energy if louder.</summary>
    private void GlueFrames(Span<short> frame)
    {
        if (_lossCount > 0)
        {
            (_plcConcEnergy, _plcConcEnergyShift) = SumSqrShift(frame);
            _plcLastFrameLost = true;
            return;
        }

        if (_plcLastFrameLost)
        {
            var (energy, shift) = SumSqrShift(frame);
            if (shift > _plcConcEnergyShift)
            {
                _plcConcEnergy >>= shift - _plcConcEnergyShift;
            }
            else if (shift < _plcConcEnergyShift)
            {
                energy >>= _plcConcEnergyShift - shift;
            }

            if (energy > _plcConcEnergy)
            {
                int lz = Clz32(_plcConcEnergy) - 1;
                _plcConcEnergy <<= lz;
                energy >>= Math.Max(24 - lz, 0);
                int fracQ24 = _plcConcEnergy / Math.Max(energy, 1);
                int gainQ16 = SqrtApprox(fracQ24) << 4;
                int slopeQ16 = (((1 << 16) - gainQ16) / frame.Length) << 2; // 4x steeper: no onset missed after DTX
                for (int i = 0; i < frame.Length; i++)
                {
                    frame[i] = (short)Smulwb(gainQ16, frame[i]);
                    gainQ16 += slopeQ16;
                    if (gainQ16 > 1 << 16)
                    {
                        break;
                    }
                }
            }
        }

        _plcLastFrameLost = false;
    }

    /// <summary>silk_CNG: the comfort noise's estimate kept up in inactive frames, and noise added to concealed ones.</summary>
    private void ComfortNoise(Span<short> frame)
    {
        if (SampleRateKHz != _cngFsKHz)
        {
            ResetComfortNoise();
            _cngFsKHz = SampleRateKHz;
        }

        if (_lossCount == 0 && _prevSignalType == NoVoiceActivity)
        {
            // Smoothed NLSFs, the loudest subframe's excitation, smoothed gains.
            for (int i = 0; i < _lpcOrder; i++)
            {
                _cngSmoothNlsfQ15[i] += (short)Smulwb(_prevNlsfQ15[i] - _cngSmoothNlsfQ15[i], 16348);
            }

            int maxGain = 0;
            int loudest = 0;
            for (int i = 0; i < Subframes; i++)
            {
                if (_gainsQ16[i] > maxGain)
                {
                    maxGain = _gainsQ16[i];
                    loudest = i;
                }
            }

            Array.Copy(_cngExcBufQ14, 0, _cngExcBufQ14, _subframeLength, (Subframes - 1) * _subframeLength);
            Array.Copy(_excQ14, loudest * _subframeLength, _cngExcBufQ14, 0, _subframeLength);
            for (int i = 0; i < Subframes; i++)
            {
                _cngSmoothGainQ16 += Smulwb(_gainsQ16[i] - _cngSmoothGainQ16, 4634);
            }
        }

        if (_lossCount == 0)
        {
            Array.Clear(_cngSynthState, 0, _lpcOrder);
            return;
        }

        // Noise from the stored excitation at the smoothed gain, through the smoothed filter, added.
        int length = frame.Length;
        var signal = new int[MaxFrameLength + MaxLpcOrder];
        int mask = 255;
        while (mask > length)
        {
            mask >>= 1;
        }

        int seed = _cngRandSeed;
        for (int i = 0; i < length; i++)
        {
            seed = Rand(seed);
            int index = (seed >> 24) & mask;
            signal[MaxLpcOrder + i] = (short)Sat16(Smulww(_cngExcBufQ14[index], _cngSmoothGainQ16 >> 4));
        }

        _cngRandSeed = seed;
        Span<short> aQ12 = stackalloc short[MaxLpcOrder];
        SilkLpc.NlsfToLpc(aQ12, _cngSmoothNlsfQ15, _lpcOrder);
        _cngSynthState.CopyTo(signal, 0);
        for (int i = 0; i < length; i++)
        {
            int sumQ6 = _lpcOrder >> 1;
            for (int j = 0; j < _lpcOrder; j++)
            {
                sumQ6 = Smlawb(sumQ6, signal[MaxLpcOrder + i - j - 1], aQ12[j]);
            }

            signal[MaxLpcOrder + i] += sumQ6 << 4;
            frame[i] = (short)Sat16(frame[i] + RshiftRound(sumQ6, 6));
        }

        Array.Copy(signal, length, _cngSynthState, 0, MaxLpcOrder);
    }

    /// <summary>silk_sum_sqr_shift: the energy of 16-bit samples, right-shifted (by an even count) to fit 31 bits with a spare.</summary>
    private static (int Energy, int Shift) SumSqrShift(ReadOnlySpan<short> x)
    {
        int energy = 0;
        int shift = 0;
        int len = x.Length - 1;
        int i;
        for (i = 0; i < len; i += 2)
        {
            energy += (x[i] * x[i]) + (x[i + 1] * x[i + 1]);
            if (energy < 0)
            {
                // The reference leaves i where it is: the next loop counts this pair again, scaled down.
                energy = (int)((uint)energy >> 2);
                shift = 2;
                break;
            }
        }

        for (; i < len; i += 2)
        {
            int tmp = (x[i] * x[i]) + (x[i + 1] * x[i + 1]);
            energy = (int)((uint)energy + ((uint)tmp >> shift));
            if (energy < 0)
            {
                energy = (int)((uint)energy >> 2);
                shift += 2;
            }
        }

        if (i == len)
        {
            energy = (int)((uint)energy + ((uint)(x[i] * x[i]) >> shift));
        }

        if ((energy & 0xC0000000) != 0)
        {
            energy = (int)((uint)energy >> 2);
            shift += 2;
        }

        return (energy, shift);
    }
}
