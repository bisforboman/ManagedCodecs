using static ManagedCodecs.Opus.SilkMath;

namespace ManagedCodecs.Opus;

/// <summary>
/// SILK (RFC 6716 4.2): a packet's frames, mono or mid-side stereo, decoded and resampled to 48 kHz as 16-bit samples
/// (the reference's silk_Decode, one 10 or 20 ms frame a call). Its LBRR (redundant) frames are read past: they are for
/// a decoder that lost the packet before; a lost frame is concealed instead, by the reference's concealment.
/// </summary>
internal sealed class SilkDecoder
{
    /// <summary>silk_Decode's lostFlag: a frame decoded as it is ...</summary>
    public const int Normal = 0;

    /// <summary>... a frame lost, concealed ...</summary>
    public const int Lost = 1;

    /// <summary>... or a lost frame decoded from the next packet's LBRR frames (FLAG_DECODE_LBRR).</summary>
    public const int Lbrr = 2;

    private const int StereoInterpolationMs = 8;
    private const int MaxFrameLength = 320;

    private readonly SilkChannelDecoder[] _channels = [new(), new()];
    private readonly short[][] _internal = [new short[MaxFrameLength + 2], new short[MaxFrameLength + 2]];
    private readonly short[] _resampled = new short[960];
    private readonly int[] _predPrevQ13 = new int[2];
    private readonly short[] _sMid = new short[2];
    private readonly short[] _sSide = new short[2];
    private int _apiChannels;
    private int _internalChannels;
    private bool _prevDecodeOnlyMiddle;

    /// <summary>A decoder that counts what it decodes into <paramref name="statistics"/>.</summary>
    public SilkDecoder(OpusStatistics statistics)
    {
        Statistics = statistics;
    }

    /// <summary>What the frames decoded so far used.</summary>
    public OpusStatistics Statistics { get; }

    /// <summary>silk_InitDecoder: every channel's state anew, and the stereo state (RFC 8251 3).</summary>
    public void Reset()
    {
        foreach (var channel in _channels)
        {
            channel.Reset();
        }

        Array.Clear(_predPrevQ13);
        Array.Clear(_sMid);
        Array.Clear(_sSide);
        _prevDecodeOnlyMiddle = false;
    }

