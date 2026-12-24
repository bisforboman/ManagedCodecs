using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCodecs.Opus;

/// <summary>
/// The inverse complex FFT CELT's inverse MDCT takes, unscaled: out[k] = sum_n in[n] e^(+2 pi i n k / M), for the four
/// sizes CELT uses (480, 240, 120, 60: 2^a 3 5). Mixed radix, decimation in time, iterative: the points are put in
/// digit-reversed order (<see cref="Position"/>), then each factor's butterflies run over them in place, the last factor
/// first. <see cref="Reference"/> is the definition, which the tests compare it with on random input (CLAUDE.md, Core
/// idea).
/// </summary>
internal sealed class CeltFft
{
    private static readonly CeltFft?[] Cache = new CeltFft?[4];

    // e^(2 pi i / 3) and e^(2 pi i / 5), e^(4 pi i / 5): the radix-3 and radix-5 butterflies' constants.
    private static readonly float Sin3 = (float)ExactMath.SinPi(2, 3);
    private static readonly float Cos5 = (float)ExactMath.CosPi(2, 5);
    private static readonly float Sin5 = (float)ExactMath.SinPi(2, 5);
    private static readonly float Cos25 = (float)ExactMath.CosPi(4, 5);
    private static readonly float Sin25 = (float)ExactMath.SinPi(4, 5);

    private readonly int _size;
    private readonly int[] _factors;

    // Each factor's twiddles in the order its butterflies read them: for each k, W^(r k) for r = 1 .. p - 1 as cos, sin.
    private readonly float[][] _twiddles;
    private readonly int[] _position;

    private CeltFft(int size)
    {
        _size = size;
        var factors = new List<int>();
        int n = size;
        foreach (int p in new[] { 4, 2, 3, 5 })
        {
            while (n % p == 0)
            {
                factors.Add(p);
                n /= p;
            }
        }

        if (n != 1)
        {
            throw new ArgumentException($"CELT's FFT has no size {size}.", nameof(size));
        }

        _factors = [.. factors];
        _position = new int[size];
        Place(0, 1, 0, size, 0);

        // W = e^(2 pi i / m) of the factor's combined size m = p q: W^(r k) = e^(2 pi i r k (size / m) / size), its
        // cos and sin exact on every runtime.
        _twiddles = new float[_factors.Length][];
        int m = 1;
        for (int f = _factors.Length - 1; f >= 0; f--)
        {
            int p = _factors[f];
            int q = m;
            m *= p;
            int scale = size / m;
            var table = new float[2 * (p - 1) * q];
            for (int k = 0; k < q; k++)
            {
                for (int r = 1; r < p; r++)
                {
                    int t = r * k * scale;
                    table[2 * (((p - 1) * k) + r - 1)] = (float)ExactMath.CosPi(2 * t, size);
                    table[(2 * (((p - 1) * k) + r - 1)) + 1] = (float)ExactMath.SinPi(2 * t, size);
                }
            }

            _twiddles[f] = table;
        }
    }

    /// <summary>
    /// Where each input point goes before the butterflies: the recursive decimation's leaves, input point
    /// <c>i</c> at <c>Position[i]</c>.
    /// </summary>
    public ReadOnlySpan<int> Position => _position;

    /// <summary>The transform of <paramref name="size"/> points (one of CELT's four), made once.</summary>
    public static CeltFft Of(int size)
    {
        int slot = size switch { 480 => 0, 240 => 1, 120 => 2, 60 => 3, _ => throw new ArgumentOutOfRangeException(nameof(size)) };
        var fft = Volatile.Read(ref Cache[slot]);
        if (fft is null)
        {
            fft = new CeltFft(size);
            fft = Interlocked.CompareExchange(ref Cache[slot], fft, null) ?? fft;
        }

        return fft;
    }

    /// <summary>The definition, O(M^2): what <see cref="Inverse"/> must equal; interleaved re, im in and out.</summary>
    public static void Reference(ReadOnlySpan<float> input, Span<float> output, int m)
    {
        for (int k = 0; k < m; k++)
        {
            double re = 0;
            double im = 0;
            for (int n = 0; n < m; n++)
            {
                long e = ((long)n * k) % m;
                double c = ExactMath.CosPi(2 * e, m);
                double s = ExactMath.SinPi(2 * e, m);
                re += (input[2 * n] * c) - (input[(2 * n) + 1] * s);
                im += (input[2 * n] * s) + (input[(2 * n) + 1] * c);
            }

            output[2 * k] = (float)re;
            output[(2 * k) + 1] = (float)im;
        }
    }

