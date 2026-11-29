namespace ManagedCodecs.Opus;

/// <summary>
/// The transcendental functions CELT's float build uses, in additions, multiplications and divisions alone (as
/// <see cref="ExactMath"/>): Math.Exp and Math.Cos differ in their last bit between .NET and the WebAssembly runtime, and
/// tools/wasm-check.sh compares the decoders' output between the two bit for bit. Each is computed in double, to well
/// under a double's last bit of the true value, then rounded to float as libopus rounds its double libm call.
/// </summary>
internal static class OpusMath
{
    /// <summary>celt_exp2: 2^<paramref name="x"/> (the reference's float build: exp(ln 2 x), rounded to float).</summary>
    public static float Exp2(float x)
    {
        if (x < -1100)
        {
            return 0;
        }

        double whole = Math.Floor(x);
        double f = x - whole; // [0, 1)

        // 2^f = e^(f ln 2) by its Taylor series: f ln 2 < 0.7, so 25 terms are past a double's precision.
        double t = f * 0.69314718055994530942;
        double sum = 1;
        double term = 1;
        for (int n = 1; n < 25; n++)
        {
            term *= t / n;
            sum += term;
        }

        return (float)Math.ScaleB(sum, (int)whole);
    }

    /// <summary>celt_cos_norm: cos(pi/2 <paramref name="x"/>) for x in [0, 1] (the reference: cos((.5f*PI)*x) in double).</summary>
    public static float CosHalfPi(float x)
    {
        // The reference multiplies in float first: (.5f*PI)*x with PI = 3.141592653f.
        double a = (float)(0.5f * 3.141592653f) * (double)x;
        a = (float)a;
        return (float)Cos(a);
    }

    /// <summary>cos(<paramref name="a"/>) for |a| at most 2, by its Taylor series in double.</summary>
    public static double Cos(double a)
    {
        double a2 = a * a;
        double sum = 1;
        double term = 1;
        for (int n = 1; n < 20; n++)
        {
            term *= -a2 / (((2 * n) - 1) * (2 * n));
            sum += term;
        }

        return sum;
    }
}
