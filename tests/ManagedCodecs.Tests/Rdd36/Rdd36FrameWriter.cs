using System.Buffers.Binary;
using ManagedCodecs.Rdd36;

namespace ManagedCodecs.Tests.Rdd36;

/// <summary>
/// Writes SMPTE RDD 36 frames for the tests, from the syntax tables of RDD 36:2022 (5.1 to 5.3) and the encoding side
/// of 7.1.1, on its own tables (typed from the document, not the decoder's): what FFmpeg's encoders never write, and
/// frames damaged in chosen places. A frame is given as quantized coefficients, a block at a time; an interlaced one's
/// block rows are the top field's, then the bottom field's, whichever comes first in the stream.
/// </summary>
internal sealed class Rdd36FrameWriter
{
    /// <summary>Figure 4 as printed: the scanned frequency index of the coefficient at [v][u].</summary>
    public static readonly int[][] ProgressiveScan =
    [
        [0, 1, 4, 5, 16, 17, 21, 22],
        [2, 3, 6, 7, 18, 20, 23, 28],
        [8, 9, 12, 13, 19, 24, 27, 29],
        [10, 11, 14, 15, 25, 26, 30, 31],
        [32, 33, 37, 38, 45, 46, 53, 54],
        [34, 36, 39, 44, 47, 52, 55, 60],
        [35, 40, 43, 48, 51, 56, 59, 61],
        [41, 42, 49, 50, 57, 58, 62, 63],
    ];

    /// <summary>Figure 5 as printed, for the blocks of a field.</summary>
    public static readonly int[][] InterlacedScan =
    [
        [0, 2, 8, 10, 32, 34, 35, 41],
        [1, 3, 9, 11, 33, 36, 40, 42],
        [4, 6, 12, 14, 37, 39, 43, 49],
        [5, 7, 13, 15, 38, 44, 48, 50],
        [16, 18, 19, 25, 45, 47, 51, 57],
        [17, 20, 24, 26, 46, 52, 56, 58],
        [21, 23, 27, 30, 53, 55, 59, 62],
        [22, 28, 29, 31, 54, 60, 61, 63],
    ];

    // Tables 9, 10 and 11 as printed: an exponential-Golomb order alone, or lastRiceQ, kRice and kExp.
    private static readonly int[][] DcCodes = [[0], [1], [1, 2, 3], [3]];
    private static readonly int[][] RunCodes = [[2, 0, 1], [2, 0, 1], [1, 0, 1], [1, 0, 1], [0], [1, 1, 2], [1, 1, 2], [1, 1, 2], [1, 1, 2], [1], [1], [1], [1], [1], [1], [2]];
    private static readonly int[][] LevelCodes = [[2, 0, 2], [1, 0, 1], [2, 0, 1], [0], [1], [1], [1], [1], [2]];

