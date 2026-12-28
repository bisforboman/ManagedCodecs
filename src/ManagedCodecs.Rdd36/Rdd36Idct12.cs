using System.Runtime.CompilerServices;

namespace ManagedCodecs.Rdd36;

/// <summary>
/// The 8x8 inverse DCT and the conversion to 12-bit samples (RDD 36, 7.4 and 7.5.1) in integers, with the arithmetic of
/// FFmpeg's decoder, so that decoded 4:4:4 frames are bit-exact with it. <see cref="Rdd36Idct"/> is the 10-bit one.
/// </summary>
/// <remarks>
/// Found as the 10-bit one was, by measuring FFmpeg's output on crafted streams, not from its source
/// (docs/decisions/2026-11-15-rdd36-decoder.md), and it meets the document's accuracy qualification (Annex A) too.
/// <para>
/// The input is a block of coefficients times 8, as the 10-bit transform's. The constants are
/// cos(k * pi / 16) * sqrt(2) * 2^15 rounded, but for W4, which is 2^15 - 1. Rows keep (W4 * x0 + 2^15 + ...) >> 16, and a
/// row with only its first coefficient (x0 + 1) >> 1, which is part of the arithmetic here and no shortcut: with that W4
/// the two differ for odd coefficients. Columns give the sample with the mid-range level already in it: 8192 (2048 times
/// 4, a row value's scale) is added to the first value, in 16 bits, then the sum is (W4 * (y0 + 2) + ...) >> 17, clamped to
/// 4..4091.
/// </para>
/// <para>
/// Sums are 32-bit and wrap, as the 16-bit addition does. Unlike the 10-bit transforms, FFmpeg's C and x64 SIMD output
/// agree for every 16-bit input measured, and this arithmetic with them.
/// </para>
/// </remarks>
internal static class Rdd36Idct12
{
    private const int W1 = 45451;
    private const int W2 = 42813;
    private const int W3 = 38531;
    private const int W4 = 32767;
    private const int W5 = 25746;
    private const int W6 = 17734;
    private const int W7 = 9041;

    private const int RowShift = 16;
    private const int ColumnShift = 17;

    /// <summary>The mid-range level of 7.5.1 for 12-bit samples (2^12 * 256 / 512), at the scale of the rows' values.</summary>
    private const int RowBias = 2048 << 2;

    /// <summary>The columns' rounding, at the scale of the rows' values: 2^16 / W4.</summary>
    private const int RowRounding = 2;

    private const int MinSample = 4;
    private const int MaxSample = 4091;