    /// <summary>The inverse FFT of <paramref name="input"/> (interleaved re, im) into <paramref name="output"/>.</summary>
    public void Inverse(ReadOnlySpan<float> input, Span<float> output)
    {
        var position = _position;
        for (int i = 0; i < position.Length; i++)
        {
            int j = position[i];
            output[2 * j] = input[2 * i];
            output[(2 * j) + 1] = input[(2 * i) + 1];
        }

        Transform(output);
    }

    /// <summary>
    /// The butterflies, in place on points already in <see cref="Position"/>'s order: for each factor p from the last,
    /// groups of p sub-transforms of q points combined into p q, out[k + q s] = sum_r W^(r k) W_p^(r s) sub_r[k].
    /// </summary>
    public void Transform(Span<float> data)
    {
        if (data.Length < 2 * _size)
        {
            throw new ArgumentException("Too few points for the transform.", nameof(data));
        }

        ref float x = ref MemoryMarshal.GetReference(data);
        int m = 1;
        for (int f = _factors.Length - 1; f >= 0; f--)
        {
            int p = _factors[f];
            int q = m;
            m *= p;
            ref float w = ref MemoryMarshal.GetArrayDataReference(_twiddles[f]);
            for (int g = 0; g < _size; g += m)
            {
                ref float group = ref Unsafe.Add(ref x, 2 * g);
                switch (p)
                {
                    case 2:
                        Radix2(ref group, ref w, q);
                        break;
                    case 3:
                        Radix3(ref group, ref w, q);
                        break;
                    case 4:
                        Radix4(ref group, ref w, q);
                        break;
                    default:
                        Radix5(ref group, ref w, q);
                        break;
                }
            }
        }
    }

    private void Place(int input, int stride, int output, int m, int factor)
    {
        if (m == 1)
        {
            _position[input] = output;
            return;
        }

        int p = _factors[factor];
        int q = m / p;
        for (int r = 0; r < p; r++)
        {
            Place(input + (r * stride), stride * p, output + (r * q), q, factor + 1);
        }
    }

    private static void Rotate(ref float x, ref float w, out float re, out float im)
    {
        float c = w;
        float s = Unsafe.Add(ref w, 1);
        float xr = x;
        float xi = Unsafe.Add(ref x, 1);
        re = (xr * c) - (xi * s);
        im = (xr * s) + (xi * c);
    }

    private static void Radix2(ref float x, ref float w, int q)
    {
        for (int k = 0; k < q; k++)
        {
            ref float a = ref Unsafe.Add(ref x, 2 * k);
            ref float b = ref Unsafe.Add(ref x, 2 * (k + q));
            Rotate(ref b, ref Unsafe.Add(ref w, 2 * k), out float re, out float im);
            float re0 = a;
            float im0 = Unsafe.Add(ref a, 1);
            a = re0 + re;
            Unsafe.Add(ref a, 1) = im0 + im;
            b = re0 - re;
            Unsafe.Add(ref b, 1) = im0 - im;
        }
    }

    // W_3 = -1/2 + i sqrt(3)/2: out1,2 = x0 - (x1 + x2)/2 +- i sqrt(3)/2 (x1 - x2).
    private static void Radix3(ref float x, ref float w, int q)
    {
        float s3 = Sin3;
        for (int k = 0; k < q; k++)
        {
            ref float x0 = ref Unsafe.Add(ref x, 2 * k);
            ref float x1 = ref Unsafe.Add(ref x, 2 * (k + q));
            ref float x2 = ref Unsafe.Add(ref x, 2 * (k + (2 * q)));
            ref float wk = ref Unsafe.Add(ref w, 4 * k);
            Rotate(ref x1, ref wk, out float r1, out float m1);
            Rotate(ref x2, ref Unsafe.Add(ref wk, 2), out float r2, out float m2);
            float sr = r1 + r2;
            float si = m1 + m2;
            float dr = s3 * (r1 - r2);
            float di = s3 * (m1 - m2);
            float r0 = x0;
            float m0 = Unsafe.Add(ref x0, 1);
            float hr = r0 - (0.5f * sr);
            float hi = m0 - (0.5f * si);
            x0 = r0 + sr;
            Unsafe.Add(ref x0, 1) = m0 + si;
            x1 = hr - di;
            Unsafe.Add(ref x1, 1) = hi + dr;
            x2 = hr + di;
            Unsafe.Add(ref x2, 1) = hi - dr;
        }
    }

