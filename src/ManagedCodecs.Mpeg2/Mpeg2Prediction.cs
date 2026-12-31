using System.Runtime.CompilerServices;
#if NET
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace ManagedCodecs.Mpeg2;

/// <summary>Forms predictions (ITU-T H.262, 7.6.4): a block of a reference's samples, at whole or half positions.</summary>
internal static class Mpeg2Prediction
{
    /// <summary>
    /// Writes the <paramref name="width"/> x <paramref name="height"/> samples from <paramref name="source"/> on (whose rows
    /// have one more sample with <paramref name="halfX"/>, and one more row follows with <paramref name="halfY"/>) to
    /// <paramref name="dest"/>, between two or four samples each at half positions; or with <paramref name="average"/> their
    /// mean with what is there, a second prediction (7.6.7). Every division rounds halves up.
    /// </summary>
    public static void Predict(ReadOnlySpan<byte> source, int sourceStride, Span<byte> dest, int destStride, int width, int height, bool halfX, bool halfY, bool average)
    {
#if NET
        if (Vector128.IsHardwareAccelerated && width is 8 or 16)
        {
            PredictVector128(source, sourceStride, dest, destStride, width, height, halfX, halfY, average);
            return;
        }
#endif
        PredictScalar(source, sourceStride, dest, destStride, width, height, halfX, halfY, average);
    }

    /// <summary><see cref="Predict"/> sample by sample, as the document has it.</summary>
    internal static void PredictScalar(ReadOnlySpan<byte> source, int sourceStride, Span<byte> dest, int destStride, int width, int height, bool halfX, bool halfY, bool average)
    {
        for (int y = 0; y < height; y++)
        {
            var row = source.Slice(y * sourceStride, width + (halfX ? 1 : 0));
            var output = dest.Slice(y * destStride, width);
            if (halfY)
            {
                var below = source.Slice((y + 1) * sourceStride, row.Length);
                if (halfX)
                {
                    for (int x = 0; x < output.Length; x++)
                    {
                        Store(ref output[x], (row[x] + row[x + 1] + below[x] + below[x + 1] + 2) >> 2, average);
                    }
                }
                else
                {
                    for (int x = 0; x < output.Length; x++)
                    {
                        Store(ref output[x], (row[x] + below[x] + 1) >> 1, average);
                    }
                }
            }
            else if (halfX)
            {
                for (int x = 0; x < output.Length; x++)
                {
                    Store(ref output[x], (row[x] + row[x + 1] + 1) >> 1, average);
                }
            }
            else if (average)
            {
                for (int x = 0; x < output.Length; x++)
                {
                    Store(ref output[x], row[x], average: true);
                }
            }
            else
            {
                row.CopyTo(output);
            }
        }
    }

#if NET
    /// <summary><see cref="Predict"/> a row at a time, for a width of 8 or 16; it reads and writes no sample but those needed.</summary>
    internal static void PredictVector128(ReadOnlySpan<byte> source, int sourceStride, Span<byte> dest, int destStride, int width, int height, bool halfX, bool halfY, bool average)
    {
        if (height <= 0)
        {
            return;
        }

        // The last sample of each, which the rows before it lie within.
        _ = source[((height - (halfY ? 0 : 1)) * sourceStride) + width - (halfX ? 0 : 1)];
        _ = dest[((height - 1) * destStride) + width - 1];
        ArgumentOutOfRangeException.ThrowIfNegative(sourceStride);
        ArgumentOutOfRangeException.ThrowIfNegative(destStride);
        ref byte from = ref MemoryMarshal.GetReference(source);
        ref byte to = ref MemoryMarshal.GetReference(dest);
        if (width == 16)
        {
            Rows(ref from, sourceStride, ref to, destStride, height, halfX, halfY, average, wide: true);
        }
        else
        {
            Rows(ref from, sourceStride, ref to, destStride, height, halfX, halfY, average, wide: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Rows(ref byte from, int sourceStride, ref byte to, int destStride, int height, bool halfX, bool halfY, bool average, bool wide)
    {
        if (halfX && halfY)
        {
            // Of a mean of two means, each rounded up, the four samples' own is one less where a pair's sum was odd and so
            // was the means': what the three roundings add beyond the one.
            var left = Load(ref from, wide);
            var right = Load(ref Unsafe.Add(ref from, 1), wide);
            var mean = Average(left, right);
            var odd = left ^ right;
            for (int y = 0; y < height; y++)
            {
                from = ref Unsafe.Add(ref from, sourceStride);
                left = Load(ref from, wide);
                right = Load(ref Unsafe.Add(ref from, 1), wide);
                var below = Average(left, right);
                var oddBelow = left ^ right;
                var value = Average(mean, below) - ((odd | oddBelow) & (mean ^ below) & Vector128<byte>.One);
                Store(ref to, value, average, wide);
                to = ref Unsafe.Add(ref to, destStride);
                mean = below;
                odd = oddBelow;
            }
        }
        else if (halfX || halfY)
        {
            nint other = halfX ? 1 : sourceStride;
            for (int y = 0; y < height; y++)
            {
                Store(ref to, Average(Load(ref from, wide), Load(ref Unsafe.Add(ref from, other), wide)), average, wide);
                from = ref Unsafe.Add(ref from, sourceStride);
                to = ref Unsafe.Add(ref to, destStride);
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                Store(ref to, Load(ref from, wide), average, wide);
                from = ref Unsafe.Add(ref from, sourceStride);
                to = ref Unsafe.Add(ref to, destStride);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ref byte source, bool wide) =>
        wide ? Vector128.LoadUnsafe(ref source) : Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref byte dest, Vector128<byte> value, bool average, bool wide)
    {
        if (average)
        {
            value = Average(Load(ref dest, wide), value);
        }

        if (wide)
        {
            value.StoreUnsafe(ref dest);
        }
        else
        {
            Unsafe.WriteUnaligned(ref dest, value.AsUInt64().ToScalar());
        }
    }

    // (a + b + 1) >> 1.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.Average(a, b);
        }

        if (AdvSimd.IsSupported)
        {
            return AdvSimd.FusedAddRoundedHalving(a, b);
        }

        return (a | b) - Vector128.ShiftRightLogical(a ^ b, 1);
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref byte sample, int value, bool average) => sample = (byte)(average ? (sample + value + 1) >> 1 : value);
}
