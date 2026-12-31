namespace ManagedCodecs.Containers;

/// <summary>
/// The four-character codes that QuickTime's sample entries and AVI's stream headers name MPEG-2 video by. Each is one that
/// ffprobe gives as mpeg2video for an MPEG-2 stream under it, in MOV and in AVI (the measured list and what it leaves out:
/// docs/decisions/2026-12-31-mpeg2-decoder.md).
/// </summary>
internal static class Mpeg2Names
{
    public static bool Contains(string fourCC) => fourCC.ToLowerInvariant() switch
    {
        // QuickTime's own, and its MPEG-2 in general.
        "m2v1" or "mp2v" or "mpg2" or "mpeg" or "mpgv" => true,

        // HDV, by size and rate.
        "hdv1" or "hdv2" or "hdv3" or "hdv4" or "hdv5" or "hdv6" or "hdv7" or "hdv8" or "hdv9" or "hdva" => true,

        // XDCAM EX and HD, by size and rate; then XDCAM HD422 (xd5x) and the older names.
        "xdv1" or "xdv2" or "xdv3" or "xdv4" or "xdv5" or "xdv6" or "xdv7" or "xdv8" or "xdv9" or "xdva" or "xdvb" or "xdvc"
            or "xdvd" or "xdve" or "xdvf" => true,
        "xd51" or "xd54" or "xd55" or "xd59" or "xd5a" or "xd5b" or "xd5c" or "xd5d" or "xd5e" or "xd5f" or "xdhd" or "xdh2" => true,

        // D-10 (IMX) at 30, 40 and 50 Mbit/s, 525 lines (n) and 625 (p).
        "mx3n" or "mx3p" or "mx4n" or "mx4p" or "mx5n" or "mx5p" => true,

        // Avid's, and what capture cards and editors have written in AVI.
        "avmp" or "bw10" or "dvr " or "em2v" or "lmp2" or "m701" or "m704" or "mmes" or "pim2" or "slif" or "vcr2" or "xmpg" => true,
        "\u0002\0\0\u0010" => true,
        _ => false,
    };
}
