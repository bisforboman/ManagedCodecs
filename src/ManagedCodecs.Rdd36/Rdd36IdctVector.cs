// Vector code: the net10.0 build only (the Unity build, netstandard2.1, has no System.Runtime.Intrinsics;
// docs/decisions/2026-10-31-unity-netstandard.md).
#if NET
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ManagedCodecs.Rdd36;

/// <summary>What <see cref="Rdd36IdctVector"/> needs to know of a transform: its constants, and where it isn't sums alone.</summary>
internal interface IRdd36Transform
{
    static abstract int W1 { get; }

    static abstract int W2 { get; }

    static abstract int W3 { get; }

    static abstract int W4 { get; }

    static abstract int W5 { get; }

    static abstract int W6 { get; }

    static abstract int W7 { get; }

    static abstract int RowShift { get; }

    static abstract int ColumnShift { get; }

    /// <summary>Whether a row with only its first coefficient x0 gives (x0 + 1) >> 1, not what the sums give (12 bits).</summary>
    static abstract bool HasFlatRows { get; }

    /// <summary>Added to a column's first value in 16 bits, the rounding below after it; 0 for no 16-bit addition.</summary>
    static abstract int RowBias { get; }

    /// <summary>Added to a column's first value.</summary>
    static abstract int RowRounding { get; }

    /// <summary>Added to a column's sums before the shift.</summary>
    static abstract int ColumnRounding { get; }

    /// <summary>Added to a column's sums after the shift.</summary>
    static abstract int Bias { get; }

    static abstract int MinSample { get; }

    static abstract int MaxSample { get; }
}

/// <summary>
/// The inverse transforms of <see cref="Rdd36Idct"/> and <see cref="Rdd36Idct12"/> in vectors: all rows at once (a row a
/// 32-bit lane), transposed, then all columns at once.
/// </summary>
/// <remarks>
/// The lanes are 32 bits as the scalar sums are and wrap where those do, so the samples are the same for any block, not
/// just for a picture's; <c>PutReference</c> of either is the reference. <see cref="Put256"/> is AVX2;
/// <see cref="Put128"/> has cross-platform operations alone (and <see cref="VectorZip"/>'s), so what ARM64 and WebAssembly
/// run is tested on x64 too.
/// </remarks>
internal static class Rdd36IdctVector
{
    /// <summary>
    /// Transforms <paramref name="block"/> into <paramref name="dest"/>, as <see cref="Rdd36Idct.Put"/>, and says so; or
    /// leaves it to the scalar code where there are no vectors for it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryPut<T>(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
        where T : struct, IRdd36Transform
    {
        if (Avx2.IsSupported)
        {
            Put256<T>(block, dest, stride);
            return true;
        }

        // On x64 a 32-bit lane's product takes SSE4.1: without it, the scalar code.
        if (Sse41.IsSupported || (Vector128.IsHardwareAccelerated && !Sse2.IsSupported))
        {
            Put128<T>(block, dest, stride);
            return true;
        }

        return false;
    }

