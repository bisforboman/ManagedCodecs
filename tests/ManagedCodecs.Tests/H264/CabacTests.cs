using ManagedCodecs.H264;

namespace ManagedCodecs.Tests.H264;

/// <summary>
/// The CABAC decoding engine against an encoder written from H.264 clause 9.3.4: random bins
/// through random contexts, bypass and terminate bins must come back exactly, and after a
/// terminate bin of 1 the reader must stand where the encoder's flush ended (what I_PCM needs).
/// </summary>
public class CabacTests
{
    // The engine's transitions are constant data; derived here from Table 9-45 and 9.3.3.2.1.1: a context is
    // pStateIdx in bits 0-5 and valMPS in bit 6, an LPS at state 0 switches valMPS.
    [Fact]
    public void Transitions_MatchTable9_45()
    {
        for (int c = 0; c < 128; c++)
        {
            int state = c & 63;
            int valMps = c & 64;
            Assert.Equal(valMps | CabacTables.TransIdxMps[state], Cabac.MpsNext[c]);
            Assert.Equal((state == 0 ? valMps ^ 64 : valMps) | CabacTables.TransIdxLps[state], Cabac.LpsNext[c]);
        }

        Assert.Equal(128, Cabac.MpsNext.Length);
        Assert.Equal(128, Cabac.LpsNext.Length);
    }

    [Fact]
    public void Decoder_ReproducesEncodedBins()
    {
        var random = new Random(5);
        for (int trial = 0; trial < 300; trial++)
        {
            int table = random.Next(4);
            int qp = random.Next(52);
            var bins = new List<(int Kind, int Ctx, int Bin)>();
            int count = random.Next(1, 3000);
            for (int i = 0; i < count; i++)
            {
                int kind = random.Next(10) switch { < 7 => 0, < 9 => 1, _ => 2 }; // decision, bypass, terminate 0
                int ctx = random.Next(CabacTables.ContextCount);

                // Skewed bins, so contexts move toward their extreme states too.
                int bin = random.Next(100) < (ctx % 3 == 0 ? 95 : 50) ? 1 : 0;
                bins.Add((kind, ctx, kind == 2 ? 0 : bin));
            }

            var encoder = new CabacEncoder(table, qp);
            foreach (var (kind, ctx, bin) in bins)
            {
                switch (kind)
                {
                    case 0: encoder.Decision(ctx, bin); break;
                    case 1: encoder.Bypass(bin); break;
                    default: encoder.Terminate(0); break;
                }
            }

            encoder.Terminate(1);
            byte[] data = encoder.Writer.ToBytes();
            int bitCount = encoder.Writer.Count;

            var buffer = new byte[data.Length + 8];
            data.CopyTo(buffer, 0);
            var reader = new BitReader(buffer, data.Length);
            var decoder = new Cabac();
            decoder.InitContexts(table, qp);
            decoder.InitEngine(reader);
            for (int i = 0; i < bins.Count; i++)
            {
                var (kind, ctx, bin) = bins[i];
                int decoded = kind switch { 0 => decoder.Decision(ctx), 1 => decoder.Bypass(), _ => decoder.Terminate() };
                Assert.True(decoded == bin, $"Trial {trial}, bin {i} (kind {kind}): {decoded} instead of {bin}.");
            }

            Assert.Equal(1, decoder.Terminate());
            Assert.Equal(bitCount, reader.Position);
        }
    }

    // ResidualBlock keeps the engine in locals and takes the signs without branches: random blocks, sparse to dense and
    // with levels past the UEG0 prefix, written bin by bin as 7.3.5.3.3 and 9.3.2.3 order them.
    [Fact]
    public void ResidualBlock_ReproducesEncodedLevels()
    {
        const int SignificantBase = 134;
        const int LastBase = 195;
        const int AbsBase = 247;
        const int Blocks = 200;
        byte[] inc = [.. Enumerable.Range(0, 15).Select(i => (byte)i)];
        byte[] scan = [.. Enumerable.Range(0, 16).Select(i => (byte)(15 - i))];
        var random = new Random(6);
        for (int trial = 0; trial < 60; trial++)
        {
            int table = random.Next(4);
            int qp = random.Next(52);
            int density = random.Next(5, 100);
            int largest = random.Next(3) switch { 0 => 2, 1 => 20, _ => 3000 };
            var encoder = new CabacEncoder(table, qp);
            var blocks = new int[Blocks][];
            for (int b = 0; b < Blocks; b++)
            {
                var levels = blocks[b] = new int[16];
                for (int i = 0; i < 16; i++)
                {
                    levels[i] = random.Next(100) < density ? random.Next(1, largest + 1) * (random.Next(2) == 0 ? 1 : -1) : 0;
                }

                if (Array.TrueForAll(levels, l => l == 0))
                {
                    levels[random.Next(16)] = -1;
                }

                WriteBlock(encoder, levels);
            }

            encoder.Terminate(1);
            byte[] data = encoder.Writer.ToBytes();
            var buffer = new byte[data.Length + 8];
            data.CopyTo(buffer, 0);
            var decoder = new Cabac();
            decoder.InitContexts(table, qp);
            decoder.InitEngine(new BitReader(buffer, data.Length));
            for (int b = 0; b < Blocks; b++)
            {
                var block = new int[16];
                int count = decoder.ResidualBlock(-1, SignificantBase, LastBase, inc, inc, AbsBase, 4, 16, block, scan);
                Assert.Equal(blocks[b].Count(l => l != 0), count);
                Assert.Equal(blocks[b], scan.Select(at => block[at]));
            }

            Assert.Equal(1, decoder.Terminate());
        }

        static void WriteBlock(CabacEncoder encoder, int[] levels)
        {
            int lastAt = Array.FindLastIndex(levels, l => l != 0);
            for (int i = 0; i < 15 && i <= lastAt; i++)
            {
                encoder.Decision(SignificantBase + i, levels[i] != 0 ? 1 : 0);
                if (levels[i] != 0)
                {
                    encoder.Decision(LastBase + i, i == lastAt ? 1 : 0);
                }
            }

            int equal1 = 0;
            int greater1 = 0;
            for (int i = lastAt; i >= 0; i--)
            {
                if (levels[i] == 0)
                {
                    continue;
                }

                int rest = Math.Abs(levels[i]) - 1;
                encoder.Decision(AbsBase + (greater1 != 0 ? 0 : Math.Min(4, 1 + equal1)), rest > 0 ? 1 : 0);
                if (rest > 0)
                {
                    int ctx = AbsBase + 5 + Math.Min(4, greater1);
                    for (int bin = 1; bin < 14 && bin <= rest; bin++)
                    {
                        encoder.Decision(ctx, bin < rest ? 1 : 0);
                    }

                    if (rest >= 14)
                    {
                        WriteSuffix(encoder, rest - 14);
                    }

                    greater1++;
                }
                else
                {
                    equal1++;
                }

                encoder.Bypass(levels[i] < 0 ? 1 : 0);
            }
        }

        static void WriteSuffix(CabacEncoder encoder, int suffix)
        {
            int k = 0;
            for (; suffix >= 1 << k; k++)
            {
                encoder.Bypass(1);
                suffix -= 1 << k;
            }

            encoder.Bypass(0);
            while (k-- > 0)
            {
                encoder.Bypass((suffix >> k) & 1);
            }
        }
    }
}
