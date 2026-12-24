using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static ManagedCodecs.Opus.SilkMath;

namespace ManagedCodecs.Opus;

/// <summary>An NLSF codebook (RFC 6716 4.2.7.5): one for narrowband and mediumband (order 10), one for wideband (16).</summary>
internal sealed class SilkNlsfCodebook
{
    private SilkNlsfCodebook(int order, int quantStepSizeQ16)
    {
        Order = order;
        QuantStepSizeQ16 = quantStepSizeQ16;
    }

    /// <summary>The narrowband and mediumband codebook.</summary>
    public static SilkNlsfCodebook NarrowAndMedium { get; } = new(10, 11796); // 0.18 in Q16

    /// <summary>The wideband codebook.</summary>
    public static SilkNlsfCodebook Wide { get; } = new(16, 9830); // 0.15 in Q16

    /// <summary>The vectors in the first stage.</summary>
    public static int Vectors => 32;

    /// <summary>The LPC order.</summary>
    public int Order { get; }

    /// <summary>The second stage's step size.</summary>
    public int QuantStepSizeQ16 { get; }

    /// <summary>The first stage's vectors, Q8, <see cref="Order"/> each.</summary>
    public ReadOnlySpan<byte> Cb1Q8 => Order == 10 ? SilkTables.NlsfCb1NbMbQ8 : SilkTables.NlsfCb1WbQ8;

    /// <summary>The first stage index's iCDFs: unvoiced, then voiced.</summary>
    public ReadOnlySpan<byte> Cb1Icdf => Order == 10 ? SilkTables.NlsfCb1IcdfNbMb : SilkTables.NlsfCb1IcdfWb;

    /// <summary>The backward predictor's coefficients, Q8: two sets of <see cref="Order"/> - 1.</summary>
    public ReadOnlySpan<byte> PredQ8 => Order == 10 ? SilkTables.NlsfPredNbMbQ8 : SilkTables.NlsfPredWbQ8;

    /// <summary>Per first-stage vector, a byte per coefficient pair: each half picks an iCDF and a predictor.</summary>
    public ReadOnlySpan<byte> EcSel => Order == 10 ? SilkTables.NlsfCb2SelectNbMb : SilkTables.NlsfCb2SelectWb;

    /// <summary>The second stage's iCDFs, 9 symbols each.</summary>
    public ReadOnlySpan<byte> EcIcdf => Order == 10 ? SilkTables.NlsfCb2IcdfNbMb : SilkTables.NlsfCb2IcdfWb;

    /// <summary>The minimum spacings, Q15 (<see cref="Order"/> + 1).</summary>
    public ReadOnlySpan<short> DeltaMinQ15 => Order == 10 ? SilkTables.NlsfDeltaMinNbMbQ15 : SilkTables.NlsfDeltaMinWbQ15;

    /// <summary>silk_NLSF_unpack: each coefficient's second-stage iCDF offset and predictor.</summary>
    public void Unpack(Span<short> ecIx, Span<byte> predQ8, int cb1Index)
    {
        var sel = EcSel.Slice(cb1Index * Order / 2);
        var pred = PredQ8;
        for (int i = 0; i < Order; i += 2)
        {
            int entry = sel[i / 2];
            ecIx[i] = (short)(((entry >> 1) & 7) * ((2 * SilkLpc.NlsfQuantMaxAmplitude) + 1));
            predQ8[i] = pred[i + ((entry & 1) * (Order - 1))];
            ecIx[i + 1] = (short)(((entry >> 5) & 7) * ((2 * SilkLpc.NlsfQuantMaxAmplitude) + 1));
            predQ8[i + 1] = pred[i + (((entry >> 4) & 1) * (Order - 1)) + 1];
        }
    }
}

/// <summary>
/// SILK's linear prediction (RFC 6716 4.2.7.5): NLSFs from their indices, stabilized, to LPC coefficients, kept stable;
/// the LTP's re-whitening filter. Integer throughout, as the RFC's code computes it, with RFC 8251's corrections (6 and
/// 7: wrap-arounds on hostile streams).
/// </summary>
internal static class SilkLpc
{
    /// <summary>The largest LPC order (wideband's), the synthesis history's length.</summary>
    public const int SilkMaxOrder = 16;

