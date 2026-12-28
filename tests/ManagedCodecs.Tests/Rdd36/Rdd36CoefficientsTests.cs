using ManagedCodecs.Rdd36;

namespace ManagedCodecs.Tests.Rdd36;

/// <summary>
/// The coefficients' fast reader (<see cref="Rdd36Coefficients.Read"/>: tables, and several codes from one window) against
/// the document's syntax a code at a time (<see cref="Rdd36Coefficients.ReadReference"/>): the same blocks, or the same
/// refusal, for data as encoders write it, with codes of every length, cut short and damaged.
/// </summary>
public class Rdd36CoefficientsTests
{
    [Theory]
    [InlineData(0)] // as pictures have them: small levels, short runs
    [InlineData(1)] // sparse: runs of any length
    [InlineData(2)] // noise: every coefficient, levels to 4000
    [InlineData(3)] // levels of any size a coefficient can have
    [InlineData(4)] // DC coefficients alone, far apart
    public void ReadsWhatTheReferenceReads(int kind)
    {
        var random = new Random(kind);
        for (int round = 0; round < 1500; round++)
        {
            int blocks = 1 << random.Next(0, 6);
            var data = Rdd36FrameWriter.ScannedCoefficients(Scanned(random, kind, blocks), blocks);
            var expected = Same(data, blocks, random);
            Assert.NotNull(expected);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RefusesWhatTheReferenceRefuses(int kind)
    {
        // Cut anywhere, with bits turned, with zeros written over it (long codes), and random bytes.
        var random = new Random(100 + kind);
        int refused = 0;
        int taken = 0;
        for (int round = 0; round < 6000; round++)
        {
            int blocks = 1 << random.Next(0, 6);
            var data = Rdd36FrameWriter.ScannedCoefficients(Scanned(random, kind, blocks), blocks);
            switch (round % 4)
            {
                case 0:
                    data = data[..random.Next(data.Length + 1)];
                    break;
                case 1:
                    for (int i = random.Next(1, 4); i > 0; i--)
                    {
                        data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
                    }

                    break;
                case 2:
                    int start = random.Next(data.Length);
                    data.AsSpan(start, Math.Min(random.Next(1, 9), data.Length - start)).Clear();
                    break;
                default:
                    random.NextBytes(data);
                    break;
            }

            _ = Same(data, blocks, random) is null ? refused++ : taken++;
        }

        Assert.True(refused > 500 && taken > 500, $"{refused} refused, {taken} taken: the test should see both.");
    }

    private static int[] Scanned(Random random, int kind, int blocks)
    {
        var scanned = new int[blocks * 64];
        int dc = random.Next(-500, 501);
        for (int i = 0; i < scanned.Length; i++)
        {
            if (i < blocks)
            {
                dc += kind == 4 ? random.Next(-30000, 30001) : random.Next(-6, 7);
                scanned[i] = dc;
                continue;
            }

            scanned[i] = kind switch
            {
                0 => random.Next(i + 4) < blocks * 6 ? random.Next(-4, 5) : 0,
                1 => random.Next(40) == 0 ? random.Next(-20, 21) : 0,
                2 => random.Next(-4000, 4001),
                3 => random.Next(3) == 0 ? random.Next(-1 << random.Next(1, 17), 1 << random.Next(1, 17)) : 0,
                _ => 0,
            };
        }

        return scanned;
    }

    /// <summary>Asserts that both read the same or refuse the data with the same message; the blocks, or null if refused.</summary>
    private static short[]? Same(byte[] data, int blocks, Random random)
    {
        // Every place of a block its own scale, one that shows a coefficient put or scaled as another's.
        var scale = Enumerable.Range(0, 64).Select(i => (2 * i) + 1 + random.Next(3)).ToArray();
        var scan = random.Next(2) == 0 ? Rdd36Tables.ProgressiveScan : Rdd36Tables.InterlacedScan;
        var fast = Enumerable.Repeat((short)-1, blocks * 64).ToArray();
        var reference = new short[blocks * 64];
        string? refusal = null;
        try
        {
            Rdd36Coefficients.ReadReference(data, reference, blocks, scale, scan);
        }
        catch (InvalidDataException e)
        {
            refusal = e.Message;
        }

        if (refusal is null)
        {
            Rdd36Coefficients.Read(data, fast, blocks, scale, scan);
            Assert.True(reference.AsSpan().SequenceEqual(fast), $"{blocks} blocks of {data.Length} bytes read differently.");
            return reference;
        }

        try
        {
            Rdd36Coefficients.Read(data, fast, blocks, scale, scan);
        }
        catch (InvalidDataException e)
        {
            Assert.Equal(refusal, e.Message);
            return null;
        }

        Assert.Fail($"The reference refuses these {data.Length} bytes: {refusal}");
        return null;
    }
}
