namespace ManagedCodecs.Tests.Mpeg2;

/// <summary>Takes MPEG-2 packets apart, and writes small streams by hand.</summary>
internal static class Mpeg2Pictures
{
    /// <summary>The packet's pictures, each with the headers before it, in packets of their own.</summary>
    public static List<Packet> Split(Packet packet)
    {
        var data = packet.Data;
        var starts = new List<int>();
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data.Span[i] == 0 && data.Span[i + 1] == 0 && data.Span[i + 2] == 1 && data.Span[i + 3] == 0)
            {
                starts.Add(i);
            }
        }

        var parts = new List<Packet>();
        for (int i = 0; i < Math.Max(starts.Count, 1); i++)
        {
            int start = i == 0 ? 0 : starts[i];
            int end = i + 1 < starts.Count ? starts[i + 1] : data.Length;
            parts.Add(packet with { Data = data[start..end] });
        }

        return parts;
    }

    /// <summary>A unit: its start code, and the bits written as "value:count" pairs or plain codes, zeros to the whole byte.</summary>
    public static byte[] Unit(byte code, string bits)
    {
        var text = new System.Text.StringBuilder();
        foreach (string part in bits.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = part.IndexOf(':');
            if (colon < 0)
            {
                text.Append(part);
                continue;
            }

            int value = int.Parse(part[..colon], System.Globalization.CultureInfo.InvariantCulture);
            int count = int.Parse(part[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            for (int i = count - 1; i >= 0; i--)
            {
                text.Append(((value >> i) & 1) != 0 ? '1' : '0');
            }
        }

        while (text.Length % 8 != 0)
        {
            text.Append('0');
        }

        byte[] unit = [0, 0, 1, code, .. Enumerable.Range(0, text.Length / 8).Select(i => Convert.ToByte(text.ToString(i * 8, 8), 2))];
        return unit;
    }

    /// <summary>A sequence header and extension: 4:2:0, the default matrices.</summary>
    public static byte[] Sequence(int width, int height, bool progressive = true, bool lowDelay = false, int chromaFormat = 1) =>
    [
        .. Unit(0xB3, $"{width}:12 {height}:12 1:4 3:4 1:18 1 1:10 0 0 0"),
        .. Unit(0xB5, $"1:4 68:8 {(progressive ? 1 : 0)} {chromaFormat}:2 0:2 0:2 0:12 1 0:8 {(lowDelay ? 1 : 0)} 0:7"),
    ];

    /// <summary>A group of pictures header.</summary>
    public static byte[] Group(bool closed) => Unit(0xB8, $"4096:25 {(closed ? 1 : 0)} 0");

    /// <summary>A picture's header and coding extension: type 1 for I, 2 for P, 3 for B; structure 3 for a frame, 1 and 2 for the fields.</summary>
    public static byte[] Picture(int type, int reference = 0, int structure = 3)
    {
        int forward = type == 1 ? 15 : 1;
        int backward = type == 3 ? 1 : 15;
        int frame = structure == 3 ? 1 : 0;
        return
        [
            .. Unit(0x00, $"{reference}:10 {type}:3 0:16 {(type > 1 ? "0111" : "")} {(type > 2 ? "0111" : "")} 0"),
            .. Unit(0xB5, $"8:4 {forward}:4 {forward}:4 {backward}:4 {backward}:4 0:2 {structure}:2 0 {frame} 0 0 0 0 0 0 {frame} 0"),
        ];
    }

    /// <summary>
    /// A slice of intra macroblocks whose samples are all <paramref name="value"/> from its left edge on: the first
    /// macroblock's DC differences from 128, then none.
    /// </summary>
    public static byte[] FlatSlice(int row, int columns, int value, int type = 1)
    {
        string intra = type switch { 1 => "1", 2 => "00011", _ => "00011" };
        int delta = value - 128;
        string Dc(string[] sizes)
        {
            int size = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(delta));
            return $"{sizes[size]} {(size == 0 ? "" : $"{(delta > 0 ? delta : delta + (1 << size) - 1)}:{size}")} 10";
        }

        string[] luma = ["100", "00", "01", "101", "110", "1110", "11110", "111110", "1111110"];
        string[] chroma = ["00", "01", "10", "110", "1110", "11110", "111110", "1111110", "11111110"];
        string first = $"1 {intra} {Dc(luma)} 10010 10010 10010 {Dc(chroma)} {Dc(chroma)}";
        string others = string.Concat(Enumerable.Repeat($" 1 {intra} 10010 10010 10010 10010 0010 0010", columns - 1));
        return Unit((byte)(row + 1), $"2:5 0 {first}{others}");
    }

    /// <summary>A slice of a P or B picture that repeats a reference: zero vectors, no coefficients. <paramref name="type"/> 2 for P, 3 for B (forward), 4 for B from both.</summary>
    public static byte[] CopySlice(int row, int columns, int type = 2)
    {
        string macroblock = type switch { 2 => "001 1 1", 3 => "0010 1 1", _ => "10 1 1 1 1" };
        return Unit((byte)(row + 1), $"2:5 0{string.Concat(Enumerable.Repeat($" 1 {macroblock}", columns))}");
    }

    public static Packet Packet(long pts, params byte[][] units) => new(0, pts, units.SelectMany(u => u).ToArray(), true, pts, pts, 1);
}