    /// <summary>The second stage's largest index without its extension.</summary>
    public const int NlsfQuantMaxAmplitude = 4;

    private const int NlsfQuantLevelAdjQ10 = 102; // 0.1
    private const int MaxLpcStabilizeIterations = 16;
    private const int MinInvPredGainQ30 = 107374; // 1 / 1e4: the most prediction gain allowed
    private const int ALimitQ24 = 16773022; // 0.99975

    private static ReadOnlySpan<byte> Ordering16 => [0, 15, 8, 7, 4, 11, 12, 3, 2, 13, 10, 5, 6, 9, 14, 1];

    private static ReadOnlySpan<byte> Ordering10 => [0, 9, 6, 3, 4, 5, 8, 1, 2, 7];

    /// <summary>silk_NLSF_decode: the NLSFs (Q15) of a codebook path (the first index, then one per coefficient).</summary>
    public static void NlsfDecode(Span<short> nlsfQ15, ReadOnlySpan<sbyte> indices, SilkNlsfCodebook codebook)
    {
        int order = codebook.Order;
        var cb = codebook.Cb1Q8.Slice(indices[0] * order, order);
        for (int i = 0; i < order; i++)
        {
            nlsfQ15[i] = (short)(cb[i] << 7);
        }

        Span<short> ecIx = stackalloc short[16];
        Span<byte> predQ8 = stackalloc byte[16];
        codebook.Unpack(ecIx, predQ8, indices[0]);

        // The residual, predicted backwards from the last coefficient.
        Span<short> resQ10 = stackalloc short[16];
        int outQ10 = 0;
        for (int i = order - 1; i >= 0; i--)
        {
            int predQ10 = Smulbb(outQ10, predQ8[i]) >> 8;
            outQ10 = indices[i + 1] << 10;
            if (outQ10 > 0)
            {
                outQ10 = (short)(outQ10 - NlsfQuantLevelAdjQ10);
            }
            else if (outQ10 < 0)
            {
                outQ10 = (short)(outQ10 + NlsfQuantLevelAdjQ10);
            }

            outQ10 = Smlawb(predQ10, outQ10, codebook.QuantStepSizeQ16);
            resQ10[i] = (short)outQ10;
        }

        // Laroia's weights scale the residual.
        Span<short> weights = stackalloc short[16];
        LaroiaWeights(weights, nlsfQ15, order);
        for (int i = 0; i < order; i++)
        {
            int wQ9 = SqrtApprox(weights[i] << 16);
            int nlsf = nlsfQ15[i] + ((resQ10[i] << 14) / wQ9);
            nlsfQ15[i] = (short)Limit(nlsf, 0, 32767);
        }

        Stabilize(nlsfQ15, codebook.DeltaMinQ15, order);
    }

    /// <summary>silk_NLSF_VQ_weights_laroia, Q2.</summary>
    private static void LaroiaWeights(Span<short> weights, ReadOnlySpan<short> nlsfQ15, int d)
    {
        const int One = 1 << 17; // 1 << (15 + NLSF_W_Q)
        int tmp1 = One / Math.Max((int)nlsfQ15[0], 1);
        int tmp2 = One / Math.Max(nlsfQ15[1] - nlsfQ15[0], 1);
        weights[0] = (short)Math.Min(tmp1 + tmp2, short.MaxValue);
        for (int k = 1; k < d - 1; k += 2)
        {
            tmp1 = One / Math.Max(nlsfQ15[k + 1] - nlsfQ15[k], 1);
            weights[k] = (short)Math.Min(tmp1 + tmp2, short.MaxValue);
            tmp2 = One / Math.Max(nlsfQ15[k + 2] - nlsfQ15[k + 1], 1);
            weights[k + 1] = (short)Math.Min(tmp1 + tmp2, short.MaxValue);
        }

        tmp1 = One / Math.Max((1 << 15) - nlsfQ15[d - 1], 1);
        weights[d - 1] = (short)Math.Min(tmp1 + tmp2, short.MaxValue);
    }