    /// <summary>
    /// silk_Decode: the next 10 or 20 ms of an Opus frame of <paramref name="payloadMs"/> (10 to 60 ms),
    /// coded at <paramref name="internalKHz"/> in <paramref name="streamChannels"/> channels, into
    /// <paramref name="output"/> (interleaved, <paramref name="apiChannels"/> channels at 48 kHz). The first call of a
    /// frame sets <paramref name="newPacket"/>. <paramref name="flag"/> is <see cref="Normal"/>; <see cref="Lost"/>, a frame
    /// concealed (4.4; not normative: the reference's concealment), reading nothing; or <see cref="Lbrr"/>, the packet's
    /// LBRR frame decoded in place of the frame lost before it (in-band FEC, 4.2.5), concealed where it has none.
    /// Returns the samples a channel written.
    /// </summary>
    public int Decode(ref RangeDecoder dec, int internalKHz, int payloadMs, int streamChannels, int apiChannels, bool newPacket, int flag, Span<short> output)
    {
        bool lost = flag == Lost;
        bool lbrr = flag == Lbrr;
        var channels = _channels;
        if (newPacket)
        {
            for (int n = 0; n < streamChannels; n++)
            {
                channels[n].FramesDecoded = 0;
            }
        }

        // Mono to stereo: the second channel starts anew.
        if (streamChannels > _internalChannels)
        {
            channels[1].Reset();
        }

        bool stereoToMono = streamChannels == 1 && _internalChannels == 2 && internalKHz == channels[0].SampleRateKHz;
        if (channels[0].FramesDecoded == 0)
        {
            for (int n = 0; n < streamChannels; n++)
            {
                (channels[n].FramesPerPacket, channels[n].Subframes) = payloadMs switch
                {
                    10 => (1, 2),
                    20 => (1, 4),
                    40 => (2, 4),
                    60 => (3, 4),
                    _ => throw new InvalidDataException($"A SILK frame of {payloadMs} ms."),
                };
                channels[n].SetSampleRate(internalKHz);
            }
        }

        if (apiChannels == 2 && streamChannels == 2 && (_apiChannels == 1 || _internalChannels == 1))
        {
            // Stereo after mono: the side channel's prediction from zero, its resampler where the mid's is.
            Array.Clear(_predPrevQ13);
            Array.Clear(_sSide);
            channels[1].Resampler = channels[0].Resampler.Clone();
        }

        _apiChannels = apiChannels;
        _internalChannels = streamChannels;

        if (!lost && channels[0].FramesDecoded == 0)
        {
            ReadPacketHeader(ref dec, streamChannels, skipLbrr: !lbrr);
        }

        // Stereo: the mid-side predictors, and whether the side channel is coded.
        Span<int> msPredQ13 = stackalloc int[2];
        bool decodeOnlyMiddle = false;
        int frame = channels[0].FramesDecoded;
        if (streamChannels == 2 && (lost || (lbrr && !channels[0].LbrrFlags[frame])))
        {
            // A frame lost (and without an LBRR frame) keeps the last predictors.
            msPredQ13[0] = _predPrevQ13[0];
            msPredQ13[1] = _predPrevQ13[1];
        }
        else if (streamChannels == 2)
        {
            // The mid-only flag where the side has no frame: no voice activity, or no LBRR frame of its own.
            DecodeStereoPrediction(ref dec, msPredQ13);
            if (lbrr ? !channels[1].LbrrFlags[frame] : !channels[1].VadFlags[frame])
            {
                decodeOnlyMiddle = dec.Icdf(SilkTables.StereoOnlyCodeMid, 8) == 1;
            }

            if (decodeOnlyMiddle)
            {
                Statistics.MidOnlyFrames++;
            }
        }

        if (streamChannels == 2 && !decodeOnlyMiddle && _prevDecodeOnlyMiddle)
        {
            channels[1].ResetPrediction();
        }

        // Whether the side channel is decoded: coded in a normal frame, else as before the loss, or its own LBRR frame.
        bool hasSide = flag == Normal
            ? !decodeOnlyMiddle
            : !_prevDecodeOnlyMiddle || (streamChannels == 2 && lbrr && channels[1].LbrrFlags[channels[1].FramesDecoded]);
        int length = 0;
        for (int n = 0; n < streamChannels; n++)
        {
            var samples = _internal[n].AsSpan(2);
            if (n == 0 || hasSide)
            {
                int frameIndex = channels[0].FramesDecoded - n;
                int condCoding = frameIndex <= 0
                    ? SilkChannelDecoder.CodeIndependently
                    : lbrr
                        ? channels[n].LbrrFlags[frameIndex - 1] ? SilkChannelDecoder.CodeConditionally : SilkChannelDecoder.CodeIndependently
                        : n > 0 && _prevDecodeOnlyMiddle
                            ? SilkChannelDecoder.CodeIndependentlyNoLtpScaling // the LTP state is well defined after a skipped side frame
                            : SilkChannelDecoder.CodeConditionally;
                if (flag == Normal || (lbrr && channels[n].LbrrFlags[channels[n].FramesDecoded]))
                {
                    channels[n].DecodeFrame(ref dec, samples, condCoding, lbrr);
                    Statistics.SilkSignalTypes[channels[n].SignalType]++;
                    if (lbrr)
                    {
                        Statistics.RecoveredFrames++;
                    }
                }
                else
                {
                    channels[n].DecodeLost(samples);
                }

                length = channels[n].FrameLength;
            }
            else
            {
                samples[..length].Clear();
            }

            channels[n].FramesDecoded++;
        }

        int fsKHz = channels[0].SampleRateKHz;
        if (apiChannels == 2 && streamChannels == 2)
        {
            MidSideToLeftRight(_internal[0], _internal[1], msPredQ13, fsKHz, length);
        }
        else
        {
            // Mono: the mid channel's one-sample delay kept as the stereo conversion would.
            _sMid.CopyTo(_internal[0], 0);
            _internal[0].AsSpan(length, 2).CopyTo(_sMid);
        }

        int outputLength = length * 48 / fsKHz;
        var resampled = _resampled.AsSpan(0, outputLength);
        for (int n = 0; n < Math.Min(apiChannels, streamChannels); n++)
        {
            channels[n].Resampler.Process(resampled, _internal[n].AsSpan(1, length));
            Interleave(output, resampled, n, apiChannels);
        }

        if (apiChannels == 2 && streamChannels == 1)
        {
            if (stereoToMono)
            {
                // Just after stereo: the right channel through its own resampler, which still holds its history.
                channels[1].Resampler.Process(resampled, _internal[0].AsSpan(1, length));
                Interleave(output, resampled, 1, 2);
            }
            else
            {
                for (int i = 0; i < outputLength; i++)
                {
                    output[(2 * i) + 1] = output[2 * i];
                }
            }
        }

        if (lost)
        {
            // The next good frame's first gain not held near the last one's: the energy can't bounce back up after
            // losses while it was falling.
            for (int n = 0; n < _internalChannels; n++)
            {
                channels[n].ForgetGain();
            }
        }
        else
        {
            _prevDecodeOnlyMiddle = decodeOnlyMiddle;
        }

        return outputLength;
    }

    private static void Interleave(Span<short> output, ReadOnlySpan<short> channel, int c, int channels)
    {
        for (int i = 0; i < channel.Length; i++)
        {
            output[(channels * i) + c] = channel[i];
        }
    }