    public Rdd36FrameWriter(int width, int height)
    {
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int WidthInMacroblocks => (Width + 15) / 16;

    /// <summary>The macroblock rows of the frame: of its one picture, or of both fields' (6.2).</summary>
    public int HeightInMacroblocks => Pictures.Sum(p => p.MacroblockRows);

    public int Log2SliceSize { get; init; } = 3;

    public int Version { get; init; }

    /// <summary>2 for 4:2:2, 3 for 4:4:4 (which should have version 1).</summary>
    public int ChromaFormat { get; init; } = 2;

    /// <summary>The columns of blocks a macroblock has in a component: a 4:2:2 chroma component's one.</summary>
    public int BlockColumns(int component) => component == 0 || ChromaFormat == 3 ? 2 : 1;

    public int InterlaceMode { get; init; }

    /// <summary>0 for none, 1 for 8-bit and 2 for 16-bit alpha.</summary>
    public int AlphaChannelType { get; init; }

    /// <summary>
    /// Alpha coded as FFmpeg's encoders do and the document doesn't: values for all 16 rows of the last slices, and no run
    /// for a slice's last value where it differs from the one before.
    /// </summary>
    public bool AlphaAsFfmpeg { get; init; }

    /// <summary>The coded alpha value of the frame's pixel (x, y), those past its right edge too; 0 everywhere where null.</summary>
    public Func<int, int, int>? Alpha { get; init; }

    public int AspectRatioInformation { get; init; }

    public int ColorPrimaries { get; init; } = 2;

    public int TransferCharacteristic { get; init; } = 2;

    public int MatrixCoefficients { get; init; } = 2;

    /// <summary>The frame header's luma matrix at 8 * v + u, or null for none (the default matrix, 4 everywhere).</summary>
    public byte[]? LumaMatrix { get; init; }

    /// <summary>The frame header's chroma matrix, or null for none (the luma matrix).</summary>
    public byte[]? ChromaMatrix { get; init; }

    /// <summary>Bytes after the syntax elements of each frame header, picture header and slice header, counted in their sizes.</summary>
    public (int Frame, int Picture, int Slice) ExtraHeaderBytes { get; init; }

    /// <summary>Every reserved bit set (6.1.1: a decoder ignores them).</summary>
    public bool ReservedOnes { get; init; }

    /// <summary>Zero bytes after each component's coefficients, up to 3 (5.3.2).</summary>
    public int ZeroBytes { get; init; }

    /// <summary>Stuffing after the picture (5.1.2), counted in frame_size.</summary>
    public int Stuffing { get; init; }

    /// <summary>Each slice's quantization_index, by the slice's number in the frame, a top field's before a bottom one's; 4 where null.</summary>
    public Func<int, int>? QuantizationIndex { get; init; }

    /// <summary>
    /// The frame's pictures, the top field before the bottom one: each one's first row in the frame and the step to its
    /// next (7.5.3), its picture_vertical_size (6.2), and its macroblock rows among the frame's.
    /// </summary>
    private (int FirstRow, int RowStep, int Height, int FirstMacroblockRow, int MacroblockRows)[] Pictures
    {
        get
        {
            if (InterlaceMode == 0)
            {
                return [(0, 1, Height, 0, (Height + 15) / 16)];
            }

            int top = (Height + 1) / 2;
            int bottom = Height / 2;
            int topRows = (top + 15) / 16;
            return [(0, 2, top, 0, topRows), (1, 2, bottom, topRows, (bottom + 15) / 16)];
        }
    }

    /// <summary>The luma weights in effect.</summary>
    public byte[] EffectiveLumaMatrix => LumaMatrix ?? Enumerable.Repeat((byte)4, 64).ToArray();

    /// <summary>The chroma weights in effect.</summary>
    public byte[] EffectiveChromaMatrix => ChromaMatrix ?? EffectiveLumaMatrix;

    /// <summary>slice_size_in_mb (6.2) for a row of this picture.</summary>
    public List<int> SliceSizes()
    {
        var sizes = new List<int>();
        int size = 1 << Log2SliceSize;
        int left = WidthInMacroblocks;
        do
        {
            while (left >= size)
            {
                sizes.Add(size);
                left -= size;
            }

            size /= 2;
        }
        while (left > 0);
        return sizes;
    }

    /// <summary>
    /// The frame for <paramref name="picture"/>: for component 0, 1 or 2, the 64 quantized coefficients (at 8 * v + u)
    /// of the block whose top left sample is at (8 * blockX, 8 * blockY) of the component's plane (of a field's, counted
    /// on from the top field's blocks for the bottom one's).
    /// </summary>
    public byte[] Write(Func<int, int, int, int[]> picture)
    {
        var header = new List<byte>();
        header.AddRange([0, 0]); // frame_header_size, below
        header.Add((byte)(ReservedOnes ? 0xFF : 0));
        header.Add((byte)Version);
        header.AddRange("test"u8.ToArray());
        header.AddRange([(byte)(Width >> 8), (byte)Width, (byte)(Height >> 8), (byte)Height]);
        header.Add((byte)((ChromaFormat << 6) | (InterlaceMode << 2) | (ReservedOnes ? 0x33 : 0)));
        header.Add((byte)(AspectRatioInformation << 4));
        header.AddRange([(byte)ColorPrimaries, (byte)TransferCharacteristic, (byte)MatrixCoefficients]);
        header.Add((byte)(AlphaChannelType | (ReservedOnes ? 0xF0 : 0)));
        header.Add((byte)(ReservedOnes ? 0xFF : 0));
        header.Add((byte)((LumaMatrix is null ? 0 : 2) | (ChromaMatrix is null ? 0 : 1) | (ReservedOnes ? 0xFC : 0)));
        header.AddRange(LumaMatrix ?? []);
        header.AddRange(ChromaMatrix ?? []);
        header.AddRange(Enumerable.Repeat((byte)0xA5, ExtraHeaderBytes.Frame));
        header[0] = (byte)(header.Count >> 8);
        header[1] = (byte)header.Count;

        var frame = new List<byte>();
        frame.AddRange(new byte[4]); // frame_size, below
        frame.AddRange("icpf"u8.ToArray());
        frame.AddRange(header);
        var pictures = Pictures;
        foreach (var (_, _, _, firstRow, rows) in InterlaceMode == 2 ? pictures.Reverse() : pictures)
        {
            WritePicture(frame, picture, firstRow, rows);
        }

        frame.AddRange(new byte[Stuffing]);
        var bytes = frame.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        return bytes;
    }

    /// <summary>picture() (5.2): its header, slice table and slices.</summary>
    private void WritePicture(List<byte> frame, Func<int, int, int, int[]> picture, int firstRow, int rows)
    {
        var sizes = SliceSizes();
        var slices = new List<byte[]>();
        for (int row = firstRow; row < firstRow + rows; row++)
        {
            int macroblock = 0;
            for (int j = 0; j < sizes.Count; j++)
            {
                slices.Add(Slice(picture, row, macroblock, sizes[j], QuantizationIndex?.Invoke((row * sizes.Count) + j) ?? 4));
                macroblock += sizes[j];
            }
        }

        int pictureHeaderSize = 8 + ExtraHeaderBytes.Picture;
        int pictureSize = pictureHeaderSize + (2 * slices.Count) + slices.Sum(s => s.Length);
        frame.Add((byte)((pictureHeaderSize << 3) | (ReservedOnes ? 7 : 0)));
        frame.AddRange([(byte)(pictureSize >> 24), (byte)(pictureSize >> 16), (byte)(pictureSize >> 8), (byte)pictureSize]);
        frame.AddRange([(byte)(slices.Count >> 8), (byte)slices.Count]);
        frame.Add((byte)((Log2SliceSize << 4) | (ReservedOnes ? 0xCF : 0)));
        frame.AddRange(Enumerable.Repeat((byte)0xA5, ExtraHeaderBytes.Picture));
        foreach (var slice in slices)
        {
            frame.AddRange([(byte)(slice.Length >> 8), (byte)slice.Length]);
        }

        foreach (var slice in slices)
        {
            frame.AddRange(slice);
        }
    }

    /// <summary>
    /// The samples a decoder gives for <paramref name="picture"/> written by this writer: each block's coefficients
    /// times its weight and the slice's qScale (7.3; 16 bits, as the decoder takes them), through
    /// <see cref="Rdd36Idct.PutReference"/> or, for 4:4:4, <see cref="Rdd36Idct12.PutReference"/>, at its place (7.5.3), the samples past the picture's edges left out.
    /// </summary>
    public ushort[][] Expected(Func<int, int, int, int[]> picture)
    {
        int chromaWidth = ChromaFormat == 3 ? Width : (Width + 1) / 2;
        ushort[][] planes = [new ushort[Width * Height], new ushort[chromaWidth * Height], new ushort[chromaWidth * Height]];
        if (AlphaChannelType != 0)
        {
            planes = [.. planes, ExpectedAlpha()];
        }

        var sizes = SliceSizes();
        var block = new short[64];
        var samples = new ushort[64];
        for (int component = 0; component < 3; component++)
        {
            int planeWidth = component == 0 ? Width : chromaWidth;
            int blocksInMacroblock = BlockColumns(component);
            var matrix = component == 0 ? EffectiveLumaMatrix : EffectiveChromaMatrix;
            foreach (var (firstRow, rowStep, height, firstMacroblockRow, macroblockRows) in Pictures)
            {
                for (int blockY = firstMacroblockRow * 2; blockY < (firstMacroblockRow + macroblockRows) * 2; blockY++)
                {
                    int top = (blockY - (firstMacroblockRow * 2)) * 8;
                    for (int blockX = 0; blockX < WidthInMacroblocks * blocksInMacroblock; blockX++)
                    {
                        int macroblock = blockX / blocksInMacroblock;
                        int slice = ((blockY / 2) * sizes.Count) + SliceOf(sizes, macroblock);
                        int scale = Rdd36SliceDecoder.QuantizationScale(QuantizationIndex?.Invoke(slice) ?? 4);
                        var levels = picture(component, blockX, blockY);
                        for (int i = 0; i < 64; i++)
                        {
                            block[i] = unchecked((short)(levels[i] * matrix[i] * scale));
                        }

                        if (ChromaFormat == 3)
                        {
                            Rdd36Idct12.PutReference(block, samples, 8);
                        }
                        else
                        {
                            Rdd36Idct.PutReference(block, samples, 8);
                        }

                        for (int y = 0; y < 8 && top + y < height; y++)
                        {
                            for (int x = 0; x < 8 && (blockX * 8) + x < planeWidth; x++)
                            {
                                planes[component][((((top + y) * rowStep) + firstRow) * planeWidth) + (blockX * 8) + x] = samples[(y * 8) + x];
                            }
                        }
                    }
                }
            }
        }

        return planes;
    }

    /// <summary>The alpha values at 12 bits: 8-bit ones with their top bits repeated below, 16-bit ones cut (as FFmpeg).</summary>
    private ushort[] ExpectedAlpha()
    {
        var plane = new ushort[Width * Height];
        for (int i = 0; i < plane.Length; i++)
        {
            int alpha = Alpha?.Invoke(i % Width, i / Width) ?? 0;
            plane[i] = (ushort)(AlphaChannelType == 1 ? (alpha * 16) + (alpha / 16) : alpha / 16);
        }

        return plane;
    }

    /// <summary>scanned_alpha() (5.3.3) for a slice's values, by Tables 12 to 14; a last run of one can be left out.</summary>
    public static byte[] ScannedAlpha(int[] values, int alphaChannelType, bool omitLastRunOfOne = false)
    {
        int alphaBits = alphaChannelType == 1 ? 8 : 16;
        int magnitudeBits = alphaChannelType == 1 ? 3 : 6;
        var bits = new BitWriter();
        int previous = -1;
        for (int n = 0; n < values.Length;)
        {
            int run = 1;
            while (run < 2048 && n + run < values.Length && values[n + run] == values[n])
            {
                run++;
            }

            int difference = values[n] - previous;
            if (difference != 0 && Math.Abs(difference) <= 1 << magnitudeBits)
            {
                bits.Bits(0, 1);
                bits.Bits((uint)(Math.Abs(difference) - 1), magnitudeBits);
                bits.Bits(difference < 0 ? 1u : 0u, 1);
            }
            else
            {
                bits.Bits(1, 1);
                bits.Bits((uint)(difference & ((1 << alphaBits) - 1)), alphaBits);
            }

            if (!(omitLastRunOfOne && run == 1 && n == values.Length - 1))
            {
                bits.Bits(run == 1 ? 1u : (uint)(run - 1), run == 1 ? 1 : run <= 16 ? 5 : 16);
            }

            previous = values[n];
            n += run;
        }

        return bits.ToArray();
    }

    /// <summary>scanned_coefficients() (5.3.2) for a scanned array of <paramref name="blocks"/> * 64 coefficients, no zero bytes after.</summary>
    public static byte[] ScannedCoefficients(int[] scanned, int blocks)
    {
        var bits = new BitWriter();
        bits.Code(SymbolOf(scanned[0]), [5]);
        int previous = 3;
        for (int n = 1; n < blocks; n++)
        {
            int difference = scanned[n] - scanned[n - 1];
            bits.Code(SymbolOf(previous >= 0 ? difference : -difference), DcCodes[Math.Min(Math.Abs(previous), 3)]);
            previous = difference;
        }

        int previousRun = 4;
        int previousLevel = 1;
        int run = 0;
        for (int n = blocks; n < scanned.Length; n++)
        {
            if (scanned[n] == 0)
            {
                run++;
                continue;
            }

            int level = Math.Abs(scanned[n]) - 1;
            bits.Code(run, RunCodes[Math.Min(previousRun, 15)]);
            bits.Code(level, LevelCodes[Math.Min(previousLevel, 8)]);
            bits.Bits(scanned[n] < 0 ? 1u : 0u, 1);
            previousRun = run;
            previousLevel = level;
            run = 0;
        }

        return bits.ToArray();
    }

    /// <summary>The signed integer-to-symbol mapping S(n) (7.1.1.2).</summary>
    public static int SymbolOf(int n) => n >= 0 ? 2 * n : (-2 * n) - 1;

    private static int SliceOf(List<int> sizes, int macroblock)
    {
        int slice = 0;
        for (int start = 0; start + sizes[slice] <= macroblock; slice++)
        {
            start += sizes[slice];
        }

        return slice;
    }

    private byte[] Slice(Func<int, int, int, int[]> picture, int row, int firstMacroblock, int macroblocks, int quantizationIndex)
    {
        var parts = new byte[3][];
        var scan = InterlaceMode == 0 ? ProgressiveScan : InterlacedScan;
        for (int component = 0; component < 3; component++)
        {
            // Slice scanning (7.2.1): scanned[nB * sliceSizeInMb * n + nB * m + b], the luma blocks of a macroblock
            // 0 1 over 2 3, the chroma blocks 0 over 1 in 4:2:2 and 0 2 over 1 3 in 4:4:4 (Figures 6 to 8).
            int columns = BlockColumns(component);
            int blocksInMacroblock = columns * 2;
            int blocks = blocksInMacroblock * macroblocks;
            var scanned = new int[blocks * 64];
            for (int m = 0; m < macroblocks; m++)
            {
                for (int b = 0; b < blocksInMacroblock; b++)
                {
                    int blockX = ((firstMacroblock + m) * columns) + (component == 0 ? b & 1 : b >> 1);
                    int blockY = (row * 2) + (component == 0 ? b >> 1 : b & 1);
                    var levels = picture(component, blockX, blockY);
                    for (int v = 0; v < 8; v++)
                    {
                        for (int u = 0; u < 8; u++)
                        {
                            scanned[(blocks * scan[v][u]) + (blocksInMacroblock * m) + b] = levels[(8 * v) + u];
                        }
                    }
                }
            }

            parts[component] = [.. ScannedCoefficients(scanned, blocks), .. new byte[ZeroBytes]];
        }

        int headerSize = (AlphaChannelType == 0 ? 6 : 8) + ExtraHeaderBytes.Slice;
        var slice = new List<byte>
        {
            (byte)((headerSize << 3) | (ReservedOnes ? 7 : 0)),
            (byte)quantizationIndex,
            (byte)(parts[0].Length >> 8),
            (byte)parts[0].Length,
            (byte)(parts[1].Length >> 8),
            (byte)parts[1].Length,
        };
        if (AlphaChannelType != 0)
        {
            slice.AddRange([(byte)(parts[2].Length >> 8), (byte)parts[2].Length]);
        }

        slice.AddRange(Enumerable.Repeat((byte)0xA5, ExtraHeaderBytes.Slice));
        slice.AddRange(parts[0]);
        slice.AddRange(parts[1]);
        slice.AddRange(parts[2]);
        if (AlphaChannelType != 0)
        {
            slice.AddRange(ScannedAlpha(AlphaValues(row, firstMacroblock, macroblocks), AlphaChannelType, AlphaAsFfmpeg));
        }

        return [.. slice];
    }

    /// <summary>A slice's alpha values: its rows inside the picture (a field's are every other row of the frame), 16 a macroblock.</summary>
    private int[] AlphaValues(int macroblockRow, int firstMacroblock, int macroblocks)
    {
        var (firstRow, rowStep, height, firstMacroblockRow, _) = Pictures.Last(p => p.FirstMacroblockRow <= macroblockRow && p.MacroblockRows > 0);
        int top = (macroblockRow - firstMacroblockRow) * 16;
        var values = new List<int>();
        for (int y = top; y < (AlphaAsFfmpeg ? top + 16 : Math.Min(top + 16, height)); y++)
        {
            for (int x = firstMacroblock * 16; x < (firstMacroblock + macroblocks) * 16; x++)
            {
                values.Add(Alpha?.Invoke(x, (y * rowStep) + firstRow) ?? 0);
            }
        }

        return [.. values];
    }

    /// <summary>Bits most significant first, and the codes of 7.1.1.1 as the document describes encoding them.</summary>
    internal sealed class BitWriter
    {
        private readonly List<bool> _bits = [];

        public int Length => _bits.Count;

        public void Bits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _bits.Add(((value >> i) & 1) != 0);
            }
        }