    public static void Put256<T>(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
        where T : struct, IRdd36Transform
    {
        Rdd36Idct.Check(block, dest, stride);
        ref short coefficients = ref MemoryMarshal.GetReference(block);
        ref ushort output = ref MemoryMarshal.GetReference(dest);
        if (IsFlat(ref coefficients))
        {
            PutFlat<T>(coefficients, ref output, stride);
            return;
        }

        var x0 = Load256(ref coefficients, 0);
        var x1 = Load256(ref coefficients, 8);
        var x2 = Load256(ref coefficients, 16);
        var x3 = Load256(ref coefficients, 24);
        var x4 = Load256(ref coefficients, 32);
        var x5 = Load256(ref coefficients, 40);
        var x6 = Load256(ref coefficients, 48);
        var x7 = Load256(ref coefficients, 56);

        // Transposed, vector k has coefficient k of every row.
        Transpose256(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        var isFlat = T.HasFlatRows ? Vector256.Equals(x1 | x2 | x3 | x4 | x5 | x6 | x7, Vector256<int>.Zero) : default;
        var flat = T.HasFlatRows ? (x0 + Vector256<int>.One) >> 1 : default;
        x0 = (x0 * T.W4) + Vector256.Create(1 << (T.RowShift - 1));
        Butterfly256<T>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        x0 >>= T.RowShift;
        x1 >>= T.RowShift;
        x2 >>= T.RowShift;
        x3 >>= T.RowShift;
        x4 >>= T.RowShift;
        x5 >>= T.RowShift;
        x6 >>= T.RowShift;
        x7 >>= T.RowShift;
        if (T.HasFlatRows)
        {
            x0 = Vector256.ConditionalSelect(isFlat, flat, x0);
            x1 = Vector256.ConditionalSelect(isFlat, flat, x1);
            x2 = Vector256.ConditionalSelect(isFlat, flat, x2);
            x3 = Vector256.ConditionalSelect(isFlat, flat, x3);
            x4 = Vector256.ConditionalSelect(isFlat, flat, x4);
            x5 = Vector256.ConditionalSelect(isFlat, flat, x5);
            x6 = Vector256.ConditionalSelect(isFlat, flat, x6);
            x7 = Vector256.ConditionalSelect(isFlat, flat, x7);
        }

        // Transposed back, vector k is row k and a lane is a column.
        Transpose256(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        if (T.RowBias != 0)
        {
            x0 = ((x0 + Vector256.Create(T.RowBias)) << 16) >> 16;
        }

        x0 = ((x0 + Vector256.Create(T.RowRounding)) * T.W4) + Vector256.Create(T.ColumnRounding);
        Butterfly256<T>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        Store256<T>(x0, x1, ref output, 0, stride);
        Store256<T>(x2, x3, ref output, 2 * stride, stride);
        Store256<T>(x4, x5, ref output, 4 * stride, stride);
        Store256<T>(x6, x7, ref output, 6 * stride, stride);
    }

    public static void Put128<T>(ReadOnlySpan<short> block, Span<ushort> dest, int stride)
        where T : struct, IRdd36Transform
    {
        Rdd36Idct.Check(block, dest, stride);
        ref short coefficients = ref MemoryMarshal.GetReference(block);
        ref ushort output = ref MemoryMarshal.GetReference(dest);
        if (IsFlat(ref coefficients))
        {
            PutFlat<T>(coefficients, ref output, stride);
            return;
        }

        // Four rows at a time, their eight values in two vectors a row (the columns' halves), then four columns at a time.
        Rows128<T>(ref coefficients, out var l0, out var l1, out var l2, out var l3, out var h0, out var h1, out var h2, out var h3);
        Rows128<T>(ref Unsafe.Add(ref coefficients, 32), out var l4, out var l5, out var l6, out var l7, out var h4, out var h5, out var h6, out var h7);
        Columns128<T>(ref l0, ref l1, ref l2, ref l3, ref l4, ref l5, ref l6, ref l7);
        Columns128<T>(ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
        Store128<T>(l0, h0, ref output);
        Store128<T>(l1, h1, ref Unsafe.Add(ref output, stride));
        Store128<T>(l2, h2, ref Unsafe.Add(ref output, 2 * stride));
        Store128<T>(l3, h3, ref Unsafe.Add(ref output, 3 * stride));
        Store128<T>(l4, h4, ref Unsafe.Add(ref output, 4 * stride));
        Store128<T>(l5, h5, ref Unsafe.Add(ref output, 5 * stride));
        Store128<T>(l6, h6, ref Unsafe.Add(ref output, 6 * stride));
        Store128<T>(l7, h7, ref Unsafe.Add(ref output, 7 * stride));
    }

    /// <summary>Whether the block has no coefficient but its first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFlat(ref short coefficients)
    {
        var any = Vector128.LoadUnsafe(ref coefficients) & Vector128.Create(0, -1, -1, -1, -1, -1, -1, -1);
        for (nuint at = 8; at < 64; at += 8)
        {
            any |= Vector128.LoadUnsafe(ref coefficients, at);
        }

        return any == Vector128<short>.Zero;
    }

    /// <summary>A block with only its first coefficient: one sample everywhere, by the first row's and then the column's first term.</summary>
    private static void PutFlat<T>(int first, ref ushort output, int stride)
        where T : struct, IRdd36Transform
    {
        // The 10-bit transform's (W4 * first + 2^14) >> 15 is this too, W4 being 2^14 there.
        int value = (first + 1) >> 1;
        value = (T.RowBias != 0 ? (short)(value + T.RowBias) : value) + T.RowRounding;
        value = (((value * T.W4) + T.ColumnRounding) >> T.ColumnShift) + T.Bias;
        var samples = Vector128.Create((ushort)Math.Clamp(value, T.MinSample, T.MaxSample));
        for (int y = 0; y < 8; y++)
        {
            samples.StoreUnsafe(ref Unsafe.Add(ref output, y * stride));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load256(ref short coefficients, nuint at) =>
        Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref coefficients, at));

    /// <summary>
    /// The sums of one pass, in place: <paramref name="x0"/> comes with its product by W4 and the rounding in it, and the
    /// results are not yet shifted.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly256<T>(
        ref Vector256<int> x0,
        ref Vector256<int> x1,
        ref Vector256<int> x2,
        ref Vector256<int> x3,
        ref Vector256<int> x4,
        ref Vector256<int> x5,
        ref Vector256<int> x6,
        ref Vector256<int> x7)
        where T : struct, IRdd36Transform
    {
        var x4W4 = x4 * T.W4;
        var even = x0 + x4W4;
        var odd = x0 - x4W4;
        var outer = (x2 * T.W2) + (x6 * T.W6);
        var inner = (x2 * T.W6) - (x6 * T.W2);
        var a0 = even + outer;
        var a1 = odd + inner;
        var a2 = odd - inner;
        var a3 = even - outer;

        var b0 = (x1 * T.W1) + (x3 * T.W3) + (x5 * T.W5) + (x7 * T.W7);
        var b1 = (x1 * T.W3) - (x3 * T.W7) - (x5 * T.W1) - (x7 * T.W5);
        var b2 = (x1 * T.W5) - (x3 * T.W1) + (x5 * T.W7) + (x7 * T.W3);
        var b3 = (x1 * T.W7) - (x3 * T.W5) + (x5 * T.W3) - (x7 * T.W1);

        x0 = a0 + b0;
        x1 = a1 + b1;
        x2 = a2 + b2;
        x3 = a3 + b3;
        x4 = a3 - b3;
        x5 = a2 - b2;
        x6 = a1 - b1;
        x7 = a0 - b0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose256(
        ref Vector256<int> x0,
        ref Vector256<int> x1,
        ref Vector256<int> x2,
        ref Vector256<int> x3,
        ref Vector256<int> x4,
        ref Vector256<int> x5,
        ref Vector256<int> x6,
        ref Vector256<int> x7)
    {
        var a0 = Avx2.UnpackLow(x0, x1).AsInt64();
        var a1 = Avx2.UnpackHigh(x0, x1).AsInt64();
        var a2 = Avx2.UnpackLow(x2, x3).AsInt64();
        var a3 = Avx2.UnpackHigh(x2, x3).AsInt64();
        var a4 = Avx2.UnpackLow(x4, x5).AsInt64();
        var a5 = Avx2.UnpackHigh(x4, x5).AsInt64();
        var a6 = Avx2.UnpackLow(x6, x7).AsInt64();
        var a7 = Avx2.UnpackHigh(x6, x7).AsInt64();

        var b0 = Avx2.UnpackLow(a0, a2);
        var b1 = Avx2.UnpackHigh(a0, a2);
        var b2 = Avx2.UnpackLow(a1, a3);
        var b3 = Avx2.UnpackHigh(a1, a3);
        var b4 = Avx2.UnpackLow(a4, a6);
        var b5 = Avx2.UnpackHigh(a4, a6);
        var b6 = Avx2.UnpackLow(a5, a7);
        var b7 = Avx2.UnpackHigh(a5, a7);

        x0 = Avx2.Permute2x128(b0, b4, 0x20).AsInt32();
        x1 = Avx2.Permute2x128(b1, b5, 0x20).AsInt32();
        x2 = Avx2.Permute2x128(b2, b6, 0x20).AsInt32();
        x3 = Avx2.Permute2x128(b3, b7, 0x20).AsInt32();
        x4 = Avx2.Permute2x128(b0, b4, 0x31).AsInt32();
        x5 = Avx2.Permute2x128(b1, b5, 0x31).AsInt32();
        x6 = Avx2.Permute2x128(b2, b6, 0x31).AsInt32();
        x7 = Avx2.Permute2x128(b3, b7, 0x31).AsInt32();
    }

    /// <summary>Two rows of column sums as samples, at <paramref name="at"/> and a stride on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store256<T>(Vector256<int> first, Vector256<int> second, ref ushort output, int at, int stride)
        where T : struct, IRdd36Transform
    {
        first >>= T.ColumnShift;
        second >>= T.ColumnShift;
        if (T.Bias != 0)
        {
            first += Vector256.Create(T.Bias);
            second += Vector256.Create(T.Bias);
        }

        // The pack takes what is outside 0 to 65535 to those, beyond the clamp's ends either way.
        var samples = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(first, second).AsInt64(), 0b11_01_10_00).AsUInt16();
        samples = Vector256.Min(Vector256.Max(samples, Vector256.Create((ushort)T.MinSample)), Vector256.Create((ushort)T.MaxSample));
        samples.GetLower().StoreUnsafe(ref Unsafe.Add(ref output, at));
        samples.GetUpper().StoreUnsafe(ref Unsafe.Add(ref output, at + stride));
    }

    /// <summary>Four rows of <paramref name="coefficients"/> transformed: each one's first four values and its last four.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rows128<T>(
        ref short coefficients,
        out Vector128<int> l0,
        out Vector128<int> l1,
        out Vector128<int> l2,
        out Vector128<int> l3,
        out Vector128<int> h0,
        out Vector128<int> h1,
        out Vector128<int> h2,
        out Vector128<int> h3)
        where T : struct, IRdd36Transform
    {
        var (x0, x4) = Vector128.Widen(Vector128.LoadUnsafe(ref coefficients));
        var (x1, x5) = Vector128.Widen(Vector128.LoadUnsafe(ref coefficients, 8));
        var (x2, x6) = Vector128.Widen(Vector128.LoadUnsafe(ref coefficients, 16));
        var (x3, x7) = Vector128.Widen(Vector128.LoadUnsafe(ref coefficients, 24));
        Transpose128(ref x0, ref x1, ref x2, ref x3);
        Transpose128(ref x4, ref x5, ref x6, ref x7);
        var isFlat = T.HasFlatRows ? Vector128.Equals(x1 | x2 | x3 | x4 | x5 | x6 | x7, Vector128<int>.Zero) : default;
        var flat = T.HasFlatRows ? (x0 + Vector128<int>.One) >> 1 : default;
        x0 = (x0 * T.W4) + Vector128.Create(1 << (T.RowShift - 1));
        Butterfly128<T>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
        l0 = x0 >> T.RowShift;
        l1 = x1 >> T.RowShift;
        l2 = x2 >> T.RowShift;
        l3 = x3 >> T.RowShift;
        h0 = x4 >> T.RowShift;
        h1 = x5 >> T.RowShift;
        h2 = x6 >> T.RowShift;
        h3 = x7 >> T.RowShift;
        if (T.HasFlatRows)
        {
            l0 = Vector128.ConditionalSelect(isFlat, flat, l0);
            l1 = Vector128.ConditionalSelect(isFlat, flat, l1);
            l2 = Vector128.ConditionalSelect(isFlat, flat, l2);
            l3 = Vector128.ConditionalSelect(isFlat, flat, l3);
            h0 = Vector128.ConditionalSelect(isFlat, flat, h0);
            h1 = Vector128.ConditionalSelect(isFlat, flat, h1);
            h2 = Vector128.ConditionalSelect(isFlat, flat, h2);
            h3 = Vector128.ConditionalSelect(isFlat, flat, h3);
        }

        Transpose128(ref l0, ref l1, ref l2, ref l3);
        Transpose128(ref h0, ref h1, ref h2, ref h3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Columns128<T>(
        ref Vector128<int> x0,
        ref Vector128<int> x1,
        ref Vector128<int> x2,
        ref Vector128<int> x3,
        ref Vector128<int> x4,
        ref Vector128<int> x5,
        ref Vector128<int> x6,
        ref Vector128<int> x7)
        where T : struct, IRdd36Transform
    {
        if (T.RowBias != 0)
        {
            x0 = ((x0 + Vector128.Create(T.RowBias)) << 16) >> 16;
        }

        x0 = ((x0 + Vector128.Create(T.RowRounding)) * T.W4) + Vector128.Create(T.ColumnRounding);
        Butterfly128<T>(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
    }

    /// <summary><see cref="Butterfly256"/> on four lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly128<T>(
        ref Vector128<int> x0,
        ref Vector128<int> x1,
        ref Vector128<int> x2,
        ref Vector128<int> x3,
        ref Vector128<int> x4,
        ref Vector128<int> x5,
        ref Vector128<int> x6,
        ref Vector128<int> x7)
        where T : struct, IRdd36Transform
    {
        var x4W4 = x4 * T.W4;
        var even = x0 + x4W4;
        var odd = x0 - x4W4;
        var outer = (x2 * T.W2) + (x6 * T.W6);
        var inner = (x2 * T.W6) - (x6 * T.W2);
        var a0 = even + outer;
        var a1 = odd + inner;
        var a2 = odd - inner;
        var a3 = even - outer;

        var b0 = (x1 * T.W1) + (x3 * T.W3) + (x5 * T.W5) + (x7 * T.W7);
        var b1 = (x1 * T.W3) - (x3 * T.W7) - (x5 * T.W1) - (x7 * T.W5);
        var b2 = (x1 * T.W5) - (x3 * T.W1) + (x5 * T.W7) + (x7 * T.W3);
        var b3 = (x1 * T.W7) - (x3 * T.W5) + (x5 * T.W3) - (x7 * T.W1);

        x0 = a0 + b0;
        x1 = a1 + b1;
        x2 = a2 + b2;
        x3 = a3 + b3;
        x4 = a3 - b3;
        x5 = a2 - b2;
        x6 = a1 - b1;
        x7 = a0 - b0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose128(ref Vector128<int> x0, ref Vector128<int> x1, ref Vector128<int> x2, ref Vector128<int> x3)
    {
        var a0 = VectorZip.Low(x0.AsUInt32(), x1.AsUInt32()).AsUInt64();
        var a1 = VectorZip.High(x0.AsUInt32(), x1.AsUInt32()).AsUInt64();
        var a2 = VectorZip.Low(x2.AsUInt32(), x3.AsUInt32()).AsUInt64();
        var a3 = VectorZip.High(x2.AsUInt32(), x3.AsUInt32()).AsUInt64();
        x0 = VectorZip.Low(a0, a2).AsInt32();
        x1 = VectorZip.High(a0, a2).AsInt32();
        x2 = VectorZip.Low(a1, a3).AsInt32();
        x3 = VectorZip.High(a1, a3).AsInt32();
    }

    /// <summary>One row of column sums as samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store128<T>(Vector128<int> low, Vector128<int> high, ref ushort output)
        where T : struct, IRdd36Transform
    {
        low >>= T.ColumnShift;
        high >>= T.ColumnShift;
        if (T.Bias != 0)
        {
            low += Vector128.Create(T.Bias);
            high += Vector128.Create(T.Bias);
        }

        // A sum shifted is 15 bits at most, so the saturating narrowing to 16 loses nothing.
        var samples = Vector128.NarrowWithSaturation(low, high);
        samples = Vector128.Min(Vector128.Max(samples, Vector128.Create((short)T.MinSample)), Vector128.Create((short)T.MaxSample));
        samples.AsUInt16().StoreUnsafe(ref output);
    }
}
#endif
