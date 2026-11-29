namespace ManagedCodecs.Opus;

/// <summary>
/// The inverse complex FFT CELT's inverse MDCT takes, unscaled: out[k] = sum_n in[n] e^(+2 pi i n k / M), for the four
/// sizes CELT uses (480, 240, 120, 60: 2^a 3 5). Mixed radix, decimation in time; <see cref="Reference"/> is the
/// definition, which the tests compare it with on random input (CLAUDE.md, Core idea).
/// </summary>
internal sealed class CeltFft
{
    private static readonly CeltFft?[] Cache = new CeltFft?[4];

    private readonly int _size;
    private readonly float[] _cos;
    private readonly float[] _sin;
    private readonly int[] _factors;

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
    }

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
    public void Inverse(ReadOnlySpan<float> input, Span<float> output) => Transform(input, 1, output, _size, 0);

    /// <summary>
    /// Decimation in time: the M points of <paramref name="input"/> taken every <paramref name="stride"/>, split into p
    /// sub-transforms of M/p points by the next factor, then combined with their twiddles.
    /// </summary>
    private void Transform(ReadOnlySpan<float> input, int stride, Span<float> output, int m, int factor)
    {
        if (m == 1)
        {
            output[0] = input[0];
            output[1] = input[1];
            return;
        }

        int p = _factors[factor];
        int q = m / p;
        for (int r = 0; r < p; r++)
        {
            Transform(input[(2 * r * stride)..], stride * p, output.Slice(2 * r * q, 2 * q), q, factor + 1);
        }

        // Combine: out[k + q s] = sum_r W^(r (k + q s)) sub_r[k], W = e^(2 pi i / m); twiddle index scaled to the table.
        int scale = _size / m;
        Span<float> tmp = stackalloc float[2 * 5];
        for (int k = 0; k < q; k++)
        {
            for (int r = 0; r < p; r++)
            {
                float re = output[2 * ((r * q) + k)];
                float im = output[(2 * ((r * q) + k)) + 1];
                int t = (r * k * scale) % _size;
                tmp[2 * r] = (re * _cos[t]) - (im * _sin[t]);
                tmp[(2 * r) + 1] = (re * _sin[t]) + (im * _cos[t]);
            }

            for (int s = 0; s < p; s++)
            {
                float re = 0;
                float im = 0;
                for (int r = 0; r < p; r++)
                {
                    int t = (r * s * q * scale) % _size;
                    re += (tmp[2 * r] * _cos[t]) - (tmp[(2 * r) + 1] * _sin[t]);
                    im += (tmp[2 * r] * _sin[t]) + (tmp[(2 * r) + 1] * _cos[t]);
                }

                output[2 * (k + (q * s))] = re;
                output[(2 * (k + (q * s))) + 1] = im;
            }
        }
    }
}