    /// <summary>
    /// Transforms <paramref name="block"/> (64 coefficients times 8, at 8 * v + u) and writes the 8x8 samples to
    /// <paramref name="dest"/>, a row every <paramref name="stride"/> samples. A block with only its first row takes a
    /// shortcut that gives what <see cref="PutReference"/> gives.
    /// </summary>
    public static void Put(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
    {
#if NET
        if (Rdd36IdctVector.TryPut<Vectors>(block, dest, stride))
        {
            return;
        }
#endif

        PutScalar(block, dest, stride);
    }

    /// <summary><see cref="Put"/> where there are no vectors.</summary>
    // The rows' stack memory is not cleared on entry: every row is written.
    [SkipLocalsInit]
    public static void PutScalar(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
    {
        Rdd36Idct.Check(block, dest, stride);
        Span<int> rows = stackalloc int[64];
        Row(block, 0, rows);
        if (block.Slice(8, 56).IndexOfAnyExcept((short)0) < 0)
        {
            // Only the first row: each column is its first value alone.
            for (int u = 0; u < 8; u++)
            {
                ushort sample = Clamp(unchecked(W4 * First(rows[u])) >> ColumnShift);
                for (int y = 0; y < 8; y++)
                {
                    dest[(y * stride) + u] = sample;
                }
            }

            return;
        }

        for (int v = 1; v < 8; v++)
        {
            Row(block, v * 8, rows);
        }

        PutColumns(rows, dest, stride);
    }

    /// <summary>The same transform with no shortcut: every row, then every column. The reference <see cref="Put"/> is tested against.</summary>
    public static void PutReference(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
    {
        Rdd36Idct.Check(block, dest, stride);
        Span<int> rows = stackalloc int[64];
        for (int v = 0; v < 8; v++)
        {
            Row(block, v * 8, rows);
        }

        PutColumns(rows, dest, stride);
    }

    /// <summary>
    /// The transform's values before the mid-range level and the last rounding, in 2^-20 of the reconstructed values of
    /// 7.4 (which range like 9-bit signed integers): what Annex A's accuracy qualification measures.
    /// </summary>
    public static void Unrounded(ReadOnlySpan<short> block, Span<int> values)
    {
        Span<int> rows = stackalloc int[64];
        for (int v = 0; v < 8; v++)
        {
            Row(block, v * 8, rows);
        }

        Span<int> column = stackalloc int[8];
        for (int u = 0; u < 8; u++)
        {
            ColumnSums(rows, u, rows[u], column);
            for (int y = 0; y < 8; y++)
            {
                values[(y * 8) + u] = column[y];
            }
        }
    }

    /// <summary>One row of <paramref name="block"/> from <paramref name="at"/> into <paramref name="rows"/> at the same place.</summary>
    private static void Row(ReadOnlySpan<short> block, int at, Span<int> rows)
    {
        unchecked
        {
            int x0 = block[at];
            int x1 = block[at + 1];
            int x2 = block[at + 2];
            int x3 = block[at + 3];
            int x4 = block[at + 4];
            int x5 = block[at + 5];
            int x6 = block[at + 6];
            int x7 = block[at + 7];
            if ((x1 | x2 | x3 | x4 | x5 | x6 | x7) == 0)
            {
                // Not what the sums below give: W4 is not 2^15.
                rows.Slice(at, 8).Fill((x0 + 1) >> 1);
                return;
            }

            int a0 = (W4 * x0) + (1 << (RowShift - 1));
            int a1 = a0;
            int a2 = a0;
            int a3 = a0;
            a0 += (W2 * x2) + (W4 * x4) + (W6 * x6);
            a1 += (W6 * x2) - (W4 * x4) - (W2 * x6);
            a2 += -(W6 * x2) - (W4 * x4) + (W2 * x6);
            a3 += -(W2 * x2) + (W4 * x4) - (W6 * x6);

            int b0 = (W1 * x1) + (W3 * x3) + (W5 * x5) + (W7 * x7);
            int b1 = (W3 * x1) - (W7 * x3) - (W1 * x5) - (W5 * x7);
            int b2 = (W5 * x1) - (W1 * x3) + (W7 * x5) + (W3 * x7);
            int b3 = (W7 * x1) - (W5 * x3) + (W3 * x5) - (W1 * x7);

            rows[at] = (a0 + b0) >> RowShift;
            rows[at + 1] = (a1 + b1) >> RowShift;
            rows[at + 2] = (a2 + b2) >> RowShift;
            rows[at + 3] = (a3 + b3) >> RowShift;
            rows[at + 4] = (a3 - b3) >> RowShift;
            rows[at + 5] = (a2 - b2) >> RowShift;
            rows[at + 6] = (a1 - b1) >> RowShift;
            rows[at + 7] = (a0 - b0) >> RowShift;
        }
    }

    /// <summary>A column's first value with the mid-range level, added in 16 bits, and the rounding.</summary>
    private static int First(int y0) => unchecked((short)(y0 + RowBias)) + RowRounding;

    /// <summary>The columns of <paramref name="rows"/> as samples into <paramref name="dest"/>.</summary>
    private static void PutColumns(ReadOnlySpan<int> rows, Span<ushort> dest, int stride)
    {
        Span<int> sums = stackalloc int[8];
        for (int u = 0; u < 8; u++)
        {
            ColumnSums(rows, u, First(rows[u]), sums);
            for (int y = 0; y < 8; y++)
            {
                dest[(y * stride) + u] = Clamp(sums[y] >> ColumnShift);
            }
        }
    }

    /// <summary>Column <paramref name="u"/> of <paramref name="rows"/> transformed, with <paramref name="y0"/> as its first value.</summary>
    private static void ColumnSums(ReadOnlySpan<int> rows, int u, int y0, Span<int> sums)
    {
        unchecked
        {
            int y1 = rows[8 + u];
            int y2 = rows[16 + u];
            int y3 = rows[24 + u];
            int y4 = rows[32 + u];
            int y5 = rows[40 + u];
            int y6 = rows[48 + u];
            int y7 = rows[56 + u];

            int a0 = (W4 * y0) + (W2 * y2) + (W4 * y4) + (W6 * y6);
            int a1 = (W4 * y0) + (W6 * y2) - (W4 * y4) - (W2 * y6);
            int a2 = (W4 * y0) - (W6 * y2) - (W4 * y4) + (W2 * y6);
            int a3 = (W4 * y0) - (W2 * y2) + (W4 * y4) - (W6 * y6);

            int b0 = (W1 * y1) + (W3 * y3) + (W5 * y5) + (W7 * y7);
            int b1 = (W3 * y1) - (W7 * y3) - (W1 * y5) - (W5 * y7);
            int b2 = (W5 * y1) - (W1 * y3) + (W7 * y5) + (W3 * y7);
            int b3 = (W7 * y1) - (W5 * y3) + (W3 * y5) - (W1 * y7);

            sums[0] = a0 + b0;
            sums[1] = a1 + b1;
            sums[2] = a2 + b2;
            sums[3] = a3 + b3;
            sums[4] = a3 - b3;
            sums[5] = a2 - b2;
            sums[6] = a1 - b1;
            sums[7] = a0 - b0;
        }
    }

    private static ushort Clamp(int sample) => (ushort)Math.Clamp(sample, MinSample, MaxSample);

#if NET
    /// <summary>This transform for <see cref="Rdd36IdctVector"/>.</summary>
    internal readonly struct Vectors : IRdd36Transform
    {
        /// <inheritdoc/>
        public static int W1 => Rdd36Idct12.W1;

        /// <inheritdoc/>
        public static int W2 => Rdd36Idct12.W2;

        /// <inheritdoc/>
        public static int W3 => Rdd36Idct12.W3;

        /// <inheritdoc/>
        public static int W4 => Rdd36Idct12.W4;

        /// <inheritdoc/>
        public static int W5 => Rdd36Idct12.W5;

        /// <inheritdoc/>
        public static int W6 => Rdd36Idct12.W6;

        /// <inheritdoc/>
        public static int W7 => Rdd36Idct12.W7;

        /// <inheritdoc/>
        public static int RowShift => Rdd36Idct12.RowShift;

        /// <inheritdoc/>
        public static int ColumnShift => Rdd36Idct12.ColumnShift;

        /// <inheritdoc/>
        public static bool HasFlatRows => true;

        /// <inheritdoc/>
        public static int RowBias => Rdd36Idct12.RowBias;

        /// <inheritdoc/>
        public static int RowRounding => Rdd36Idct12.RowRounding;

        /// <inheritdoc/>
        public static int ColumnRounding => 0;

        /// <inheritdoc/>
        public static int Bias => 0;

        /// <inheritdoc/>
        public static int MinSample => Rdd36Idct12.MinSample;

        /// <inheritdoc/>
        public static int MaxSample => Rdd36Idct12.MaxSample;
    }
#endif
}