    /// <summary>silk_NLSF_stabilize: the NLSFs moved apart to at least their minimum spacings, sorted.</summary>
    public static void Stabilize(Span<short> nlsfQ15, ReadOnlySpan<short> deltaMinQ15, int l)
    {
        int loops;
        for (loops = 0; loops < 20; loops++)
        {
            // The smallest spacing, the borders included.
            int minDiff = nlsfQ15[0] - deltaMinQ15[0];
            int index = 0;
            for (int i = 1; i <= l - 1; i++)
            {
                int diff = nlsfQ15[i] - (nlsfQ15[i - 1] + deltaMinQ15[i]);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    index = i;
                }
            }

            int last = (1 << 15) - (nlsfQ15[l - 1] + deltaMinQ15[l]);
            if (last < minDiff)
            {
                minDiff = last;
                index = l;
            }

            if (minDiff >= 0)
            {
                return;
            }

            if (index == 0)
            {
                nlsfQ15[0] = deltaMinQ15[0];
            }
            else if (index == l)
            {
                nlsfQ15[l - 1] = (short)((1 << 15) - deltaMinQ15[l]);
            }
            else
            {
                // The pair moved apart around its center, the center kept where the spacings leave room.
                int minCenter = 0;
                for (int k = 0; k < index; k++)
                {
                    minCenter += deltaMinQ15[k];
                }

                minCenter += deltaMinQ15[index] >> 1;
                int maxCenter = 1 << 15;
                for (int k = l; k > index; k--)
                {
                    maxCenter -= deltaMinQ15[k];
                }

                maxCenter -= deltaMinQ15[index] >> 1;
                short center = (short)Limit(RshiftRound(nlsfQ15[index - 1] + nlsfQ15[index], 1), minCenter, maxCenter);
                nlsfQ15[index - 1] = (short)(center - (deltaMinQ15[index] >> 1));
                nlsfQ15[index] = (short)(nlsfQ15[index - 1] + deltaMinQ15[index]);
            }
        }

        // The fallback: sorted, then pushed apart from each end.
        for (int i = 1; i < l; i++)
        {
            short value = nlsfQ15[i];
            int j = i - 1;
            for (; j >= 0 && value < nlsfQ15[j]; j--)
            {
                nlsfQ15[j + 1] = nlsfQ15[j];
            }

            nlsfQ15[j + 1] = value;
        }

        nlsfQ15[0] = (short)Math.Max(nlsfQ15[0], deltaMinQ15[0]);
        for (int i = 1; i < l; i++)
        {
            // RFC 8251 7: the sum saturated to 16 bits.
            nlsfQ15[i] = (short)Math.Max(nlsfQ15[i], Sat16(nlsfQ15[i - 1] + deltaMinQ15[i]));
        }

