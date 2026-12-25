using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET
using System.Runtime.Intrinsics;
#endif

namespace ManagedCodecs.Opus;

/// <summary>
/// CELT's inverse MDCT with its low-overlap window (RFC 6716 4.3.7; mdct.c's clt_mdct_backward): N/2 coefficients to N
/// windowed samples by an N/4-point complex FFT between two rotations. The rotations are exact,
/// e^(2 pi i (k + 1/8) / N); RFC 6716's code approximates the 1/8 by a small-angle step ("works because the cos is nearly
/// one"), where libopus, the oracle, now computes it exactly.
/// </summary>
internal sealed class CeltMdct
{
    private static readonly CeltMdct?[] Cache = new CeltMdct?[4];

    private readonly int _n;
    private readonly float[] _cos;
    private readonly float[] _sin;

    // The rotations for the vector post-rotation, for each pair of points (i, i + 1): cos(i), cos(i), cos(i + 1),
    // cos(i + 1), then -sin(i), sin(i), -sin(i + 1), sin(i + 1).
    private readonly float[] _pairs;
    private readonly CeltFft _fft;

    private CeltMdct(int n)
    {
        _n = n;
        int n4 = n >> 2;
        _cos = new float[n4];
        _sin = new float[n4];
        for (int i = 0; i < n4; i++)
        {
            // 2 pi (i + 1/8) / N = pi (8 i + 1) / (4 N).
            _cos[i] = (float)ExactMath.CosPi((8 * i) + 1, 4 * n);
            _sin[i] = (float)ExactMath.SinPi((8 * i) + 1, 4 * n);
        }

        _pairs = new float[4 * n4];
        for (int i = 0; i < n4; i++)
        {
            int at = (8 * (i >> 1)) + (2 * (i & 1));
            _pairs[at] = _pairs[at + 1] = _cos[i];
            _pairs[at + 4] = -_sin[i];
            _pairs[at + 5] = _sin[i];
        }

        _fft = CeltFft.Of(n4);
    }

    /// <summary>The transform of <paramref name="n"/> samples (240, 480, 960 or 1920), made once.</summary>
    public static CeltMdct Of(int n)
    {
        int slot = n switch { 1920 => 0, 960 => 1, 480 => 2, 240 => 3, _ => throw new ArgumentOutOfRangeException(nameof(n)) };
        var mdct = Volatile.Read(ref Cache[slot]);
        if (mdct is null)
        {
            mdct = new CeltMdct(n);
            mdct = Interlocked.CompareExchange(ref Cache[slot], mdct, null) ?? mdct;
        }

        return mdct;
    }

    /// <summary>
    /// The inverse transform of N/2 coefficients (<paramref name="input"/>, every <paramref name="stride"/>-th: short blocks
    /// are interleaved) into <paramref name="output"/> from <paramref name="at"/>, which may start (N/2 - overlap)/2
    /// before the window's first sample. The overlap's first half is added to what is there (the previous block's tail),
    /// the rest written.
    /// </summary>
    public void Backward(ReadOnlySpan<float> input, int stride, Span<float> output, int at) => Backward(input, stride, output, at, vector: true);

    /// <summary><see cref="Backward(ReadOnlySpan{float}, int, Span{float}, int)"/>, vectorized only if <paramref name="vector"/> (and accelerated).</summary>
    public void Backward(ReadOnlySpan<float> input, int stride, Span<float> output, int at, bool vector)
    {
        int n = _n;
        int n2 = n >> 1;
        int n4 = n >> 2;
        Span<float> f = stackalloc float[n2];
        Span<float> f2 = stackalloc float[n2];

        // Pre-rotation: z = -(x2 + i x1) e^(2 pi i (k + 1/8) / N), x1 the even coefficients up, x2 the odd ones down,
        // each written where the FFT's butterflies take it.
        var position = _fft.Position;
        for (int i = 0; i < n4; i++)
        {
            float x1 = input[2 * i * stride];
            float x2 = input[(n2 - 1 - (2 * i)) * stride];
            float c = _cos[i];
            float s = _sin[i];
            int j = position[i];
            f[2 * j] = -((x2 * c) - (x1 * s));
            f[(2 * j) + 1] = -((x2 * s) + (x1 * c));
        }

        _fft.Transform(f, vector);

        // Post-rotation, z e^(2 pi i (k + 1/8) / N), and the middle of the window de-shuffled in the same pass: point i's
        // real part (negated) to 2i, its imaginary part to N/2 - 1 - 2i.
        ref float pf = ref MemoryMarshal.GetReference(f);
        ref float pf2 = ref MemoryMarshal.GetReference(f2);
        ref float cos = ref MemoryMarshal.GetArrayDataReference(_cos);
        ref float sin = ref MemoryMarshal.GetArrayDataReference(_sin);
        int from = 0;
#if NET
        if (vector && Vector128.IsHardwareAccelerated)
        {
            PostRotatePairs(ref pf, ref pf2, n4);
            from = n4;
        }
#endif

        for (int i = from; i < n4; i++)
        {
            float re = Unsafe.Add(ref pf, 2 * i);
            float im = Unsafe.Add(ref pf, (2 * i) + 1);
            float c = Unsafe.Add(ref cos, i);
            float s = Unsafe.Add(ref sin, i);
            Unsafe.Add(ref pf2, 2 * i) = -((re * c) - (im * s));
            Unsafe.Add(ref pf2, n2 - 1 - (2 * i)) = (im * c) + (re * s);
        }

        BackwardMirror(f2, output, at);
    }

