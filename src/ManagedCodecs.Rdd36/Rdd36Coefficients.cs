using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ManagedCodecs.Rdd36;

/// <summary>
/// scanned_coefficients() (RDD 36, 5.3.2 and 7.1.1) of one component of a slice: the codes read, each coefficient put at
/// its place in its block (inverse slice and block scanning, 7.2) and multiplied by its quantization weight and the
/// slice's scale (7.3, without the division by 8, which the inverse transforms' scaling has).
/// </summary>
/// <remarks>
/// <see cref="ReadReference"/> follows the document a code at a time. <see cref="Read"/> gives the same blocks, or the same
/// exception, faster: the bulk of the AC coefficients are read a run, a level and a sign at a time from one 64-bit
/// window, the codes looked up in tables that give the next code's codebook too; the data's last bytes, where the
/// data's end and damage matter, are left to the reference's loop.
/// </remarks>
internal static class Rdd36Coefficients
{
    // The tables take a codeword's first bits. An entry is the codeword's length, the codebook its symbol makes the next
    // one of its kind (as an offset into the table) and the symbol; 0 if the codeword is longer than the index.
    // The symbol has 5 bits: 8-bit codewords of these codebooks (order 2 at most) give 27 at most.
    private const int IndexBits = 8;
    private const int LengthMask = 0xF;
    private const int NextMask = 0x700;
    private const int SymbolShift = 11;

    // The fast loop stops this far from the data's end: a window's 8 bytes lie inside the data from any bit before
    // that, and endOfData() cannot be true (it takes 31 bits or fewer).
    private const int TailBits = 72;

    // Two codewords of this and a sign bit fit in the 57 bits a window has at least.
    private const int MaxCodeBits = 28;

    private static readonly Rdd36Codebook FirstDc = Rdd36Codebook.ExpGolomb(5);
    private static readonly CodeTable Runs = new(Rdd36Tables.Run);
    private static readonly CodeTable Levels = new(Rdd36Tables.Level);

    /// <summary>
    /// Reads the <paramref name="blockCount"/> (a power of two) blocks <paramref name="data"/> codes into
    /// <paramref name="blocks"/>, 64 coefficients each, which are cleared first.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is damaged.</exception>
    public static void Read(ReadOnlySpan<byte> data, Span<short> blocks, int blockCount, ReadOnlySpan<int> scale, ReadOnlySpan<byte> scan)
    {
        blocks = blocks[..(blockCount * 64)];
        blocks.Clear();
        var reader = new Rdd36BitReader(data);
        ReadDcFast(data, ref reader, blocks, blockCount, scale[0]);
        var state = new AcState(blockCount);
        ReadAcFast(data, ref reader, ref state, blocks, scale[..64], scan[..64]);
        ReadAc(ref reader, ref state, blocks, scale, scan);
    }

    /// <summary>The same by the document's syntax alone, what <see cref="Read"/> is tested against.</summary>
    /// <exception cref="InvalidDataException">The data is damaged.</exception>
    public static void ReadReference(ReadOnlySpan<byte> data, Span<short> blocks, int blockCount, ReadOnlySpan<int> scale, ReadOnlySpan<byte> scan)
    {
        blocks = blocks[..(blockCount * 64)];
        blocks.Clear();
        var reader = new Rdd36BitReader(data);
        ReadDc(ref reader, blocks, blockCount, scale[0]);
        var state = new AcState(blockCount);
        ReadAc(ref reader, ref state, blocks, scale, scan);
    }

    /// <summary>
    /// The DC coefficients: the first by an exponential-Golomb code of order 5, the others as differences, each by the
    /// codebook the previous difference's size picks, and negated where the previous difference was negative.
    /// </summary>
    private static void ReadDc(ref Rdd36BitReader reader, Span<short> blocks, int blockCount, int scale)
    {
        int dc = Rdd36BitReader.ToSigned(reader.ReadCode(FirstDc));
        blocks[0] = Dequantize(dc, scale);
        ReadDcDifferences(ref reader, blocks, 1, dc, 3, scale);
    }