    /// <summary>
    /// The packet's voice activity and LBRR flags (RFC 6716 4.2.3, 4.2.4), then, unless the LBRR frames are what is
    /// decoded, those frames read past (4.2.5).
    /// </summary>
    private void ReadPacketHeader(ref RangeDecoder dec, int streamChannels, bool skipLbrr)
    {
        var channels = _channels;
        for (int n = 0; n < streamChannels; n++)
        {
            for (int i = 0; i < channels[n].FramesPerPacket; i++)
            {
                channels[n].VadFlags[i] = dec.BitLogp(1);
            }

            channels[n].LbrrFlag = dec.BitLogp(1);
        }

        for (int n = 0; n < streamChannels; n++)
        {
            var flags = channels[n].LbrrFlags;
            Array.Clear(flags);
            if (!channels[n].LbrrFlag)
            {
                continue;
            }

            if (channels[n].FramesPerPacket == 1)
            {
                flags[0] = true;
            }
            else
            {
                var icdf = channels[n].FramesPerPacket == 2 ? SilkTables.LbrrFlags2 : SilkTables.LbrrFlags3;
                int symbol = dec.Icdf(icdf, 8) + 1;
                for (int i = 0; i < channels[n].FramesPerPacket; i++)
                {
                    flags[i] = ((symbol >> i) & 1) != 0;
                }
            }
        }

        if (!skipLbrr)
        {
            return;
        }

        Span<int> unused = stackalloc int[2];
        for (int i = 0; i < channels[0].FramesPerPacket; i++)
        {
            for (int n = 0; n < streamChannels; n++)
            {
                if (!channels[n].LbrrFlags[i])
                {
                    continue;
                }

                if (streamChannels == 2 && n == 0)
                {
                    DecodeStereoPrediction(ref dec, unused);
                    if (!channels[1].LbrrFlags[i])
                    {
                        dec.Icdf(SilkTables.StereoOnlyCodeMid, 8);
                    }
                }

                int condCoding = i > 0 && channels[n].LbrrFlags[i - 1] ? SilkChannelDecoder.CodeConditionally : SilkChannelDecoder.CodeIndependently;
                channels[n].SkipLbrrFrame(ref dec, i, condCoding);
                Statistics.LbrrFrames++;
            }
        }
    }

    /// <summary>silk_stereo_decode_pred (RFC 6716 4.2.7.1): the two mid-to-side predictors, Q13.</summary>
    private static void DecodeStereoPrediction(ref RangeDecoder dec, scoped Span<int> predQ13)
    {
        int n = dec.Icdf(SilkTables.StereoPredJoint, 8);
        Span<int> ix = [0, 0, 0, 0, 0, 0];
        ix[2] = n / 5;
        ix[5] = n - (5 * ix[2]);
        for (int c = 0; c < 2; c++)
        {
            ix[(c * 3) + 0] = dec.Icdf(SilkTables.Uniform3, 8);
            ix[(c * 3) + 1] = dec.Icdf(SilkTables.Uniform5, 8);
        }

        var quant = SilkTables.StereoPredQuantQ13;
        for (int c = 0; c < 2; c++)
        {
            int index = ix[c * 3] + (3 * ix[(c * 3) + 2]);
            int low = quant[index];
            int step = Smulwb(quant[index + 1] - low, 6554); // 0.5 / 5 in Q16
            predQ13[c] = Smlabb(low, step, (2 * ix[(c * 3) + 1]) + 1);
        }

        predQ13[0] -= predQ13[1];
    }

    /// <summary>
    /// silk_stereo_MS_to_LR (RFC 6716 4.2.8): the side channel's prediction from the mid added (its predictors
    /// interpolated over the first 8 ms), then mid and side to left and right. Both buffers hold two samples of the last
    /// frame before this one's.
    /// </summary>
    private void MidSideToLeftRight(short[] x1, short[] x2, ReadOnlySpan<int> predQ13, int fsKHz, int length)
    {
        _sMid.CopyTo(x1, 0);
        _sSide.CopyTo(x2, 0);
        x1.AsSpan(length, 2).CopyTo(_sMid);
        x2.AsSpan(length, 2).CopyTo(_sSide);

        int pred0Q13 = _predPrevQ13[0];
        int pred1Q13 = _predPrevQ13[1];
        int interpolation = StereoInterpolationMs * fsKHz;
        int denomQ16 = (1 << 16) / interpolation;
        int delta0Q13 = RshiftRound(Smulbb(predQ13[0] - _predPrevQ13[0], denomQ16), 16);
        int delta1Q13 = RshiftRound(Smulbb(predQ13[1] - _predPrevQ13[1], denomQ16), 16);
        for (int n = 0; n < length; n++)
        {
            if (n < interpolation)
            {
                pred0Q13 += delta0Q13;
                pred1Q13 += delta1Q13;
            }
            else
            {
                pred0Q13 = predQ13[0];
                pred1Q13 = predQ13[1];
            }

            int sum = (x1[n] + x1[n + 2] + (x1[n + 1] << 1)) << 9;
            sum = Smlawb(x2[n + 1] << 8, sum, pred0Q13);
            sum = Smlawb(sum, x1[n + 1] << 11, pred1Q13);
            x2[n + 1] = (short)Sat16(RshiftRound(sum, 8));
        }

        _predPrevQ13[0] = predQ13[0];
        _predPrevQ13[1] = predQ13[1];
        for (int n = 0; n < length; n++)
        {
            int sum = x1[n + 1] + x2[n + 1];
            int diff = x1[n + 1] - x2[n + 1];
            x1[n + 1] = (short)Sat16(sum);
            x2[n + 1] = (short)Sat16(diff);
        }
    }
}
