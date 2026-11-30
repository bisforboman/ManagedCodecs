using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// SILK's parts by their definitions: the fixed-point steps against plain 64-bit arithmetic, NLSF stabilization's
/// spacings, the stability test on filters of known stability, and the resampler's gain and rate. The decoder as a whole
/// is checked bit for bit against the reference decoder (OpusVectorTests).
/// </summary>
public class SilkUnitTests
{
    [Fact]
    public void FixedPointStepsMatchTheirDefinitions()
    {
        var random = new Random(6716);
        for (int i = 0; i < 100_000; i++)
        {
            int a = random.Next(int.MinValue, int.MaxValue);
            int b = random.Next(int.MinValue, int.MaxValue);
            Assert.Equal((int)((a * (long)(short)b) >> 16), SilkMath.Smulwb(a, b));
            Assert.Equal((int)((a * (long)(b >> 16)) >> 16), SilkMath.Smulwt(a, b));
            Assert.Equal((int)((a * (long)b) >> 32), SilkMath.Smmul(a, b));
            int shift = random.Next(1, 31);
            Assert.Equal((int)((((long)a >> (shift - 1)) + 1) >> 1), SilkMath.RshiftRound(a, shift));
            Assert.Equal((int)Math.Clamp((long)a + b, int.MinValue, int.MaxValue), SilkMath.AddSat32(a, b));
            Assert.Equal((int)Math.Clamp((long)a - b, int.MinValue, int.MaxValue), SilkMath.SubSat32(a, b));

            // SMULWW: (a * b) >> 16, its low half truncated and its high half rounded, so within one of the exact value.
            int small = random.Next(-(1 << 20), 1 << 20);
            int c = random.Next(-(1 << 26), 1 << 26);
            Assert.InRange(SilkMath.Smulww(small, c) - ((small * (long)c) >> 16), -1, 1);
        }
    }

    [Fact]
    public void DivisionsAndLogarithmsApproximateTheirDefinitions()
    {
        var random = new Random(8251);
        for (int i = 0; i < 10_000; i++)
        {
            int a = random.Next(1, int.MaxValue);
            int b = random.Next(1 << 17, int.MaxValue); // 2^47 / b fits in 32 bits, as for the gains (above 2^16)
            double exact = (double)a / b * 65536;
            if (exact < int.MaxValue / 2)
            {
                Assert.True(Math.Abs(SilkMath.Div32VarQ(a, b, 16) - exact) <= (exact * 0.001) + 2, $"Div32VarQ({a}, {b}, 16)");
            }

            double inverse = (1L << 47) / (double)b;
            Assert.True(Math.Abs(SilkMath.Inverse32VarQ(b, 47) - inverse) <= (inverse * 0.001) + 2, $"Inverse32VarQ({b}, 47)");

            // Lin2Log keeps the input's top 8 bits (up to 1.4 below) and its curve is within 2 of log2's.
            Assert.True(Math.Abs(SilkMath.Lin2Log(a) - (128 * Math.Log2(a))) <= 4, $"Lin2Log({a}): {SilkMath.Lin2Log(a)}");
            int log = random.Next(0, 3967);
            double power = Math.Pow(2, log / 128.0);
            Assert.True(Math.Abs(SilkMath.Log2Lin(log) - power) <= (power * 0.01) + 1, $"Log2Lin({log}): {SilkMath.Log2Lin(log)}");
            double root = Math.Sqrt(a);
            Assert.True(Math.Abs(SilkMath.SqrtApprox(a) - root) <= (root * 0.02) + 1, $"SqrtApprox({a}): {SilkMath.SqrtApprox(a)}");
        }
    }

    [Fact]
    public void StabilizedNlsfsKeepTheirMinimumSpacings()
    {
        var random = new Random(16);
        var deltaMin = SilkNlsfCodebook.Wide.DeltaMinQ15;
        Span<short> nlsf = stackalloc short[16];
        for (int i = 0; i < 10_000; i++)
        {
            for (int k = 0; k < 16; k++)
            {
                nlsf[k] = (short)random.Next(0, 32768);
            }

            SilkLpc.Stabilize(nlsf, deltaMin, 16);
            Assert.True(nlsf[0] >= deltaMin[0]);
            for (int k = 1; k < 16; k++)
            {
                Assert.True(nlsf[k] - nlsf[k - 1] >= deltaMin[k], $"Spacing {k}: {nlsf[k] - nlsf[k - 1]} < {deltaMin[k]}.");
            }

            Assert.True(nlsf[15] <= 32768 - deltaMin[16]);
        }
    }

    [Fact]
    public void TheStabilityTestKnowsStableFromUnstable()
    {
        // 1 - 0.5 z^-1 (A = 0.5 in Q12): stable, prediction gain 1 / (1 - 0.25).
        Assert.InRange(SilkLpc.InversePredictionGain([2048, 0], 2), (int)(0.75 * (1 << 30)) - 1000, (int)(0.75 * (1 << 30)) + 1000);

        // A pole at 1 (the DC response) and a reflection coefficient past one: unstable.
        Assert.Equal(0, SilkLpc.InversePredictionGain([4096, 0], 2));
        Assert.Equal(0, SilkLpc.InversePredictionGain([0, -4500], 2));
    }

    [Fact]
    public void NlsfsBecomeAStableFilter()
    {
        var random = new Random(10);
        Span<short> nlsf = stackalloc short[16];
        Span<short> a = stackalloc short[16];
        foreach (var codebook in new[] { SilkNlsfCodebook.NarrowAndMedium, SilkNlsfCodebook.Wide })
        {
            int order = codebook.Order;
            for (int i = 0; i < 1000; i++)
            {
                for (int k = 0; k < order; k++)
                {
                    nlsf[k] = (short)random.Next(0, 32768);
                }

                SilkLpc.Stabilize(nlsf, codebook.DeltaMinQ15, order);
                SilkLpc.NlsfToLpc(a, nlsf, order);
                Assert.True(SilkLpc.InversePredictionGain(a[..order], order) > 0);
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    public void TheResamplerKeepsAConstantAndTheRate(int inputKHz)
    {
        var resampler = new SilkResampler(inputKHz);
        var input = new short[inputKHz * 20];
        Array.Fill(input, (short)10000);
        var output = new short[48 * 20];
        for (int frame = 0; frame < 3; frame++)
        {
            resampler.Process(output, input);
        }

        // After the filters settle, a constant comes out at its level (the FIR's taps sum to 1 in Q15).
        foreach (short sample in output)
        {
            Assert.InRange(sample, 9950, 10050);
        }
    }
}
