namespace ManagedCodecs.Mpeg2;

/// <summary>ITU-T H.262's scans, default quantiser matrices and quantiser scales.</summary>
internal static class Mpeg2Tables
{
    // Figures 7-2 and 7-3 as printed: the coefficient's place in the scan, by row and column.
    private static readonly byte[] PrintedZigzag =
    [
        0, 1, 5, 6, 14, 15, 27, 28,
        2, 4, 7, 13, 16, 26, 29, 42,
        3, 8, 12, 17, 25, 30, 41, 43,
        9, 11, 18, 24, 31, 40, 44, 53,
        10, 19, 23, 32, 39, 45, 52, 54,
        20, 22, 33, 38, 46, 51, 55, 60,
        21, 34, 37, 47, 50, 56, 59, 61,
        35, 36, 48, 49, 57, 58, 62, 63,
    ];

    private static readonly byte[] PrintedAlternate =
    [
        0, 4, 6, 20, 22, 36, 38, 52,
        1, 5, 7, 21, 23, 37, 39, 53,
        2, 8, 19, 24, 34, 40, 50, 54,
        3, 9, 18, 25, 35, 41, 51, 55,
        10, 17, 26, 30, 42, 46, 56, 60,
        11, 16, 27, 31, 43, 47, 57, 61,
        12, 15, 28, 32, 44, 48, 58, 62,
        13, 14, 29, 33, 45, 49, 59, 63,
    ];

    /// <summary>The place in the block (row * 8 + column) of each coefficient of the zigzag scan (alternate_scan 0), and of a downloaded matrix.</summary>
    public static byte[] Zigzag { get; } = Inverse(PrintedZigzag);

    /// <summary>The same for alternate_scan 1.</summary>
    public static byte[] Alternate { get; } = Inverse(PrintedAlternate);

    /// <summary>The default matrix for intra blocks (6.3.11).</summary>
    public static ReadOnlySpan<byte> DefaultIntraMatrix =>
    [
        8, 16, 19, 22, 26, 27, 29, 34,
        16, 16, 22, 24, 27, 29, 34, 37,
        19, 22, 26, 27, 29, 34, 34, 38,
        22, 22, 26, 27, 29, 34, 37, 40,
        22, 26, 27, 29, 32, 35, 40, 48,
        26, 27, 29, 32, 35, 40, 48, 58,
        26, 27, 29, 34, 38, 46, 56, 69,
        27, 29, 35, 38, 46, 56, 69, 83,
    ];

    /// <summary>quantiser_scale by quantiser_scale_code where q_scale_type is 1 (Table 7-6); where it is 0 the scale is twice the code.</summary>
    public static ReadOnlySpan<byte> NonLinearScale =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 14, 16, 18, 20, 22,
        24, 28, 32, 36, 40, 44, 48, 52, 56, 64, 72, 80, 88, 96, 104, 112,
    ];

    private static byte[] Inverse(byte[] printed)
    {
        var scan = new byte[64];
        for (int i = 0; i < 64; i++)
        {
            scan[printed[i]] = (byte)i;
        }

        return scan;
    }
}