    private void BackwardMirror(ReadOnlySpan<float> f2, Span<float> output, int at)
    {
        var window = CeltTables.Window;
        const int Overlap = CeltTables.Overlap;
        int n = _n;
        int n2 = n >> 1;
        int n4 = n >> 2;

        // Mirror on both sides for TDAC, the overlap windowed.
        int o = at - ((n2 - Overlap) >> 1);
        int fp1 = n4 - 1;
        int xp1 = o + n2 - 1;
        int yp1 = o + n4 - (Overlap / 2);
        int wp1 = 0;
        int wp2 = Overlap - 1;

        // Outside the overlap, both run down together: a copy.
        int plain = n4 - (Overlap / 2);
        f2.Slice(n4 - plain, plain).CopyTo(output.Slice(xp1 - plain + 1, plain));
        fp1 -= plain;
        xp1 -= plain;
        for (int i1 = plain; i1 < n4; i1++)
        {
            float x1 = f2[fp1--];
            output[yp1++] += -(window[wp1] * x1);
            output[xp1--] += window[wp2] * x1;
            wp1++;
            wp2--;
        }

        int fp2 = n4;
        int xp2 = o + n2;
        int yp2 = o + n - 1 - (n4 - (Overlap / 2));
        wp1 = 0;
        wp2 = Overlap - 1;
        f2.Slice(fp2, plain).CopyTo(output.Slice(xp2, plain));
        fp2 += plain;
        xp2 += plain;
        for (int i2 = plain; i2 < n4; i2++)
        {
            float x2 = f2[fp2++];
            output[yp2--] = window[wp1] * x2;
            output[xp2++] = window[wp2] * x2;
            wp1++;
            wp2--;
        }
    }

#if NET
    // The post-rotation two points at a time, front points i, i + 1 with back points N/4 - 2 - i, N/4 - 1 - i: each
    // pair's (-re, im) results, the real parts at 2i, the imaginary ones at N/2 - 1 - 2i, fill each other's odd slots.
    // Each lane computes the scalar expressions (N/4 is a multiple of 4 at every size: no point is left).
    private void PostRotatePairs(ref float f, ref float f2, int n4)
    {
        ref float pairs = ref MemoryMarshal.GetArrayDataReference(_pairs);
        var negateReal = Vector128.Create(-1f, 1f, -1f, 1f);
        var odd = Vector128.Create(0, -1, 0, -1).AsSingle();
        for (int i = 0; i < n4 / 2; i += 2)
        {
            int j = n4 - 2 - i;
            var front = Rotate(Vector128.LoadUnsafe(ref f, (nuint)(2 * i)), ref Unsafe.Add(ref pairs, 4 * i)) * negateReal;
            var back = Rotate(Vector128.LoadUnsafe(ref f, (nuint)(2 * j)), ref Unsafe.Add(ref pairs, 4 * j)) * negateReal;
            var order = Vector128.Create(0, 3, 2, 1);
            Vector128.ConditionalSelect(odd, Vector128.Shuffle(back, order), front).StoreUnsafe(ref f2, (nuint)(2 * i));
            Vector128.ConditionalSelect(odd, Vector128.Shuffle(front, order), back).StoreUnsafe(ref f2, (nuint)(2 * j));
        }
    }

    // A pair of complex points times their rotations: re c - im s and im c + re s in each lane.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Rotate(Vector128<float> v, ref float w) =>
        (v * Vector128.LoadUnsafe(ref w)) + (Vector128.Shuffle(v, Vector128.Create(1, 0, 3, 2)) * Vector128.LoadUnsafe(ref w, 4));
#endif
}
