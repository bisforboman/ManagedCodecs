namespace ManagedCodecs.Opus;

/// <summary>
/// The signal analysis CELT's concealment of a lost frame uses (RFC 6716 4.4; not normative: the reference's, in its
/// float build, so that a lossy stream comes out as the reference decoder's): the pitch search over the decoded history
/// (pitch.c), and the linear prediction that turns the history into an excitation and back (celt_lpc.c). Each step
/// adds and multiplies in the reference's order: a pitch picked one sample off changes the whole concealed frame.
/// </summary>
internal static class CeltPitch
{
    /// <summary>
    /// pitch_downsample: the history of <paramref name="channels"/> channels (<paramref name="length"/> samples each),
    /// low-passed and halved into <paramref name="xLp"/> (the channels summed), then whitened by a fourth-order linear
    /// predictor, bandwidth-expanded, and a first-order one.
    /// </summary>
    public static void Downsample(float[][] x, Span<float> xLp, int length, int channels)
    {
        int half = length >> 1;
        for (int c = 0; c < channels; c++)
        {
            var xc = x[c];
            for (int i = 1; i < half; i++)
            {
                float v = .5f * ((.5f * (xc[(2 * i) - 1] + xc[(2 * i) + 1])) + xc[2 * i]);
                xLp[i] = c == 0 ? v : xLp[i] + v;
            }

            float v0 = .5f * ((.5f * xc[1]) + xc[0]);
            xLp[0] = c == 0 ? v0 : xLp[0] + v0;
        }

        Span<float> ac = stackalloc float[5];
        Autocorrelation(xLp[..half], ac, default, 0, 4);

        // A noise floor of -40 dB, and lag windowing.
        ac[0] *= 1.0001f;
        for (int i = 1; i <= 4; i++)
        {
            ac[i] -= ac[i] * (.008f * i) * (.008f * i);
        }

        Span<float> lpc = stackalloc float[4];
        Lpc(lpc, ac, 4);
        float tmp = 1f;
        for (int i = 0; i < 4; i++)
        {
            tmp = .9f * tmp;
            lpc[i] = lpc[i] * tmp;
        }

        Span<float> mem = stackalloc float[4];
        Fir(xLp[..half], lpc, mem, 4);
        mem[0] = 0;
        lpc[0] = .8f;
        Fir(xLp[..half], lpc, mem, 1);
    }

    /// <summary>
    /// pitch_search: the lag (below <paramref name="maxPitch"/>) at which <paramref name="y"/> best matches
    /// <paramref name="xLp"/> (<paramref name="length"/> samples), by a coarse search at a quarter of the rate, a finer
    /// one at half around its two best, and a half-sample refinement.
    /// </summary>
    public static int Search(ReadOnlySpan<float> xLp, ReadOnlySpan<float> y, int length, int maxPitch)
    {
        int lag = length + maxPitch;
        var xLp4 = new float[length >> 2];
        var yLp4 = new float[lag >> 2];
        var xcorr = new float[maxPitch >> 1];
        for (int j = 0; j < length >> 2; j++)
        {
            xLp4[j] = xLp[2 * j];
        }

        for (int j = 0; j < lag >> 2; j++)
        {
            yLp4[j] = y[2 * j];
        }

        // The coarse search, at a quarter of the rate.
        for (int i = 0; i < maxPitch >> 2; i++)
        {
            float sum = 0;
            for (int j = 0; j < length >> 2; j++)
            {
                sum += xLp4[j] * yLp4[i + j];
            }

            xcorr[i] = sum < -1 ? -1 : sum;
        }

        Span<int> best = stackalloc int[2];
        FindBest(xcorr, yLp4, length >> 2, maxPitch >> 2, best);

        // The finer search, at half the rate, near the two best.
        for (int i = 0; i < maxPitch >> 1; i++)
        {
            float sum = 0;
            xcorr[i] = 0;
            if (Math.Abs(i - (2 * best[0])) > 2 && Math.Abs(i - (2 * best[1])) > 2)
            {
                continue;
            }

            for (int j = 0; j < length >> 1; j++)
            {
                sum += xLp[j] * y[i + j];
            }

            xcorr[i] = sum < -1 ? -1 : sum;
        }

        FindBest(xcorr, y, length >> 1, maxPitch >> 1, best);

        // Pseudo-interpolation: half a sample towards the larger neighbour, if it is near the peak.
        int offset = 0;
        if (best[0] > 0 && best[0] < (maxPitch >> 1) - 1)
        {
            float a = xcorr[best[0] - 1];
            float b = xcorr[best[0]];
            float c = xcorr[best[0] + 1];
            if (c - a > .7f * (b - a))
            {
                offset = 1;
            }
            else if (a - c > .7f * (b - c))
            {
                offset = -1;
            }
        }

        return (2 * best[0]) - offset;
    }