    /// <summary>The DC coefficients from block <paramref name="block"/> on, after <paramref name="dc"/> and the difference that gave it.</summary>
    private static void ReadDcDifferences(ref Rdd36BitReader reader, Span<short> blocks, int block, int dc, int previousDifference, int scale)
    {
        for (int at = block * 64; at < blocks.Length; at += 64)
        {
            int difference = Rdd36BitReader.ToSigned(reader.ReadCode(Rdd36Tables.DcDifference[Math.Min(Math.Abs(previousDifference), 3)]));
            if (previousDifference < 0)
            {
                difference = -difference;
            }

            dc = unchecked(dc + difference);
            blocks[at] = Dequantize(dc, scale);
            previousDifference = difference;
        }
    }

    /// <summary><see cref="ReadDc"/> from windows until the data's last <see cref="TailBits"/>.</summary>
    private static void ReadDcFast(ReadOnlySpan<byte> data, ref Rdd36BitReader reader, Span<short> blocks, int blockCount, int scale)
    {
        ref byte bytes = ref MemoryMarshal.GetReference(data);
        long limit = ((long)data.Length * 8) - TailBits;
        long bit = 0;
        int block = 0;
        int dc = 0;
        int previousDifference = 3;
        ReadOnlySpan<Rdd36Codebook> codebooks = Rdd36Tables.DcDifference;
        for (; block < blockCount && bit <= limit; block++)
        {
            int size = Math.Min(Math.Abs(previousDifference), 3);
            int symbol = ReadFromWindow(Window(ref bytes, bit), block == 0 ? FirstDc : codebooks[size], out int length);
            if (length == 0)
            {
                break;
            }

            bit += length;

            // ToSigned without its branch, and the sign turned with the previous difference's.
            int turn = -(symbol & 1) ^ (previousDifference >> 31);
            int difference = (((symbol + 1) >> 1) ^ turn) - turn;
            dc = unchecked(dc + difference);
            blocks[block * 64] = Dequantize(dc, scale);
            previousDifference = block == 0 ? 3 : difference;
        }

        if (block == 0)
        {
            ReadDc(ref reader, blocks, blockCount, scale);
            return;
        }

        reader.Position = bit;
        ReadDcDifferences(ref reader, blocks, block, dc, previousDifference, scale);
    }

    /// <summary>
    /// The AC coefficients from <paramref name="state"/> to the end of the data: runs of zeros and levels, through all
    /// blocks' coefficients of one frequency before the next frequency's.
    /// </summary>
    private static void ReadAc(ref Rdd36BitReader reader, ref AcState state, Span<short> blocks, ReadOnlySpan<int> scale, ReadOnlySpan<byte> scan)
    {
        while (!reader.EndOfData)
        {
            ReadCoefficient(ref reader, ref state, blocks, scale, scan);
        }
    }

    private static void ReadCoefficient(ref Rdd36BitReader reader, ref AcState state, Span<short> blocks, ReadOnlySpan<int> scale, ReadOnlySpan<byte> scan)
    {
        int run = reader.ReadCode(Rdd36Tables.Run[Math.Min(state.PreviousRun, 15)]);
        int levelSymbol = reader.ReadCode(Rdd36Tables.Level[Math.Min(state.PreviousLevel, 8)]);
        int sign = reader.ReadBit();
        int position = state.Position + run;
        if ((uint)position >= (uint)blocks.Length)
        {
            ThrowPastEnd();
        }

        // The scanned array's index is blockCount * frequency + block, blockCount a power of two.
        int place = scan[position >> state.Log2Blocks];
        int level = levelSymbol + 1;
        blocks[((position & state.BlockMask) * 64) + place] = Dequantize(sign != 0 ? -level : level, scale[place]);
        state.Position = position + 1;
        state.PreviousRun = run;
        state.PreviousLevel = levelSymbol;
    }

