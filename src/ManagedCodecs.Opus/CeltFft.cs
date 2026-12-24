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
    private readonly float[] _cos;
    private readonly float[] _sin;
    private readonly int[] _factors;
    private readonly int[] _position;

    private CeltFft(int size)
    {
        _size = size;
        _cos = new float[size];
        _sin = new float[size];
        for (int k = 0; k < size; k++)
        {
            // e^(2 pi i k / M): cos and sin of pi 2k / M, exact on every runtime.
            _cos[k] = (float)ExactMath.CosPi(2 * k, size);
            _sin[k] = (float)ExactMath.SinPi(2 * k, size);
        }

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
        int m = 1;
        for (int f = _factors.Length - 1; f >= 0; f--)
        {
            int p = _factors[f];
            int q = m;
            m *= p;
            int scale = _size / m;
            for (int g = 0; g < _size; g += m)
            {
                var group = data.Slice(2 * g, 2 * m);
                switch (p)
                {
                    case 2:
                        Radix2(group, q, scale);
                        break;
                    case 3:
                        Radix3(group, q, scale);
                        break;
                    case 4:
                        Radix4(group, q, scale);
                        break;
                    default:
                        Radix5(group, q, scale);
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

    private void Radix2(Span<float> x, int q, int scale)
    {
        var cos = _cos;
        var sin = _sin;
        for (int k = 0; k < q; k++)
        {
            int t = k * scale;
            int a = 2 * k;
            int b = 2 * (k + q);
            float re = (x[b] * cos[t]) - (x[b + 1] * sin[t]);
            float im = (x[b] * sin[t]) + (x[b + 1] * cos[t]);
            float re0 = x[a];
            float im0 = x[a + 1];
            x[a] = re0 + re;
            x[a + 1] = im0 + im;
            x[b] = re0 - re;
            x[b + 1] = im0 - im;
        }
    }

    // W_3 = -1/2 + i sqrt(3)/2: out1,2 = x0 - (x1 + x2)/2 +- i sqrt(3)/2 (x1 - x2).
    private void Radix3(Span<float> x, int q, int scale)
    {
        var cos = _cos;
        var sin = _sin;
        float s3 = Sin3;
        for (int k = 0; k < q; k++)
        {
            int i0 = 2 * k;
            int i1 = 2 * (k + q);
            int i2 = 2 * (k + (2 * q));
            int t1 = k * scale;
            int t2 = 2 * t1;
            float r1 = (x[i1] * cos[t1]) - (x[i1 + 1] * sin[t1]);
            float m1 = (x[i1] * sin[t1]) + (x[i1 + 1] * cos[t1]);
            float r2 = (x[i2] * cos[t2]) - (x[i2 + 1] * sin[t2]);
            float m2 = (x[i2] * sin[t2]) + (x[i2 + 1] * cos[t2]);
            float sr = r1 + r2;
            float si = m1 + m2;
            float dr = s3 * (r1 - r2);
            float di = s3 * (m1 - m2);
            float r0 = x[i0];
            float m0 = x[i0 + 1];
            float hr = r0 - (0.5f * sr);
            float hi = m0 - (0.5f * si);
            x[i0] = r0 + sr;
            x[i0 + 1] = m0 + si;
            x[i1] = hr - di;
            x[i1 + 1] = hi + dr;
            x[i2] = hr + di;
            x[i2 + 1] = hi - dr;
        }
    }

    // W_4 = i: out0,2 = (x0 + x2) +- (x1 + x3), out1,3 = (x0 - x2) +- i (x1 - x3).
    private void Radix4(Span<float> x, int q, int scale)
    {
        var cos = _cos;
        var sin = _sin;
        for (int k = 0; k < q; k++)
        {
            int i0 = 2 * k;
            int i1 = 2 * (k + q);
            int i2 = 2 * (k + (2 * q));
            int i3 = 2 * (k + (3 * q));
            int t1 = k * scale;
            int t2 = 2 * t1;
            int t3 = 3 * t1;
            float r0 = x[i0];
            float m0 = x[i0 + 1];
            float r1 = (x[i1] * cos[t1]) - (x[i1 + 1] * sin[t1]);
            float m1 = (x[i1] * sin[t1]) + (x[i1 + 1] * cos[t1]);
            float r2 = (x[i2] * cos[t2]) - (x[i2 + 1] * sin[t2]);
            float m2 = (x[i2] * sin[t2]) + (x[i2 + 1] * cos[t2]);
            float r3 = (x[i3] * cos[t3]) - (x[i3 + 1] * sin[t3]);
            float m3 = (x[i3] * sin[t3]) + (x[i3 + 1] * cos[t3]);
            float sr02 = r0 + r2;
            float si02 = m0 + m2;
            float dr02 = r0 - r2;
            float di02 = m0 - m2;
            float sr13 = r1 + r3;
            float si13 = m1 + m3;
            float dr13 = r1 - r3;
            float di13 = m1 - m3;
            x[i0] = sr02 + sr13;
            x[i0 + 1] = si02 + si13;
            x[i2] = sr02 - sr13;
            x[i2 + 1] = si02 - si13;
            x[i1] = dr02 - di13;
            x[i1 + 1] = di02 + dr13;
            x[i3] = dr02 + di13;
            x[i3 + 1] = di02 - dr13;
        }
    }

    // With a = x1 + x4, b = x1 - x4, c = x2 + x3, d = x2 - x3 and W_5 = c1 + i s1, W_5^2 = c2 + i s2:
    // out1,4 = x0 + c1 a + c2 c +- i (s1 b + s2 d), out2,3 = x0 + c2 a + c1 c +- i (s2 b - s1 d).
    private void Radix5(Span<float> x, int q, int scale)
    {
        var cos = _cos;
        var sin = _sin;
        float c1 = Cos5;
        float s1 = Sin5;
        float c2 = Cos25;
        float s2 = Sin25;
        for (int k = 0; k < q; k++)
        {
            int i0 = 2 * k;
            int i1 = 2 * (k + q);
            int i2 = 2 * (k + (2 * q));
            int i3 = 2 * (k + (3 * q));
            int i4 = 2 * (k + (4 * q));
            int t1 = k * scale;
            int t2 = 2 * t1;
            int t3 = 3 * t1;
            int t4 = 4 * t1;
            float r1 = (x[i1] * cos[t1]) - (x[i1 + 1] * sin[t1]);
            float m1 = (x[i1] * sin[t1]) + (x[i1 + 1] * cos[t1]);
            float r2 = (x[i2] * cos[t2]) - (x[i2 + 1] * sin[t2]);
            float m2 = (x[i2] * sin[t2]) + (x[i2 + 1] * cos[t2]);
            float r3 = (x[i3] * cos[t3]) - (x[i3 + 1] * sin[t3]);
            float m3 = (x[i3] * sin[t3]) + (x[i3 + 1] * cos[t3]);
            float r4 = (x[i4] * cos[t4]) - (x[i4 + 1] * sin[t4]);
            float m4 = (x[i4] * sin[t4]) + (x[i4 + 1] * cos[t4]);
            float ar = r1 + r4;
            float ai = m1 + m4;
            float br = r1 - r4;
            float bi = m1 - m4;
            float cr = r2 + r3;
            float ci = m2 + m3;
            float dr = r2 - r3;
            float di = m2 - m3;
            float r0 = x[i0];
            float m0 = x[i0 + 1];
            float pr1 = r0 + (c1 * ar) + (c2 * cr);
            float pi1 = m0 + (c1 * ai) + (c2 * ci);
            float qr1 = (s1 * br) + (s2 * dr);
            float qi1 = (s1 * bi) + (s2 * di);
            float pr2 = r0 + (c2 * ar) + (c1 * cr);
            float pi2 = m0 + (c2 * ai) + (c1 * ci);
            float qr2 = (s2 * br) - (s1 * dr);
            float qi2 = (s2 * bi) - (s1 * di);
            x[i0] = r0 + ar + cr;
            x[i0 + 1] = m0 + ai + ci;
            x[i1] = pr1 - qi1;
            x[i1 + 1] = pi1 + qr1;
            x[i4] = pr1 + qi1;
            x[i4 + 1] = pi1 - qr1;
            x[i2] = pr2 - qi2;
            x[i2 + 1] = pi2 + qr2;
            x[i3] = pr2 + qi2;
            x[i3 + 1] = pi2 - qr2;
        }
    }
}