        nlsfQ15[l - 1] = (short)Math.Min(nlsfQ15[l - 1], (1 << 15) - deltaMinQ15[l]);
        for (int i = l - 2; i >= 0; i--)
        {
            nlsfQ15[i] = (short)Math.Min(nlsfQ15[i], nlsfQ15[i + 1] - deltaMinQ15[i + 1]);
        }
    }

    /// <summary>silk_NLSF2A: the LPC coefficients (Q12) of NLSFs (Q15), limited to 16 bits and made stable.</summary>
    public static void NlsfToLpc(Span<short> aQ12, ReadOnlySpan<short> nlsf, int d)
    {
        const int Qa = 16;
        var ordering = d == 16 ? Ordering16 : Ordering10;
        var cosTable = SilkTables.LsfCosQ12;
        Span<int> cosLsf = stackalloc int[16];
        for (int k = 0; k < d; k++)
        {
            // 2 cos(LSF), interpolated between the table's 129 points.
            int fInt = nlsf[k] >> 8;
            int fFrac = nlsf[k] - (fInt << 8);
            int cosVal = cosTable[fInt];
            int delta = cosTable[fInt + 1] - cosVal;
            cosLsf[ordering[k]] = RshiftRound((cosVal << 8) + (delta * fFrac), 20 - Qa);
        }

        int dd = d >> 1;
        Span<int> p = stackalloc int[9];
        Span<int> q = stackalloc int[9];
        FindPolynomial(p, cosLsf, 0, dd);
        FindPolynomial(q, cosLsf, 1, dd);

        Span<int> a32 = stackalloc int[16];
        for (int k = 0; k < dd; k++)
        {
            int pTmp = p[k + 1] + p[k];
            int qTmp = q[k + 1] - q[k];
            a32[k] = -qTmp - pTmp;
            a32[d - k - 1] = qTmp - pTmp;
        }

        // The largest coefficient brought within 16 bits, by bandwidth expansion (ten tries, then clipping).
        int i;
        for (i = 0; i < 10; i++)
        {
            int maxAbs = 0;
            int index = 0;
            for (int k = 0; k < d; k++)
            {
                int abs = Math.Abs(a32[k]);
                if (abs > maxAbs)
                {
                    maxAbs = abs;
                    index = k;
                }
            }

            maxAbs = RshiftRound(maxAbs, Qa + 1 - 12);
            if (maxAbs <= short.MaxValue)
            {
                break;
            }

            maxAbs = Math.Min(maxAbs, 163838);
            int scQ16 = 65470 - (((maxAbs - short.MaxValue) << 14) / ((maxAbs * (index + 1)) >> 2)); // 0.999 in Q16
            BandwidthExpand32(a32[..d], scQ16);
        }

        if (i == 10)
        {
            for (int k = 0; k < d; k++)
            {
                aQ12[k] = (short)Sat16(RshiftRound(a32[k], Qa + 1 - 12));
                a32[k] = aQ12[k] << (Qa + 1 - 12);
            }
        }
        else
        {
            for (int k = 0; k < d; k++)
            {
                aQ12[k] = (short)RshiftRound(a32[k], Qa + 1 - 12);
            }
        }

        for (i = 0; i < MaxLpcStabilizeIterations; i++)
        {
            if (InversePredictionGain(aQ12, d) >= MinInvPredGainQ30)
            {
                break;
            }

            // Too close to unstable: bandwidth expansion on the unscaled coefficients, more each time.
            BandwidthExpand32(a32[..d], 65536 - (2 << i));
            for (int k = 0; k < d; k++)
            {
                aQ12[k] = (short)RshiftRound(a32[k], Qa + 1 - 12);
            }
        }
    }

    /// <summary>silk_NLSF2A_find_poly: the polynomial (Q16) whose roots are every second 2 cos(LSF), from <paramref name="start"/>.</summary>
    private static void FindPolynomial(Span<int> output, ReadOnlySpan<int> cosLsf, int start, int dd)
    {
        const int Qa = 16;
        output[0] = 1 << Qa;
        output[1] = -cosLsf[start];
        for (int k = 1; k < dd; k++)
        {
            int f = cosLsf[start + (2 * k)];
            output[k + 1] = (output[k - 1] << 1) - (int)RshiftRound64((long)f * output[k], Qa);
            for (int n = k; n > 1; n--)
            {
                output[n] += output[n - 2] - (int)RshiftRound64((long)f * output[n - 1], Qa);
            }

            output[1] -= f;
        }
    }

    /// <summary>silk_bwexpander: the coefficients (Q12) scaled by chirp, chirp², chirp³...</summary>
    public static void BandwidthExpand(Span<short> ar, int chirpQ16)
    {
        int chirpMinusOne = chirpQ16 - 65536;
        for (int i = 0; i < ar.Length - 1; i++)
        {
            ar[i] = (short)RshiftRound(chirpQ16 * ar[i], 16);
            chirpQ16 += RshiftRound(chirpQ16 * chirpMinusOne, 16);
        }

        ar[^1] = (short)RshiftRound(chirpQ16 * ar[^1], 16);
    }

    /// <summary>silk_bwexpander_32: <see cref="BandwidthExpand"/> on 32-bit coefficients.</summary>
    private static void BandwidthExpand32(Span<int> ar, int chirpQ16)
    {
        int chirpMinusOne = chirpQ16 - 65536;
        for (int i = 0; i < ar.Length - 1; i++)
        {
            ar[i] = Smulww(chirpQ16, ar[i]);
            chirpQ16 += RshiftRound(chirpQ16 * chirpMinusOne, 16);
        }

        ar[^1] = Smulww(chirpQ16, ar[^1]);
    }

    /// <summary>
    /// silk_LPC_inverse_pred_gain: the inverse of the filter's prediction gain (Q30), 0 for an unstable one (a reflection
    /// coefficient at or past ±0.99975, or a step that leaves 32 bits: RFC 8251 6).
    /// </summary>
    public static int InversePredictionGain(ReadOnlySpan<short> aQ12, int order)
    {
        const int Qa = 24;
        Span<int> a = stackalloc int[16];
        Span<int> b = stackalloc int[16];
        int dcResponse = 0;
        for (int k = 0; k < order; k++)
        {
            dcResponse += aQ12[k];
            a[k] = aQ12[k] << (Qa - 12);
        }

        if (dcResponse >= 4096)
        {
            return 0;
        }

        // The step-down recursion: a holds the current coefficients, b receives the next.
        int invGainQ30 = 1 << 30;
        for (int k = order - 1; k > 0; k--)
        {
            if (a[k] > ALimitQ24 || a[k] < -ALimitQ24)
            {
                return 0;
            }

            int rcQ31 = -(a[k] << (31 - Qa));
            int rcMult1Q30 = (1 << 30) - Smmul(rcQ31, rcQ31);
            int mult2Q = 32 - Clz32(Math.Abs(rcMult1Q30));
            int rcMult2 = Inverse32VarQ(rcMult1Q30, mult2Q + 30);
            invGainQ30 = Smmul(invGainQ30, rcMult1Q30) << 2;
            for (int n = 0; n < k; n++)
            {
                int tmp = SubSat32(a[n], (int)RshiftRound64((long)a[k - n - 1] * rcQ31, 31));
                long tmp64 = RshiftRound64((long)tmp * rcMult2, mult2Q);
                if (tmp64 > int.MaxValue || tmp64 < int.MinValue)
                {
                    return 0;
                }

                b[n] = (int)tmp64;
            }

            var swap = a;
            a = b;
            b = swap;
        }

        if (a[0] > ALimitQ24 || a[0] < -ALimitQ24)
        {
            return 0;
        }

        int rc0Q31 = -(a[0] << (31 - Qa));
        int rc0Mult1Q30 = (1 << 30) - Smmul(rc0Q31, rc0Q31);
        return Smmul(invGainQ30, rc0Mult1Q30) << 2;
    }

    /// <summary>
    /// silk_decode_core's short-term synthesis (RFC 6716 4.2.7.9.2) of <paramref name="length"/> samples: each the
    /// <paramref name="residual"/> (Q14) plus the prediction by <paramref name="aQ12"/> from the <paramref name="order"/>
    /// before it, into <paramref name="sLpc"/> after its <see cref="SilkMaxOrder"/> of history, and scaled by
    /// <paramref name="gainQ10"/> into <paramref name="xq"/>. SMULWB(a, b) is floor(a (short)b / 2^16), so here one 64-bit
    /// product and a shift, and the taps' sum wraps, so it is exact in any order: the same bits as
    /// <see cref="SynthesisReference"/>, the macros as the RFC's code writes them, which the tests compare it with.
    /// </summary>
    public static void Synthesis(Span<int> sLpc, ReadOnlySpan<short> aQ12, int order, ReadOnlySpan<int> residual, Span<short> xq, int gainQ10, int length)
    {
        if ((order != 16 && order != 10) || sLpc.Length < SilkMaxOrder + length || residual.Length < length || xq.Length < length)
        {
            SynthesisReference(sLpc, aQ12, order, residual, xq, gainQ10, length);
            return;
        }

        // Tap j reads history h[order - 1 - j] (h the order samples before this one): a ref to the first, offsets up.
        long a0 = aQ12[0];
        long a1 = aQ12[1];
        long a2 = aQ12[2];
        long a3 = aQ12[3];
        long a4 = aQ12[4];
        long a5 = aQ12[5];
        long a6 = aQ12[6];
        long a7 = aQ12[7];
        long a8 = aQ12[8];
        long a9 = aQ12[9];
        ref int s = ref MemoryMarshal.GetReference(sLpc);
        if (order == 16)
        {
            long a10 = aQ12[10];
            long a11 = aQ12[11];
            long a12 = aQ12[12];
            long a13 = aQ12[13];
            long a14 = aQ12[14];
            long a15 = aQ12[15];
            for (int i = 0; i < length; i++)
            {
                ref int h = ref Unsafe.Add(ref s, i);
                int pred = 8
                    + (int)((Unsafe.Add(ref h, 15) * a0) >> 16) + (int)((Unsafe.Add(ref h, 14) * a1) >> 16)
                    + (int)((Unsafe.Add(ref h, 13) * a2) >> 16) + (int)((Unsafe.Add(ref h, 12) * a3) >> 16)
                    + (int)((Unsafe.Add(ref h, 11) * a4) >> 16) + (int)((Unsafe.Add(ref h, 10) * a5) >> 16)
                    + (int)((Unsafe.Add(ref h, 9) * a6) >> 16) + (int)((Unsafe.Add(ref h, 8) * a7) >> 16)
                    + (int)((Unsafe.Add(ref h, 7) * a8) >> 16) + (int)((Unsafe.Add(ref h, 6) * a9) >> 16)
                    + (int)((Unsafe.Add(ref h, 5) * a10) >> 16) + (int)((Unsafe.Add(ref h, 4) * a11) >> 16)
                    + (int)((Unsafe.Add(ref h, 3) * a12) >> 16) + (int)((Unsafe.Add(ref h, 2) * a13) >> 16)
                    + (int)((Unsafe.Add(ref h, 1) * a14) >> 16) + (int)((h * a15) >> 16);
                int y = residual[i] + (pred << 4);
                Unsafe.Add(ref h, 16) = y;
                xq[i] = (short)Sat16(RshiftRound(Smulww(y, gainQ10), 8));
            }
        }
        else
        {
            for (int i = 0; i < length; i++)
            {
                // The order-10 history starts 6 into the 16.
                ref int h = ref Unsafe.Add(ref s, i + 6);
                int pred = 5
                    + (int)((Unsafe.Add(ref h, 9) * a0) >> 16) + (int)((Unsafe.Add(ref h, 8) * a1) >> 16)
                    + (int)((Unsafe.Add(ref h, 7) * a2) >> 16) + (int)((Unsafe.Add(ref h, 6) * a3) >> 16)
                    + (int)((Unsafe.Add(ref h, 5) * a4) >> 16) + (int)((Unsafe.Add(ref h, 4) * a5) >> 16)
                    + (int)((Unsafe.Add(ref h, 3) * a6) >> 16) + (int)((Unsafe.Add(ref h, 2) * a7) >> 16)
                    + (int)((Unsafe.Add(ref h, 1) * a8) >> 16) + (int)((h * a9) >> 16);
                int y = residual[i] + (pred << 4);
                Unsafe.Add(ref h, 10) = y;
                xq[i] = (short)Sat16(RshiftRound(Smulww(y, gainQ10), 8));
            }
        }
    }

    /// <summary><see cref="Synthesis"/> as the RFC's code writes it: SMLAWB tap by tap, from the newest sample back.</summary>
    public static void SynthesisReference(Span<int> sLpc, ReadOnlySpan<short> aQ12, int order, ReadOnlySpan<int> residual, Span<short> xq, int gainQ10, int length)
    {
        for (int i = 0; i < length; i++)
        {
            int lpcPredQ10 = order >> 1;
            for (int j = 0; j < order; j++)
            {
                lpcPredQ10 = Smlawb(lpcPredQ10, sLpc[SilkMaxOrder + i - j - 1], aQ12[j]);
            }

            sLpc[SilkMaxOrder + i] = residual[i] + (lpcPredQ10 << 4);
            xq[i] = (short)Sat16(RshiftRound(Smulww(sLpc[SilkMaxOrder + i], gainQ10), 8));
        }
    }

    /// <summary>
    /// silk_LPC_analysis_filter: the prediction residual of <paramref name="input"/> (Q0) by <paramref name="b"/> (Q12),
    /// <paramref name="length"/> samples from the start of both; the first <paramref name="order"/> are zero.
    /// </summary>
    public static void AnalysisFilter(Span<short> output, ReadOnlySpan<short> input, ReadOnlySpan<short> b, int length, int order)
    {
        for (int ix = order; ix < length; ix++)
        {
            // Wrapping sums, as the reference allows: two wraps can cancel.
            int sum = 0;
            for (int j = 0; j < order; j++)
            {
                sum += input[ix - 1 - j] * b[j];
            }

            int residual = (input[ix] << 12) - sum;
            output[ix] = (short)Sat16(RshiftRound(residual, 12));
        }

        output[..order].Clear();
    }
}
