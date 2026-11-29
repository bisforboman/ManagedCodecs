using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// CELT's tables (extracted by a script from RFC 6716's normative code) against the RFC's prose tables, typed here as the
/// RFC prints them.
/// </summary>
public class CeltTablesTests
{
    // RFC 6716 Table 55: the bins of each band at 2.5 ms (the other frame sizes are these times 2, 4 and 8).
    private static readonly int[] Table55 = [1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 6, 6, 8, 12, 18, 22];

    // RFC 6716 Table 57: by band (rows) and quality q 0 to 10 (columns), in 1/32 bit a bin.
    private static readonly int[][] Table57 =
    [
        [0, 90, 110, 118, 126, 134, 144, 152, 162, 172, 200],
        [0, 80, 100, 110, 119, 127, 137, 145, 155, 165, 200],
        [0, 75, 90, 103, 112, 120, 130, 138, 148, 158, 200],
        [0, 69, 84, 93, 104, 114, 124, 132, 142, 152, 200],
        [0, 63, 78, 86, 95, 103, 113, 123, 133, 143, 200],
        [0, 56, 71, 80, 89, 97, 107, 117, 127, 137, 200],
        [0, 49, 65, 75, 83, 91, 101, 111, 121, 131, 200],
        [0, 40, 58, 70, 78, 85, 95, 105, 115, 125, 200],
        [0, 34, 51, 65, 72, 78, 88, 98, 108, 118, 198],
        [0, 29, 45, 59, 66, 72, 82, 92, 102, 112, 193],
        [0, 20, 39, 53, 60, 66, 76, 86, 96, 106, 188],
        [0, 18, 32, 47, 54, 60, 70, 80, 90, 100, 183],
        [0, 10, 26, 40, 47, 54, 64, 74, 84, 94, 178],
        [0, 0, 20, 31, 39, 47, 57, 67, 77, 87, 173],
        [0, 0, 12, 23, 32, 41, 51, 61, 71, 81, 168],
        [0, 0, 0, 15, 25, 35, 45, 55, 65, 75, 163],
        [0, 0, 0, 4, 17, 29, 39, 49, 59, 69, 158],
        [0, 0, 0, 0, 12, 23, 33, 43, 53, 63, 153],
        [0, 0, 0, 0, 1, 16, 26, 36, 46, 56, 148],
        [0, 0, 0, 0, 0, 10, 15, 20, 30, 45, 129],
        [0, 0, 0, 0, 0, 1, 1, 1, 1, 20, 104],
    ];

    [Fact]
    public void BandEdgesAreTable55s()
    {
        var edges = CeltTables.BandEdges;
        Assert.Equal(Table55.Length + 1, edges.Length);
        for (int band = 0; band < Table55.Length; band++)
        {
            Assert.Equal(Table55[band], edges[band + 1] - edges[band]);
        }

        // Each 2.5 ms bin is 200 Hz wide: the last band ends at 20 kHz.
        Assert.Equal(20000, edges[^1] * 200);
    }

    [Fact]
    public void AllocationIsTable57s()
    {
        var allocation = CeltTables.Allocation;
        Assert.Equal(21, Table57.Length);
        for (int band = 0; band < 21; band++)
        {
            for (int q = 0; q < 11; q++)
            {
                Assert.Equal(Table57[band][q], allocation[(q * 21) + band]);
            }
        }
    }
}