    /// <summary>
    /// _celt_autocorr: <paramref name="ac"/>'s <paramref name="lag"/> + 1 autocorrelations of <paramref name="x"/>,
    /// its first and last <paramref name="overlap"/> samples windowed, plus 10 at lag 0.
    /// </summary>
    public static void Autocorrelation(ReadOnlySpan<float> x, Span<float> ac, ReadOnlySpan<float> window, int overlap, int lag)
    {
        int n = x.Length;
        var xx = x.ToArray();
        for (int i = 0; i < overlap; i++)
        {
            xx[i] = x[i] * window[i];
            xx[n - i - 1] = x[n - i - 1] * window[i];
        }

        for (; lag >= 0; lag--)
        {
            float d = 0;
            for (int i = lag; i < n; i++)
            {
                d += xx[i] * xx[i - lag];
            }

            ac[lag] = d;
        }

        ac[0] += 10;
    }

    /// <summary>_celt_lpc: the order-<paramref name="p"/> predictor of autocorrelations <paramref name="ac"/> (Levinson-Durbin), stopping at a 30 dB gain.</summary>
    public static void Lpc(Span<float> lpc, ReadOnlySpan<float> ac, int p)
    {
        float error = ac[0];
        lpc[..p].Clear();
        if (ac[0] == 0)
        {
            return;
        }

        for (int i = 0; i < p; i++)
        {
            float rr = 0;
            for (int j = 0; j < i; j++)
            {
                rr += lpc[j] * ac[i - j];
            }

            rr += ac[i + 1];
            float r = -(rr / error);
            lpc[i] = r;
            for (int j = 0; j < (i + 1) >> 1; j++)
            {
                float tmp1 = lpc[j];
                float tmp2 = lpc[i - 1 - j];
                lpc[j] = tmp1 + (r * tmp2);
                lpc[i - 1 - j] = tmp2 + (r * tmp1);
            }

            error -= r * r * error;
            if (error < .001f * ac[0])
            {
                break;
            }
        }
    }

    /// <summary>celt_fir, in place: x[i] + the sum of num[j] x[i-1-j], the earlier inputs from <paramref name="mem"/> on.</summary>
    public static void Fir(Span<float> x, ReadOnlySpan<float> num, Span<float> mem, int order)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float sum = x[i];
            for (int j = 0; j < order; j++)
            {
                sum += num[j] * mem[j];
            }

            for (int j = order - 1; j >= 1; j--)
            {
                mem[j] = mem[j - 1];
            }

            mem[0] = x[i];
            x[i] = sum;
        }
    }

    /// <summary>celt_iir, in place: x[i] less the sum of den[j] y[i-1-j], the earlier outputs from <paramref name="mem"/> on.</summary>
    public static void Iir(Span<float> x, ReadOnlySpan<float> den, Span<float> mem, int order)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float sum = x[i];
            for (int j = 0; j < order; j++)
            {
                sum -= den[j] * mem[j];
            }

            for (int j = order - 1; j >= 1; j--)
            {
                mem[j] = mem[j - 1];
            }

            mem[0] = sum;
            x[i] = sum;
        }
    }

    /// <summary>find_best_pitch: the two lags of the largest normalized correlation (xcorr² / the energy of y there).</summary>
    private static void FindBest(ReadOnlySpan<float> xcorr, ReadOnlySpan<float> y, int length, int maxPitch, Span<int> best)
    {
        float syy = 1;
        float bestNum0 = -1;
        float bestNum1 = -1;
        float bestDen0 = 0;
        float bestDen1 = 0;
        best[0] = 0;
        best[1] = 1;
        for (int j = 0; j < length; j++)
        {
            syy += y[j] * y[j];
        }

        for (int i = 0; i < maxPitch; i++)
        {
            if (xcorr[i] > 0)
            {
                float num = xcorr[i] * xcorr[i];
                if (num * bestDen1 > bestNum1 * syy)
                {
                    if (num * bestDen0 > bestNum0 * syy)
                    {
                        bestNum1 = bestNum0;
                        bestDen1 = bestDen0;
                        best[1] = best[0];
                        bestNum0 = num;
                        bestDen0 = syy;
                        best[0] = i;
                    }
                    else
                    {
                        bestNum1 = num;
                        bestDen1 = syy;
                        best[1] = i;
                    }
                }
            }

            syy += (y[i + length] * y[i + length]) - (y[i] * y[i]);
            syy = syy < 1 ? 1 : syy;
        }
    }
}