    /// <summary><see cref="ReadAc"/>'s loop until the data's last <see cref="TailBits"/>.</summary>
    private static void ReadAcFast(ReadOnlySpan<byte> data, ref Rdd36BitReader reader, ref AcState state, Span<short> blocks, ReadOnlySpan<int> scale, ReadOnlySpan<byte> scan)
    {
        // In bounds without checks: the window by the loop's condition; the tables, 8 codebooks' worth of entries each, by
        // 3 bits of codebook and 8 of index; scan and scale (64 each, the caller's slices) and blocks by the check of position,
        // scan's values being places in a block.
        ref byte bytes = ref MemoryMarshal.GetReference(data);
        ref ushort runs = ref MemoryMarshal.GetArrayDataReference(Runs.Entries);
        ref ushort levels = ref MemoryMarshal.GetArrayDataReference(Levels.Entries);
        ref short coefficients = ref MemoryMarshal.GetReference(blocks);
        ref int scales = ref MemoryMarshal.GetReference(scale);
        ref byte places = ref MemoryMarshal.GetReference(scan);
        long limit = ((long)data.Length * 8) - TailBits;
        long bit = reader.Position;
        int position = state.Position;
        int count = blocks.Length;
        int log2Blocks = state.Log2Blocks;
        int blockMask = state.BlockMask;
        nint runBook = Runs.Offset(state.PreviousRun);
        nint levelBook = Levels.Offset(state.PreviousLevel);
        while (bit <= limit)
        {
            ulong window = Window(ref bytes, bit);
            uint run = Unsafe.Add(ref runs, runBook + (nint)(window >> (64 - IndexBits)));
            ulong rest = window << (int)(run & LengthMask);
            uint level = Unsafe.Add(ref levels, levelBook + (nint)(rest >> (64 - IndexBits)));
            int runSymbol = (int)(run >> SymbolShift);
            int levelSymbol = (int)(level >> SymbolShift);
            int bits = (int)((run & LengthMask) + (level & LengthMask)) + 1;
            if (run == 0 || level == 0)
            {
                // A codeword longer than the tables' index: both by the codebooks' rules, from the same window.
                runSymbol = ReadFromWindow(window, Rdd36Tables.Run[Runs.SymbolOf(runBook)], out int runBits);
                rest = window << runBits;
                levelSymbol = ReadFromWindow(rest, Rdd36Tables.Level[Levels.SymbolOf(levelBook)], out int levelBits);
                if (runBits == 0 || levelBits == 0)
                {
                    // Longer than any picture's: this coefficient and the rest the reference's way, which may refuse it.
                    break;
                }

                rest <<= levelBits;
                bits = runBits + levelBits + 1;
                runBook = Runs.Offset(runSymbol);
                levelBook = Levels.Offset(levelSymbol);
            }
            else
            {
                rest <<= (int)(level & LengthMask);
                runBook = (nint)(run & NextMask);
                levelBook = (nint)(level & NextMask);
            }

            bit += bits;
            position += runSymbol;
            if ((uint)position >= (uint)count)
            {
                ThrowPastEnd();
            }

            int sign = (int)((long)rest >> 63);
            int value = levelSymbol + 1;
            nint place = Unsafe.Add(ref places, (nint)(uint)(position >> log2Blocks));
            Unsafe.Add(ref coefficients, (nint)(uint)((position & blockMask) * 64) + place) = Dequantize((value ^ sign) - sign, Unsafe.Add(ref scales, place));
            position++;
        }

        reader.Position = bit;
        state.Position = position;
        state.PreviousRun = Runs.SymbolOf(runBook);
        state.PreviousLevel = Levels.SymbolOf(levelBook);
    }

