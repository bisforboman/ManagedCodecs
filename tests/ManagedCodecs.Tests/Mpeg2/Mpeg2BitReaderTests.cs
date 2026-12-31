using ManagedCodecs.Mpeg2;

namespace ManagedCodecs.Tests.Mpeg2;

public class Mpeg2BitReaderTests
{
    [Fact]
    public void ReadsWhatABitByBitReaderReads()
    {
        var random = new Random(7);
        for (int round = 0; round < 500; round++)
        {
            var data = new byte[random.Next(0, 40)];
            random.NextBytes(data);
            var reader = new Mpeg2BitReader(data);
            int at = 0;
            while (at < (data.Length * 8) + 100)
            {
                int count = random.Next(1, 33);
                uint expected = 0;
                for (int i = 0; i < count; i++)
                {
                    int bit = at + i < data.Length * 8 ? (data[(at + i) >> 3] >> (7 - ((at + i) & 7))) & 1 : 0;
                    expected = (expected << 1) | (uint)bit;
                }

                Assert.Equal(expected, reader.Peek(count));
                int skip = random.Next(1, count + 1);
                reader.Skip(skip);
                at += skip;
                Assert.Equal(at > data.Length * 8, reader.PastEnd);
            }
        }
    }

    [Fact]
    public void EveryCoefficientCodeIsFoundByItsBits()
    {
        // Each code of Tables B.14 and B.15 with random bits after it, against the document's own text.
        var random = new Random(8);
        foreach (var (text, table) in new[] { (Mpeg2Codes.CoefficientsZero, Mpeg2CoefficientCodes.Zero), (Mpeg2Codes.CoefficientsOne, Mpeg2CoefficientCodes.One) })
        {
            string[] entries = text.Split(' ');
            Assert.Equal(111, entries.Length);
            foreach (string entry in entries)
            {
                string code = entry[..entry.IndexOf(':')];
                int[] value = entry[(code.Length + 1)..].Split(',').Select(int.Parse).ToArray();
                uint after = (uint)random.Next(1 << (16 - code.Length));
                uint found = table.Find((Convert.ToUInt32(code, 2) << (16 - code.Length)) | after);
                Assert.Equal((value[0], value[1], code.Length), ((int)(found >> 8) & 0xFF, (int)(found >> 16), (int)found & 0xFF));
            }
        }
    }
}
