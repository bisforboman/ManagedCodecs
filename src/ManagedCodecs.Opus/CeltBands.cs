namespace ManagedCodecs.Opus;

/// <summary>
/// CELT's shape decoding (RFC 6716 4.3.4, bands.c, vq.c, cwrs.c): each band's normalized spectrum, by PVQ codewords,
/// split into halves (and stereo into mid and side) by a coded angle where it has more bits than one codebook takes,
/// folded from lower bands or filled with noise where it has none, with the time-frequency changes and spreading the
/// frame codes. The split angles' cosines and the allocation between halves are integer (bitexact_cos,
/// bitexact_log2tan): they decide which bits are read next. The rest is float, as in the reference's float build.
/// </summary>
internal ref struct CeltBands
{
    private const int BitRes = RangeDecoder.BitRes;
    private const int QthetaOffset = 4;
    private const int QthetaOffsetTwoPhase = 16;

    /// <summary>Spreading values (4.3.4.3).</summary>
    public const int SpreadNone = 0;

    /// <summary>spread_decision's "aggressive".</summary>
    public const int SpreadAggressive = 3;

    // ordery_table: the order of the Hadamard-transformed short blocks.
    private static ReadOnlySpan<byte> OrderY =>
    [
        1, 0,
        3, 0, 2, 1,
        7, 0, 4, 3, 6, 1, 5, 2,
        15, 0, 8, 7, 12, 3, 11, 4, 14, 1, 9, 6, 13, 2, 10, 5,
    ];

    private static ReadOnlySpan<byte> BitInterleave => [0, 1, 1, 1, 2, 3, 3, 3, 2, 3, 3, 3, 2, 3, 3, 3];

    private static ReadOnlySpan<byte> BitDeinterleave =>
        [0x00, 0x03, 0x0C, 0x0F, 0x30, 0x33, 0x3C, 0x3F, 0xC0, 0xC3, 0xCC, 0xCF, 0xF0, 0xF3, 0xFC, 0xFF];

    private static ReadOnlySpan<short> Exp2Table8 => [16384, 17866, 19483, 21247, 23170, 25267, 27554, 30048];

    private readonly int _spread;
    private readonly int _intensity;
    private readonly Span<float> _scratch;
    private RangeDecoder _dec;
    private int _remainingBits;
    private uint _seed;

    private CeltBands(RangeDecoder dec, int spread, int intensity, uint seed, Span<float> scratch)
    {
        _dec = dec;
        _spread = spread;
        _intensity = intensity;
        _seed = seed;
        _scratch = scratch;
        _remainingBits = 0;
    }

    /// <summary>
    /// quant_all_bands (4.3.4): every band of [<paramref name="start"/>, <paramref name="end"/>) into
    /// <paramref name="x"/> (and <paramref name="y"/> for stereo, else empty), each band's collapse masks into
    /// <paramref name="collapseMasks"/>. Returns the noise generator's next seed.
    /// </summary>
    public static uint DecodeAll(
        ref RangeDecoder dec,
        int start,
        int end,
        scoped Span<float> x,
        scoped Span<float> y,
        scoped Span<byte> collapseMasks,
        scoped ReadOnlySpan<int> pulses,
        bool shortBlocks,
        int spread,
        bool dualStereo,
        int intensity,
        scoped ReadOnlySpan<int> tfRes,
        int totalBits,
        int balance,
        int lm,
        int codedBands,
        uint seed,
        Span<float> norm,
        Span<float> scratch)
    {
        var edges = CeltTables.BandEdges;
        int m = 1 << lm;
        int b0 = shortBlocks ? m : 1;
        int channels = y.IsEmpty ? 1 : 2;
        int bins = m * edges[CeltTables.Bands];

        // The bands decoded so far, normalized, for folding (norm), and the right channel's for dual stereo (norm2):
        // the caller's buffers, norm at least channels times the bins, cleared here, scratch at least the last band.
        norm = norm[..(channels * bins)];
        norm.Clear();
        Span<float> norm2 = norm[bins..];
        scratch = scratch[..(m * (edges[CeltTables.Bands] - edges[CeltTables.Bands - 1]))];
        var bands = new CeltBands(dec, spread, intensity, seed, scratch);
        int lowbandOffset = 0;
        bool updateLowband = true;
        for (int i = start; i < end; i++)
        {
            var bx = x[(m * edges[i])..];
            var by = channels == 2 ? y[(m * edges[i])..] : default;
            int n = (m * edges[i + 1]) - (m * edges[i]);
            int tell = bands._dec.TellFrac;

            // This band's bits: its allocation and a share (a third at most) of what earlier bands left or overspent.
            if (i != start)
            {
                balance -= tell;
            }

            bands._remainingBits = totalBits - tell - 1;
            int b = 0;
            if (i <= codedBands - 1)
            {
                int currBalance = balance / Math.Min(3, codedBands - i);
                b = Math.Max(0, Math.Min(16383, Math.Min(bands._remainingBits + 1, pulses[i] + currBalance)));
            }

            // RFC 8251 9 (hybrid folding): the second band folds from the first even when the first is narrower, part
            // of it repeated to fill the width (nothing to copy when the bands are as wide, as at CELT's start).
            if (((m * edges[i]) - n >= m * edges[start] || i == start + 1) && (updateLowband || lowbandOffset == 0))
            {
                lowbandOffset = i;
            }

            if (i == start + 1)
            {
                int n1 = m * (edges[start + 1] - edges[start]);
                int n2 = m * (edges[start + 2] - edges[start + 1]);
                int offset = m * edges[start];
                norm.Slice(offset + (2 * n1) - n2, n2 - n1).CopyTo(norm[(offset + n1)..]);
                if (channels == 2)
                {
                    norm2.Slice(offset + (2 * n1) - n2, n2 - n1).CopyTo(norm2[(offset + n1)..]);
                }
            }

            int tfChange = tfRes[i];

            // Conservative collapse masks of the bands folded from.
            int effectiveLowband = -1;
            uint xcm;
            uint ycm;
            if (lowbandOffset != 0 && (spread != SpreadAggressive || b0 > 1 || tfChange < 0))
            {
                // Never repeat spectral content within one band.
                effectiveLowband = Math.Max(m * edges[start], (m * edges[lowbandOffset]) - n);
                int foldStart = lowbandOffset;
                while (m * edges[--foldStart] > effectiveLowband)
                {
                }

                int foldEnd = lowbandOffset - 1;
                while (++foldEnd < i && m * edges[foldEnd] < effectiveLowband + n)
                {
                }

                xcm = ycm = 0;
                int foldI = foldStart;
                do
                {
                    xcm |= collapseMasks[(foldI * channels) + 0];
                    ycm |= collapseMasks[(foldI * channels) + channels - 1];
                }
                while (++foldI < foldEnd);
            }
            else
            {
                // Folding from the noise generator: every block (almost always) non-zero.
                xcm = ycm = (1u << b0) - 1;
            }

            if (dualStereo && i == intensity)
            {
                // Dual stereo ends where intensity stereo starts: the folding source becomes the channels' mean.
                dualStereo = false;
                for (int j = m * edges[start]; j < m * edges[i]; j++)
                {
                    norm[j] = 0.5f * (norm[j] + norm2[j]);
                }
            }

            if (dualStereo)
            {
                xcm = bands.Band(i, bx[..n], default, n, b / 2, b0, tfChange, effectiveLowband != -1 ? norm[effectiveLowband..] : default, lm, norm[(m * edges[i])..], 0, 1f, xcm);
                ycm = bands.Band(i, by[..n], default, n, b / 2, b0, tfChange, effectiveLowband != -1 ? norm2[effectiveLowband..] : default, lm, norm2[(m * edges[i])..], 0, 1f, ycm);
            }
            else
            {
                xcm = bands.Band(i, bx[..n], channels == 2 ? by[..n] : default, n, b, b0, tfChange, effectiveLowband != -1 ? norm[effectiveLowband..] : default, lm, norm[(m * edges[i])..], 0, 1f, xcm | ycm);
                ycm = xcm;
            }

            collapseMasks[(i * channels) + 0] = (byte)xcm;
            collapseMasks[(i * channels) + channels - 1] = (byte)ycm;
            balance += pulses[i] + tell;

            // The folding position moves on only while the bands have at least a bit a coefficient.
            updateLowband = b > n << BitRes;
        }

        dec = bands._dec;
        return bands._seed;
    }

    /// <summary>celt_lcg_rand: the noise generator (a linear congruential generator).</summary>
    public static uint LcgRand(uint seed) => (1664525 * seed) + 1013904223;

    /// <summary>renormalise_vector: scales <paramref name="x"/> to norm <paramref name="gain"/>.</summary>
    public static void Renormalise(Span<float> x, float gain)
    {
        float e = 1e-15f;
        for (int i = 0; i < x.Length; i++)
        {
            e += x[i] * x[i];
        }

        float g = (1f / MathF.Sqrt(e)) * gain;
        for (int i = 0; i < x.Length; i++)
        {
            x[i] = g * x[i];
        }
    }

    /// <summary>isqrt32: the integer square root, rounded down.</summary>
    public static uint Isqrt32(uint value)
    {
        uint g = 0;
        int bshift = (RangeDecoder.Ilog(value) - 1) >> 1;
        uint b = 1u << bshift;
        do
        {
            uint t = ((g << 1) + b) << bshift;
            if (t <= value)
            {
                g += b;
                value -= t;
            }

            b >>= 1;
            bshift--;
        }
        while (bshift >= 0);
        return g;
    }

    /// <summary>bitexact_cos: cos(pi/2 x/16384) in Q15, by a polynomial the same on every platform (it decides bits).</summary>
    public static int BitexactCos(int x)
    {
        int tmp = (4096 + (x * x)) >> 13;
        short x2 = (short)tmp;
        x2 = (short)((32767 - x2) + FracMul16(x2, -7651 + FracMul16(x2, 8277 + FracMul16(-626, x2))));
        return 1 + x2;
    }

    /// <summary>bitexact_log2tan: log2(sin/cos) in Q11 of two Q15 values.</summary>
    public static int BitexactLog2Tan(int isin, int icos)
    {
        int lc = RangeDecoder.Ilog((uint)icos);
        int ls = RangeDecoder.Ilog((uint)isin);
        icos <<= 15 - lc;
        isin <<= 15 - ls;
        return ((ls - lc) * (1 << 11)) + FracMul16(isin, FracMul16(isin, -2597) + 7932) - FracMul16(icos, FracMul16(icos, -2597) + 7932);
    }

    /// <summary>
    /// V(N,K) (4.3.4.2): the PVQ codebook's size, K pulses in N dimensions, by its recurrence; table[n * (k + 1) + k'] for
    /// n up to <paramref name="n"/> and k' up to <paramref name="k"/>.
    /// </summary>
    public static ulong[] CodebookSizes(int n, int k)
    {
        int w = k + 1;
        var v = new ulong[(n + 1) * w];
        v[0] = 1; // V(0,0); V(0,K) = 0 for K > 0
        for (int i = 1; i <= n; i++)
        {
            v[i * w] = 1; // V(N,0)
            for (int j = 1; j <= k; j++)
            {
                v[(i * w) + j] = v[((i - 1) * w) + j] + v[(i * w) + j - 1] + v[((i - 1) * w) + j - 1];
            }
        }

        return v;
    }

    /// <summary>The most pulses a band gets (bits2pulses' largest pseudo-pulse index, 40: 128) and the widest band (22 bins at LM 3).</summary>
    public const int MaxPulses = 128;

    /// <summary>The widest band's dimensions.</summary>
    public const int MaxDimensions = 176;

    /// <summary>
    /// V(N,K) for N up to <see cref="MaxDimensions"/> and K up to <see cref="MaxPulses"/>, row N holding each K whose V(N,K)
    /// fits 32 bits (the only codebooks a stream may use): the recurrence of <see cref="CodebookSizes"/>, made once rather
    /// than for every band. V grows in both N and K, so every entry a codebook's conversion reads is in its row.
    /// </summary>
    public static readonly uint[][] CodebookRows = MakeCodebookRows();

    /// <summary>decode_pulses (4.3.4.2): a uniform index in [0, V(N,K)) and the vector of K pulses it stands for.</summary>
    public static void DecodePulses(ref RangeDecoder dec, scoped Span<int> y, int n, int k)
    {
        if ((uint)n > MaxDimensions || (uint)k > MaxPulses)
        {
            throw new ArgumentOutOfRangeException(nameof(n), $"CELT has no codebook of {k} pulses in {n} dimensions.");
        }

        var row = CodebookRows[n];
        if (k >= row.Length)
        {
            throw new InvalidDataException($"A CELT codebook of {k} pulses in {n} dimensions doesn't fit 32 bits (RFC 6716 4.3.4.2).");
        }

        ulong i = dec.DecodeUint(row[k]);
        IndexToPulses(i, y, n, k, CodebookRows);
    }

    /// <summary>4.3.4.2's conversion of index <paramref name="i"/> to a vector, given the V(N,K) rows.</summary>
    public static void IndexToPulses(ulong i, Span<int> y, int n, int k, uint[][] v)
    {
        for (int j = 0; j < n; j++)
        {
            var rest = v[n - j - 1];
            ulong p = ((ulong)rest[k] + v[n - j][k]) / 2;
            int sign = 1;
            if (i >= p)
            {
                sign = -1;
                i -= p;
            }

            int k0 = k;
            p -= rest[k];
            while (p > i)
            {
                k--;
                p -= rest[k];
            }

            y[j] = sign * (k0 - k);
            i -= p;
        }
    }

    private static uint[][] MakeCodebookRows()
    {
        var rows = new uint[MaxDimensions + 1][];
        rows[0] = new uint[MaxPulses + 1];
        rows[0][0] = 1; // V(0,0); V(0,K) = 0 for K > 0
        for (int n = 1; n <= MaxDimensions; n++)
        {
            var above = rows[n - 1];
            var row = new List<uint> { 1 }; // V(N,0)
            for (int k = 1; k < above.Length; k++)
            {
                ulong value = (ulong)above[k] + row[k - 1] + above[k - 1];
                if (value > uint.MaxValue)
                {
                    break;
                }

                row.Add((uint)value);
            }

            rows[n] = [.. row];
        }

        return rows;
    }

    /// <summary>haar1: a Haar step on pairs of coefficients <paramref name="stride"/> apart.</summary>
    public static void Haar1(Span<float> x, int n0, int stride)
    {
        n0 >>= 1;
        for (int i = 0; i < stride; i++)
        {
            for (int j = 0; j < n0; j++)
            {
                float tmp1 = 0.70710678f * x[(stride * 2 * j) + i];
                float tmp2 = 0.70710678f * x[(stride * ((2 * j) + 1)) + i];
                x[(stride * 2 * j) + i] = tmp1 + tmp2;
                x[(stride * ((2 * j) + 1)) + i] = tmp1 - tmp2;
            }
        }
    }

    /// <summary>
    /// exp_rotation (4.3.4.3): the spreading rotation of <paramref name="x"/> (<paramref name="stride"/> interleaved
    /// blocks), towards (<paramref name="dir"/> -1, the decoder's) or away from the pulses.
    /// </summary>
    public static void ExpRotation(Span<float> x, int len, int dir, int stride, int k, int spread)
    {
        if (2 * k >= len || spread == SpreadNone)
        {
            return;
        }

        int factor = spread switch { 1 => 15, 2 => 10, _ => 5 };
        float gain = 1f * len / (len + (factor * k));
        float theta = 0.5f * (gain * gain);
        float c = MathF.Cos(0.5f * 3.141592653f * theta);
        float s = MathF.Cos(0.5f * 3.141592653f * (1f - theta)); // sin(theta)
        int stride2 = 0;
        if (len >= 8 * stride)
        {
            // sqrt(len/stride), rounded.
            stride2 = 1;
            while ((((stride2 * stride2) + stride2) * stride) + (stride >> 2) < len)
            {
                stride2++;
            }
        }

        len /= stride;
        for (int i = 0; i < stride; i++)
        {
            var block = x.Slice(i * len, len);
            if (dir < 0)
            {
                if (stride2 != 0)
                {
                    ExpRotation1(block, len, stride2, s, c);
                }

                ExpRotation1(block, len, 1, c, s);
            }
            else
            {
                ExpRotation1(block, len, 1, c, -s);
                if (stride2 != 0)
                {
                    ExpRotation1(block, len, stride2, s, -c);
                }
            }
        }
    }

    /// <summary>FRAC_MUL16: a Q15 product of two 16-bit values, rounded.</summary>
    private static int FracMul16(int a, int b) => (16384 + ((short)a * (short)b)) >> 15;

    /// <summary>exp_rotation1: one pass of Givens rotations, forwards then backwards.</summary>
    private static void ExpRotation1(Span<float> x, int len, int stride, float c, float s)
    {
        for (int i = 0; i < len - stride; i++)
        {
            float x1 = x[i];
            float x2 = x[i + stride];
            x[i + stride] = (c * x2) + (s * x1);
            x[i] = (c * x1) - (s * x2);
        }

        for (int i = len - (2 * stride) - 1; i >= 0; i--)
        {
            float x1 = x[i];
            float x2 = x[i + stride];
            x[i + stride] = (c * x2) + (s * x1);
            x[i] = (c * x1) - (s * x2);
        }
    }

    /// <summary>compute_qn: the resolution of a split's angle, from the band's bits.</summary>
    private static int ComputeQn(int n, int b, int offset, int pulseCap, bool stereo)
    {
        int n2 = (2 * n) - 1;
        if (stereo && n == 2)
        {
            n2--;
        }

        // Enough left after a stereo split at itheta 16384 to code at least one pulse in the side (it isn't folded).
        int qb = Math.Min(b - pulseCap - (4 << BitRes), (b + (n2 * offset)) / n2);
        qb = Math.Min(8 << BitRes, qb);
        if (qb < (1 << BitRes >> 1))
        {
            return 1;
        }

        int qn = Exp2Table8[qb & 7] >> (14 - (qb >> BitRes));
        return (qn + 1) >> 1 << 1;
    }

    private static void DeinterleaveHadamard(Span<float> x, int n0, int stride, bool hadamard)
    {
        int n = n0 * stride;
        Span<float> tmp = stackalloc float[n];
        if (hadamard)
        {
            var ordery = OrderY[(stride - 2)..];
            for (int i = 0; i < stride; i++)
            {
                for (int j = 0; j < n0; j++)
                {
                    tmp[(ordery[i] * n0) + j] = x[(j * stride) + i];
                }
            }
        }
        else
        {
            for (int i = 0; i < stride; i++)
            {
                for (int j = 0; j < n0; j++)
                {
                    tmp[(i * n0) + j] = x[(j * stride) + i];
                }
            }
        }

        tmp.CopyTo(x);
    }

    private static void InterleaveHadamard(Span<float> x, int n0, int stride, bool hadamard)
    {
        int n = n0 * stride;
        Span<float> tmp = stackalloc float[n];
        if (hadamard)
        {
            var ordery = OrderY[(stride - 2)..];
            for (int i = 0; i < stride; i++)
            {
                for (int j = 0; j < n0; j++)
                {
                    tmp[(j * stride) + i] = x[(ordery[i] * n0) + j];
                }
            }
        }
        else
        {
            for (int i = 0; i < stride; i++)
            {
                for (int j = 0; j < n0; j++)
                {
                    tmp[(j * stride) + i] = x[(i * n0) + j];
                }
            }
        }

        tmp[..n].CopyTo(x);
    }

    /// <summary>stereo_merge: mid and side back to left and right, each renormalized.</summary>
    private static void StereoMerge(Span<float> x, Span<float> y, float mid, int n)
    {
        float xp = 0;
        float side = 0;
        for (int j = 0; j < n; j++)
        {
            xp += x[j] * y[j];
            side += y[j] * y[j];
        }

        // The mid's normalization made up for.
        xp = mid * xp;
        float mid2 = mid;
        float el = (mid2 * mid2) + side - (2 * xp);
        float er = (mid2 * mid2) + side + (2 * xp);
        if (er < 6e-4f || el < 6e-4f)
        {
            x[..n].CopyTo(y);
            return;
        }

        float lgain = 1f / MathF.Sqrt(el);
        float rgain = 1f / MathF.Sqrt(er);
        for (int j = 0; j < n; j++)
        {
            float l = mid * x[j];
            float r = y[j];
            x[j] = lgain * (l - r);
            y[j] = rgain * (l + r);
        }
    }

    /// <summary>alg_unquant (4.3.4.2, 4.3.4.3): K pulses decoded, normalized to <paramref name="gain"/> and spread.</summary>
    private uint Unquant(scoped Span<float> x, int n, int k, int b, float gain)
    {
        Span<int> iy = stackalloc int[n];
        DecodePulses(ref _dec, iy, n, k);
        float ryy = 0;
        for (int i = 0; i < n; i++)
        {
            ryy += iy[i] * (float)iy[i];
        }

        float g = (1f / MathF.Sqrt(ryy)) * gain;
        for (int i = 0; i < n; i++)
        {
            x[i] = g * iy[i];
        }

        ExpRotation(x, n, -1, b, k, _spread);

        // extract_collapse_mask: which of the B blocks got a pulse.
        if (b <= 1)
        {
            return 1;
        }

        int n0 = n / b;
        uint mask = 0;
        for (int i = 0; i < b; i++)
        {
            for (int j = 0; j < n0; j++)
            {
                if (iy[(i * n0) + j] != 0)
                {
                    mask |= 1u << i;
                }
            }
        }

        return mask;
    }

    /// <summary>
    /// quant_band (4.3.4): one band (mono, or stereo where <paramref name="y"/> isn't empty), split recursively where it
    /// has more bits than a codebook takes. <paramref name="lowband"/> (empty: none) is what it folds from;
    /// <paramref name="lowbandOut"/> (empty: none) receives the band for later folding. Returns its collapse mask.
    /// </summary>
    private uint Band(int i, scoped Span<float> x, scoped Span<float> y, int n, int b, int blocks, int tfChange, scoped Span<float> lowband, int lm, scoped Span<float> lowbandOut, int level, float gain, uint fill)
    {
        int n0 = n;
        var whole = x; // a split narrows x to its first half; the epilogue works on the whole band
        int nb = n;
        int b0 = blocks;
        int timeDivide = 0;
        int recombine = 0;
        bool inv = false;
        float mid = 0;
        float side = 0;
        bool longBlocks = b0 == 1;
        uint cm = 0;
        nb /= blocks;
        bool stereo = !y.IsEmpty;
        bool split = stereo;

        // One coefficient: its sign alone.
        if (n == 1)
        {
            var c = x;
            for (int ch = 0; ch < (stereo ? 2 : 1); ch++)
            {
                bool sign = false;
                if (_remainingBits >= 1 << BitRes)
                {
                    sign = _dec.Bits(1) != 0;
                    _remainingBits -= 1 << BitRes;
                    b -= 1 << BitRes;
                }

                c[0] = sign ? -1f : 1f;
                c = y;
            }

            if (!lowbandOut.IsEmpty)
            {
                lowbandOut[0] = x[0];
            }

            return 1;
        }

        if (!stereo && level == 0)
        {
            if (tfChange > 0)
            {
                recombine = tfChange;
            }

            // Recombining short blocks into longer ones changes the folding source too: a copy of it.
            if (!lowband.IsEmpty && (recombine != 0 || ((nb & 1) == 0 && tfChange < 0) || b0 > 1))
            {
                lowband[..n].CopyTo(_scratch);
                lowband = _scratch[..n];
            }

            for (int k = 0; k < recombine; k++)
            {
                if (!lowband.IsEmpty)
                {
                    Haar1(lowband, n >> k, 1 << k);
                }

                fill = BitInterleave[(int)(fill & 0xF)] | ((uint)BitInterleave[(int)(fill >> 4)] << 2);
            }

            blocks >>= recombine;
            nb <<= recombine;

            // Increasing the time resolution.
            while ((nb & 1) == 0 && tfChange < 0)
            {
                if (!lowband.IsEmpty)
                {
                    Haar1(lowband, nb, blocks);
                }

                fill |= fill << blocks;
                blocks <<= 1;
                nb >>= 1;
                timeDivide++;
                tfChange++;
            }

            b0 = blocks;
            int nb0 = nb;

            // Samples in time order rather than frequency order.
            if (b0 > 1 && !lowband.IsEmpty)
            {
                DeinterleaveHadamard(lowband, nb >> recombine, b0 << recombine, longBlocks);
            }

            nb = nb0;
        }

        int nB0 = nb;

        // A split where the band needs 1.5 bits more than the largest codebook gives.
        var cache = CeltTables.CacheBits[CeltTables.CacheIndex[((lm + 1) * CeltTables.Bands) + i]..];
        if (!stereo && lm != -1 && b > cache[cache[0]] + 12 && n > 2)
        {
            n >>= 1;
            y = x.Slice(n, n);
            x = x[..n];
            split = true;
            lm -= 1;
            if (blocks == 1)
            {
                fill = (fill & 1) | (fill << 1);
            }

            blocks = (blocks + 1) >> 1;
        }

        if (split)
        {
            int itheta = 0;
            int pulseCap = CeltTables.LogN[i] + (lm * (1 << BitRes));
            int offset = (pulseCap >> 1) - (stereo && n == 2 ? QthetaOffsetTwoPhase : QthetaOffset);
            int qn = ComputeQn(n, b, offset, pulseCap, stereo);
            if (stereo && i >= _intensity)
            {
                qn = 1;
            }

            int tell = _dec.TellFrac;
            if (qn != 1)
            {
                // The angle: a step distribution for stereo, uniform for a time split, triangular for the rest.
                if (stereo && n > 2)
                {
                    int p0 = 3;
                    int x0 = qn / 2;
                    int ft = (p0 * (x0 + 1)) + x0;
                    int fs = (int)_dec.Decode((uint)ft);
                    int xv = fs < (x0 + 1) * p0 ? fs / p0 : x0 + 1 + (fs - ((x0 + 1) * p0));
                    _dec.Update(
                        (uint)(xv <= x0 ? p0 * xv : xv - 1 - x0 + ((x0 + 1) * p0)),
                        (uint)(xv <= x0 ? p0 * (xv + 1) : xv - x0 + ((x0 + 1) * p0)),
                        (uint)ft);
                    itheta = xv;
                }
                else if (b0 > 1 || stereo)
                {
                    itheta = (int)_dec.DecodeUint((uint)(qn + 1));
                }
                else
                {
                    int ft = ((qn >> 1) + 1) * ((qn >> 1) + 1);
                    int fm = (int)_dec.Decode((uint)ft);
                    int fs;
                    int fl;
                    if (fm < (((qn >> 1) * ((qn >> 1) + 1)) >> 1))
                    {
                        itheta = (int)((Isqrt32((8 * (uint)fm) + 1) - 1) >> 1);
                        fs = itheta + 1;
                        fl = (itheta * (itheta + 1)) >> 1;
                    }
                    else
                    {
                        itheta = (int)(((2 * (uint)(qn + 1)) - Isqrt32((8 * (uint)(ft - fm - 1)) + 1)) >> 1);
                        fs = qn + 1 - itheta;
                        fl = ft - (((qn + 1 - itheta) * (qn + 2 - itheta)) >> 1);
                    }

                    _dec.Update((uint)fl, (uint)(fl + fs), (uint)ft);
                }

                itheta = itheta * 16384 / qn;
            }
            else if (stereo)
            {
                // Intensity stereo: a bit for the side's phase, where the band can afford it.
                inv = b > 2 << BitRes && _remainingBits > 2 << BitRes && _dec.BitLogp(2);
                itheta = 0;
            }

            int qalloc = _dec.TellFrac - tell;
            b -= qalloc;
            uint origFill = fill;
            int imid;
            int iside;
            int delta;
            if (itheta == 0)
            {
                imid = 32767;
                iside = 0;
                fill &= (1u << blocks) - 1;
                delta = -16384;
            }
            else if (itheta == 16384)
            {
                imid = 0;
                iside = 32767;
                fill &= ((1u << blocks) - 1) << blocks;
                delta = 16384;
            }
            else
            {
                imid = BitexactCos(itheta);
                iside = BitexactCos(16384 - itheta);

                // The mid and side allocation that minimizes the band's squared error.
                delta = FracMul16((n - 1) << 7, BitexactLog2Tan(iside, imid));
            }

            mid = (1f / 32768) * imid;
            side = (1f / 32768) * iside;

            if (n == 2 && stereo)
            {
                // N=2 stereo: mid and side are orthogonal, so the side takes one bit, its sign.
                int sbits = itheta != 0 && itheta != 16384 ? 1 << BitRes : 0;
                int mbits = b - sbits;
                bool c = itheta > 8192;
                _remainingBits -= qalloc + sbits;
                var x2 = c ? y : x;
                var y2 = c ? x : y;
                int sign = 0;
                if (sbits != 0)
                {
                    sign = (int)_dec.Bits(1);
                }

                sign = 1 - (2 * sign);

                // origFill: the side is folded, though itheta 16384 cleared fill's low bits.
                cm = Band(i, x2, default, n, mbits, blocks, tfChange, lowband, lm, lowbandOut, level, gain, origFill);

                // N=2 bands aren't split, so cm is 1 or 0 and the other channel needn't be mixed in.
                y2[0] = -sign * x2[1];
                y2[1] = sign * x2[0];
                x[0] = mid * x[0];
                x[1] = mid * x[1];
                y[0] = side * y[0];
                y[1] = side * y[1];
                float tmp = x[0];
                x[0] = tmp - y[0];
                y[0] = tmp + y[0];
                tmp = x[1];
                x[1] = tmp - y[1];
                y[1] = tmp + y[1];
            }
            else
            {
                // The usual split: the halves' bits by delta, the leftovers of the first passed to the second.
                if (b0 > 1 && !stereo && (itheta & 0x3fff) != 0)
                {
                    if (itheta > 8192)
                    {
                        // Pre-echo masking, roughly.
                        delta -= delta >> (4 - lm);
                    }
                    else
                    {
                        // A forward-masking slope of 1.5 dB per 10 ms.
                        delta = Math.Min(0, delta + (n << BitRes >> (5 - lm)));
                    }
                }

                int mbits = Math.Max(0, Math.Min(b, (b - delta) / 2));
                int sbits = b - mbits;
                _remainingBits -= qalloc;
                var nextLowband2 = !lowband.IsEmpty && !stereo ? lowband[n..] : default;

                // Only stereo passes lowband_out on; mono's is written at the end.
                var nextLowbandOut1 = stereo ? lowbandOut : default;
                int nextLevel = stereo ? 0 : level + 1;
                int rebalance = _remainingBits;
                int shift = (b0 >> 1) & (stereo ? 0 : -1);
                if (mbits >= sbits)
                {
                    // Stereo's mid is left unscaled: folding needs it normalized.
                    cm = Band(i, x, default, n, mbits, blocks, tfChange, lowband, lm, nextLowbandOut1, nextLevel, stereo ? 1f : gain * mid, fill);
                    rebalance = mbits - (rebalance - _remainingBits);
                    if (rebalance > 3 << BitRes && itheta != 0)
                    {
                        sbits += rebalance - (3 << BitRes);
                    }

                    // A stereo split's high fill bits are zero: nothing folds into the side.
                    cm |= Band(i, y, default, n, sbits, blocks, tfChange, nextLowband2, lm, default, nextLevel, gain * side, fill >> blocks) << shift;
                }
                else
                {
                    cm = Band(i, y, default, n, sbits, blocks, tfChange, nextLowband2, lm, default, nextLevel, gain * side, fill >> blocks) << shift;
                    rebalance = sbits - (rebalance - _remainingBits);
                    if (rebalance > 3 << BitRes && itheta != 16384)
                    {
                        mbits += rebalance - (3 << BitRes);
                    }

                    cm |= Band(i, x, default, n, mbits, blocks, tfChange, lowband, lm, nextLowbandOut1, nextLevel, stereo ? 1f : gain * mid, fill);
                }
            }
        }
        else
        {
            // No split: the pulses the bits buy, fewer where they would overrun the frame.
            int q = CeltAllocation.BitsToPulses(i, lm, b);
            int currBits = CeltAllocation.PulsesToBits(i, lm, q);
            _remainingBits -= currBits;
            while (_remainingBits < 0 && q > 0)
            {
                _remainingBits += currBits;
                q--;
                currBits = CeltAllocation.PulsesToBits(i, lm, q);
                _remainingBits -= currBits;
            }

            if (q != 0)
            {
                cm = Unquant(x, n, CeltAllocation.GetPulses(q), blocks, gain);
            }
            else
            {
                // No pulse: zeros, noise, or the folded lower band with a little noise (48 dB down), renormalized.
                uint cmMask = (uint)((1UL << blocks) - 1);
                fill &= cmMask;
                if (fill == 0)
                {
                    x[..n].Clear();
                }
                else
                {
                    if (lowband.IsEmpty)
                    {
                        for (int j = 0; j < n; j++)
                        {
                            _seed = LcgRand(_seed);
                            x[j] = (int)_seed >> 20;
                        }

                        cm = cmMask;
                    }
                    else
                    {
                        for (int j = 0; j < n; j++)
                        {
                            _seed = LcgRand(_seed);
                            float tmp = (_seed & 0x8000) != 0 ? 1f / 256 : -1f / 256;
                            x[j] = lowband[j] + tmp;
                        }

                        cm = fill;
                    }

                    Renormalise(x[..n], gain);
                }
            }
        }

        if (stereo)
        {
            if (n != 2)
            {
                StereoMerge(x, y, mid, n);
            }

            if (inv)
            {
                // The 180-degree phase shift of intensity stereo (RFC 8251 10 lets it be left out; libopus applies it).
                for (int j = 0; j < n; j++)
                {
                    y[j] = -y[j];
                }
            }
        }
        else if (level == 0)
        {
            // Back from time order to frequency order, and the time-frequency changes undone.
            if (b0 > 1)
            {
                InterleaveHadamard(whole, nB0 >> recombine, b0 << recombine, longBlocks);
            }

            nb = nB0;
            blocks = b0;
            for (int k = 0; k < timeDivide; k++)
            {
                blocks >>= 1;
                nb <<= 1;
                cm |= cm >> blocks;
                Haar1(whole, nb, blocks);
            }

            for (int k = 0; k < recombine; k++)
            {
                cm = BitDeinterleave[(int)cm];
                Haar1(whole, n0 >> k, 1 << k);
            }

            blocks <<= recombine;

            // Scaled for later folding.
            if (!lowbandOut.IsEmpty)
            {
                float scale = MathF.Sqrt(n0);
                for (int j = 0; j < n0; j++)
                {
                    lowbandOut[j] = scale * whole[j];
                }
            }

            cm &= (1u << blocks) - 1;
        }

        return cm;
    }
}