    /// <summary>The bits from <paramref name="bit"/> on, 57 of them or more, most significant first: 8 bytes of the data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Window(ref byte bytes, long bit)
    {
        ulong window = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref bytes, (nint)(bit >> 3)));
        return (BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(window) : window) << (int)(bit & 7);
    }

    /// <summary>
    /// <see cref="Rdd36BitReader.ReadCode"/> from a window's first bits, for a codeword of up to
    /// <see cref="MaxCodeBits"/>; a longer one gives a length of 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadFromWindow(ulong window, Rdd36Codebook codebook, out int length)
    {
        int level = BitOperations.LeadingZeroCount(window);
        int skipped = codebook.LastRiceQ + 1;
        if (level < skipped)
        {
            // The one bit and the remainder, less the one bit's value.
            int rice = codebook.RiceOrder;
            length = level + 1 + rice;
            return ((level - 1) << rice) + (int)((window << level) >> (63 - rice));
        }

        int suffixBits = level - skipped + codebook.ExpOrder;
        length = level + suffixBits + 1;
        if (length > MaxCodeBits)
        {
            length = 0;
            return 0;
        }

        return (int)((window << level) >> (63 - suffixBits)) - (1 << codebook.ExpOrder) + (skipped << codebook.RiceOrder);
    }

    // A coefficient as the inverse transform takes it: 16 bits, wrapping beyond (no picture's coefficients do).
    private static short Dequantize(int level, int scale) => unchecked((short)(level * scale));

    private static void ThrowPastEnd() => throw new InvalidDataException("A run of zero coefficients goes past the slice's last coefficient.");

    /// <summary>Where the AC coefficients' reading has got to.</summary>
    private struct AcState
    {
        public AcState(int blockCount)
        {
            Log2Blocks = BitOperations.Log2((uint)blockCount);
            BlockMask = blockCount - 1;
            Position = blockCount;
            PreviousRun = 4;
            PreviousLevel = 1;
        }

        public int Log2Blocks { get; }

        public int BlockMask { get; }

        /// <summary>The next coefficient's index in the scanned array.</summary>
        public int Position { get; set; }

        public int PreviousRun { get; set; }

        /// <summary>The previous abs_level_minus_1.</summary>
        public int PreviousLevel { get; set; }
    }

    /// <summary>The codes of one kind (runs, or levels) by their first <see cref="IndexBits"/> bits, a table a codebook.</summary>
    private sealed class CodeTable
    {
        // A symbol that has each codebook follow it, and each symbol's codebook as an offset (the last for all after it).
        private readonly int[] _symbolOf = new int[8];
        private readonly int[] _offsets;

        /// <param name="codebooks">The codebook of a code by the symbol before it, the last for all symbols from there on.</param>
        public CodeTable(Rdd36Codebook[] codebooks)
        {
            var distinct = codebooks.Distinct().ToArray();
            _offsets = [.. codebooks.Select(book => Array.IndexOf(distinct, book) << IndexBits)];
            for (int symbol = codebooks.Length - 1; symbol >= 0; symbol--)
            {
                _symbolOf[_offsets[symbol] >> IndexBits] = symbol;
            }

            Span<byte> code = stackalloc byte[8];
            for (int book = 0; book < distinct.Length; book++)
            {
                for (int index = 0; index < 1 << IndexBits; index++)
                {
                    // A one bit after the index: a codeword that needs more than the index's bits ends after it.
                    BinaryPrimitives.WriteUInt64BigEndian(code, ((ulong)index << (64 - IndexBits)) | (1UL << (63 - IndexBits)));
                    var reader = new Rdd36BitReader(code);
                    int symbol = reader.ReadCode(distinct[book]);
                    if (reader.Position <= IndexBits)
                    {
                        Entries[(book << IndexBits) + index] = (ushort)((symbol << SymbolShift) | Offset(symbol) | (int)reader.Position);
                    }
                }
            }
        }

        /// <summary>Eight codebooks' entries, those there aren't left 0.</summary>
        public ushort[] Entries { get; } = new ushort[8 << IndexBits];

        /// <summary>The offset in <see cref="Entries"/> of the codebook that follows <paramref name="symbol"/>.</summary>
        public int Offset(int symbol) => _offsets[Math.Min(symbol, _offsets.Length - 1)];

        /// <summary>A symbol the codebook at <paramref name="offset"/> follows.</summary>
        public int SymbolOf(nint offset) => _symbolOf[(int)offset >> IndexBits];
    }
}