    // W_4 = i: out0,2 = (x0 + x2) +- (x1 + x3), out1,3 = (x0 - x2) +- i (x1 - x3).
    private static void Radix4(ref float x, ref float w, int q)
    {
        for (int k = 0; k < q; k++)
        {
            ref float x0 = ref Unsafe.Add(ref x, 2 * k);
            ref float x1 = ref Unsafe.Add(ref x, 2 * (k + q));
            ref float x2 = ref Unsafe.Add(ref x, 2 * (k + (2 * q)));
            ref float x3 = ref Unsafe.Add(ref x, 2 * (k + (3 * q)));
            ref float wk = ref Unsafe.Add(ref w, 6 * k);
            float r0 = x0;
            float m0 = Unsafe.Add(ref x0, 1);
            Rotate(ref x1, ref wk, out float r1, out float m1);
            Rotate(ref x2, ref Unsafe.Add(ref wk, 2), out float r2, out float m2);
            Rotate(ref x3, ref Unsafe.Add(ref wk, 4), out float r3, out float m3);
            float sr02 = r0 + r2;
            float si02 = m0 + m2;
            float dr02 = r0 - r2;
            float di02 = m0 - m2;
            float sr13 = r1 + r3;
            float si13 = m1 + m3;
            float dr13 = r1 - r3;
            float di13 = m1 - m3;
            x0 = sr02 + sr13;
            Unsafe.Add(ref x0, 1) = si02 + si13;
            x2 = sr02 - sr13;
            Unsafe.Add(ref x2, 1) = si02 - si13;
            x1 = dr02 - di13;
            Unsafe.Add(ref x1, 1) = di02 + dr13;
            x3 = dr02 + di13;
            Unsafe.Add(ref x3, 1) = di02 - dr13;
        }
    }

    // With a = x1 + x4, b = x1 - x4, c = x2 + x3, d = x2 - x3 and W_5 = c1 + i s1, W_5^2 = c2 + i s2:
    // out1,4 = x0 + c1 a + c2 c +- i (s1 b + s2 d), out2,3 = x0 + c2 a + c1 c +- i (s2 b - s1 d).
    private static void Radix5(ref float x, ref float w, int q)
    {
        float c1 = Cos5;
        float s1 = Sin5;
        float c2 = Cos25;
        float s2 = Sin25;
        for (int k = 0; k < q; k++)
        {
            ref float x0 = ref Unsafe.Add(ref x, 2 * k);
            ref float x1 = ref Unsafe.Add(ref x, 2 * (k + q));
            ref float x2 = ref Unsafe.Add(ref x, 2 * (k + (2 * q)));
            ref float x3 = ref Unsafe.Add(ref x, 2 * (k + (3 * q)));
            ref float x4 = ref Unsafe.Add(ref x, 2 * (k + (4 * q)));
            ref float wk = ref Unsafe.Add(ref w, 8 * k);
            Rotate(ref x1, ref wk, out float r1, out float m1);
            Rotate(ref x2, ref Unsafe.Add(ref wk, 2), out float r2, out float m2);
            Rotate(ref x3, ref Unsafe.Add(ref wk, 4), out float r3, out float m3);
            Rotate(ref x4, ref Unsafe.Add(ref wk, 6), out float r4, out float m4);
            float ar = r1 + r4;
            float ai = m1 + m4;
            float br = r1 - r4;
            float bi = m1 - m4;
            float cr = r2 + r3;
            float ci = m2 + m3;
            float dr = r2 - r3;
            float di = m2 - m3;
            float r0 = x0;
            float m0 = Unsafe.Add(ref x0, 1);
            float pr1 = r0 + (c1 * ar) + (c2 * cr);
            float pi1 = m0 + (c1 * ai) + (c2 * ci);
            float qr1 = (s1 * br) + (s2 * dr);
            float qi1 = (s1 * bi) + (s2 * di);
            float pr2 = r0 + (c2 * ar) + (c1 * cr);
            float pi2 = m0 + (c2 * ai) + (c1 * ci);
            float qr2 = (s2 * br) - (s1 * dr);
            float qi2 = (s2 * bi) - (s1 * di);
            x0 = r0 + ar + cr;
            Unsafe.Add(ref x0, 1) = m0 + ai + ci;
            x1 = pr1 - qi1;
            Unsafe.Add(ref x1, 1) = pi1 + qr1;
            x4 = pr1 + qi1;
            Unsafe.Add(ref x4, 1) = pi1 - qr1;
            x2 = pr2 - qi2;
            Unsafe.Add(ref x2, 1) = pi2 + qr2;
            x3 = pr2 + qi2;
            Unsafe.Add(ref x3, 1) = pi2 - qr2;
        }
    }
}
