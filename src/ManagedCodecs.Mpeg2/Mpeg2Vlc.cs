using System.Runtime.CompilerServices;

namespace ManagedCodecs.Mpeg2;

/// <summary>What a macroblock's type says of it (ITU-T H.262, Tables B.2 to B.4).</summary>
[Flags]
internal enum Mpeg2MacroblockType
{
    None = 0,
    Quant = 1,
    Forward = 2,
    Backward = 4,
    Pattern = 8,
    Intra = 16,
}

/// <summary>A table of variable length codes: the value and length of the code that a number of bits start with.</summary>
internal sealed class Mpeg2Vlc
{
    // By the next _width bits: the value in the high bits, the code's length in the low 8; 0 where no code starts so.
    private readonly short[] _table;
    private readonly int _width;

    private Mpeg2Vlc(string codes, int width)
    {
        _width = width;
        _table = new short[1 << width];
        foreach (string entry in codes.Split(' '))
        {
            int colon = entry.IndexOf(':');
            int code = Convert.ToInt32(entry[..colon], 2);
            int value = int.Parse(entry[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            _table.AsSpan(code << (width - colon), 1 << (width - colon)).Fill((short)((value << 8) | colon));
        }
    }

    public static Mpeg2Vlc AddressIncrement { get; } = new(Mpeg2Codes.AddressIncrement, 11);

    public static Mpeg2Vlc CodedBlockPattern { get; } = new(Mpeg2Codes.CodedBlockPattern, 9);

    public static Mpeg2Vlc MotionMagnitude { get; } = new(Mpeg2Codes.MotionMagnitude, 10);

    public static Mpeg2Vlc DcSizeLuma { get; } = new(Mpeg2Codes.DcSizeLuma, 9);

    public static Mpeg2Vlc DcSizeChroma { get; } = new(Mpeg2Codes.DcSizeChroma, 10);

    public static Mpeg2Vlc TypeI { get; } = new(Mpeg2Codes.TypeI, 2);

    public static Mpeg2Vlc TypeP { get; } = new(Mpeg2Codes.TypeP, 6);

    public static Mpeg2Vlc TypeB { get; } = new(Mpeg2Codes.TypeB, 6);

    /// <exception cref="InvalidDataException">No code starts with the next bits.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Read(ref Mpeg2BitReader reader)
    {
        int entry = _table[(int)reader.Peek(_width)];
        if (entry == 0)
        {
            ThrowNoCode();
        }

        reader.Skip(entry & 0xFF);
        return entry >> 8;
    }

    private static void ThrowNoCode() => throw new InvalidDataException("MPEG-2: a macroblock has a code that is none of its table's.");
}

/// <summary>
/// The codes of the coefficients (Tables B.14 and B.15): run, level and the codes' length, with the end of the block and
/// the escape code among them.
/// </summary>
internal sealed class Mpeg2CoefficientCodes
{
    /// <summary>The level of the end of the block's entry; the escape code's is one more.</summary>
    public const int EndOfBlock = 0xFFFE;

    /// <summary>The escape code's level.</summary>
    public const int Escape = 0xFFFF;

    // Codes are up to 16 bits; those longer than 12 start with eight zeros, so two small tables hold them all: by the
    // first 12 bits, or after eight zeros by the next eight. An entry: level << 16 | run << 8 | length; 0 for no code.
    private readonly uint[] _short = new uint[1 << 12];
    private readonly uint[] _long = new uint[1 << 8];

    private Mpeg2CoefficientCodes(string codes, string endOfBlock)
    {
        foreach (string entry in codes.Split(' '))
        {
            int colon = entry.IndexOf(':');
            int comma = entry.IndexOf(',');
            uint run = uint.Parse(entry[(colon + 1)..comma], System.Globalization.CultureInfo.InvariantCulture);
            uint level = uint.Parse(entry[(comma + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            Add(entry[..colon], run, level);
        }

        Add(endOfBlock, 0, EndOfBlock);
        Add("000001", 0, Escape);
    }

    /// <summary>Table B.14; a non-intra block's first coefficient has a code of its own beside it (7.2.2.2).</summary>
    public static Mpeg2CoefficientCodes Zero { get; } = new(Mpeg2Codes.CoefficientsZero, "10");

    /// <summary>Table B.15, intra blocks' where intra_vlc_format says so.</summary>
    public static Mpeg2CoefficientCodes One { get; } = new(Mpeg2Codes.CoefficientsOne, "0110");

    /// <summary>The entry of the code that <paramref name="bits"/>, the next 16, start with: level &lt;&lt; 16 | run &lt;&lt; 8 | length, or 0 for none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Find(uint bits) => bits >= 0x100 ? _short[(int)(bits >> 4)] : _long[(int)bits];

    private void Add(string code, uint run, uint level)
    {
        uint entry = (level << 16) | (run << 8) | (uint)code.Length;
        int first = Convert.ToInt32(code, 2) << (16 - code.Length);
        if (first >= 0x100)
        {
            _short.AsSpan(first >> 4, 1 << (12 - code.Length)).Fill(entry);
        }
        else
        {
            _long.AsSpan(first, 1 << (16 - code.Length)).Fill(entry);
        }
    }
}