        /// <summary>A codeword of the exponential-Golomb code of order code[0], or of the combination code lastRiceQ, kRice, kExp.</summary>
        public void Code(int symbol, int[] code)
        {
            if (code.Length == 1)
            {
                ExpGolomb(symbol, code[0]);
                return;
            }

            int lastRiceQ = code[0];
            int rice = code[1];
            if (symbol < (lastRiceQ + 1) << rice)
            {
                // Golomb-Rice: q zero bits, a one bit, the remainder in kRice bits.
                Bits(1, (symbol >> rice) + 1);
                Bits((uint)(symbol & ((1 << rice) - 1)), rice);
            }
            else
            {
                Bits(0, lastRiceQ + 1);
                ExpGolomb(symbol - ((lastRiceQ + 1) << rice), code[2]);
            }
        }

        /// <summary>The binary representation of symbol + 2^k, zero-extended by q = floor(log2(symbol + 2^k)) - k bits.</summary>
        public void ExpGolomb(int symbol, int order)
        {
            uint value = (uint)symbol + (1u << order);

            // The value's bits, counted by hand: under the Unity build (-p:UnityBuild=true) BitOperations is both the
            // runtime's and that assembly's polyfill.
            int length = 0;
            for (uint rest = value; rest != 0; rest >>= 1)
            {
                length++;
            }

            Bits(0, length - order - 1);
            Bits(value, length);
        }

        public byte[] ToArray()
        {
            var bytes = new byte[(_bits.Count + 7) / 8];
            for (int i = 0; i < _bits.Count; i++)
            {
                if (_bits[i])
                {
                    bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
                }
            }

            return bytes;
        }
    }
}
