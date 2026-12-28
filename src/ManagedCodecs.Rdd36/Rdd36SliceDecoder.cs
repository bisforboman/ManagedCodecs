using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ManagedCodecs.Rdd36;

/// <summary>
/// Decodes the slices (RDD 36, 5.3) of a macroblock row into a frame. Slices share nothing but the frame's planes, in
/// which each has its own samples, so several of these, each on a thread of its own, can decode a picture's rows at once.
/// </summary>
internal sealed class Rdd36SliceDecoder
{
    // slice_header() without coded_size_of_cr_data, which only a frame with alpha has (2 bytes more).
    private const int MinimumSliceHeaderSize = 6;

    // The largest slice: 8 macroblocks of four luma blocks.
    private const int MaxBlocksInSlice = 32;

    // A slice's blocks of one component, cleared before each, and an edge block's samples before the part of them
    // inside the picture is copied out.
    private readonly short[] _blocks = new short[MaxBlocksInSlice * 64];
    private readonly ushort[] _edgeBlock = new ushort[64];

    // The frame's matrices times the last slice's scale; 0 for none yet.
    private readonly int[] _lumaScale = new int[64];
    private readonly int[] _chromaScale = new int[64];
    private int _lastScale;

    /// <summary>To be called before the first row of a picture: the frame may have other matrices than the last one's.</summary>
    public void Start() => _lastScale = 0;

    /// <summary>
    /// qScale by quantization_index (Table 15): the index up to 128, then 128 + 4 * (index - 128). The index's
    /// permissible values are 1 to 224; the reserved ones are taken as FFmpeg takes them (measured): 0 as 1, those
    /// above 224 as 224.
    /// </summary>
    internal static int QuantizationScale(int quantizationIndex)
    {
        int index = Math.Clamp(quantizationIndex, 1, 224);
        return index <= 128 ? index : 128 + (4 * (index - 128));
    }

    /// <summary>
    /// The slices of macroblock row <paramref name="row"/> of <paramref name="picture"/>, the first of them at
    /// <paramref name="at"/>, into <paramref name="target"/>'s frame. Returns where the next row's start.
    /// </summary>
    /// <exception cref="InvalidDataException">A slice is damaged.</exception>
    public int DecodeRow(ReadOnlySpan<byte> picture, Rdd36Picture target, int row, int at)
    {
        var layout = target.Layout;
        var header = target.Header;
        var frame = target.Frame;
        int firstRow = target.FirstRow;
        int rowStep = target.RowStep;
        var sliceSizes = target.SliceSizes;
        var luma = MemoryMarshal.Cast<byte, ushort>(frame.Planes[0].AsSpan(firstRow * frame.Strides[0]));
        var cb = MemoryMarshal.Cast<byte, ushort>(frame.Planes[1].AsSpan(firstRow * frame.Strides[1]));
        var cr = MemoryMarshal.Cast<byte, ushort>(frame.Planes[2].AsSpan(firstRow * frame.Strides[2]));
        int lumaStride = frame.Strides[0] / 2 * rowStep;
        int cbStride = frame.Strides[1] / 2 * rowStep;
        int crStride = frame.Strides[2] / 2 * rowStep;

        // chroma_format (Table 1): 2 is 4:2:2, two chroma blocks of each component a macroblock; 3 is 4:4:4, four.
        bool is444 = header.ChromaFormat == 3;
        int chromaWidth = is444 ? header.Width : (header.Width + 1) / 2;
        int chromaBlocks = is444 ? 4 : 2;
        int chromaX = is444 ? 16 : 8;
        bool hasAlpha = header.AlphaChannelType != 0;
        var alpha = hasAlpha ? MemoryMarshal.Cast<byte, ushort>(frame.Planes[3].AsSpan(firstRow * frame.Strides[3])) : default;
        int alphaStride = hasAlpha ? frame.Strides[3] / 2 * rowStep : 0;
        int minimumSliceHeaderSize = MinimumSliceHeaderSize + (hasAlpha ? 2 : 0);
        var scan = header.InterlaceMode == 0 ? Rdd36Tables.ProgressiveScan : Rdd36Tables.InterlacedScan;

        int table = layout.SliceTableOffset + (row * sliceSizes.Length * 2);
        int macroblock = 0;
        for (int j = 0; j < sliceSizes.Length; j++)
        {
            int codedSize = BinaryPrimitives.ReadUInt16BigEndian(picture[table..]);
            table += 2;
            var slice = picture.Slice(at, codedSize);
            at += codedSize;

            // slice_header(): its size (5 bits), reserved bits, quantization_index, and the sizes of the luma and
            // Cb data; the Cr data is the rest of the slice (5.3), or has its size too and the alpha data is the rest.
            int headerSize = slice.Length == 0 ? 0 : slice[0] >> 3;
            if (headerSize < minimumSliceHeaderSize || headerSize > slice.Length)
            {
                throw new InvalidDataException($"The slice at macroblock row {row} has a header of {headerSize} bytes in {slice.Length}.");
            }

            int scale = QuantizationScale(slice[1]);
            int lumaSize = BinaryPrimitives.ReadUInt16BigEndian(slice[2..]);
            int cbSize = BinaryPrimitives.ReadUInt16BigEndian(slice[4..]);
            int crSize = hasAlpha ? BinaryPrimitives.ReadUInt16BigEndian(slice[6..]) : slice.Length - headerSize - lumaSize - cbSize;
            if (crSize < 0 || headerSize + lumaSize + cbSize + crSize > slice.Length)
            {
                throw new InvalidDataException($"The slice at macroblock row {row} is too short for its components' data.");
            }

            if (scale != _lastScale)
            {
                for (int i = 0; i < 64; i++)
                {
                    _lumaScale[i] = header.LumaMatrix[i] * scale;
                    _chromaScale[i] = header.ChromaMatrix[i] * scale;
                }

                _lastScale = scale;
            }

            int macroblocks = sliceSizes[j];
            var data = slice[headerSize..];
            Rdd36Coefficients.Read(data[..lumaSize], _blocks, macroblocks * 4, _lumaScale, scan);
            PutLuma(luma, lumaStride, header.Width, layout.Height, macroblock * 16, row * 16, macroblocks, is444);
            Rdd36Coefficients.Read(data.Slice(lumaSize, cbSize), _blocks, macroblocks * chromaBlocks, _chromaScale, scan);
            PutChroma(cb, cbStride, chromaWidth, layout.Height, macroblock * chromaX, row * 16, macroblocks, is444);
            Rdd36Coefficients.Read(data.Slice(lumaSize + cbSize, crSize), _blocks, macroblocks * chromaBlocks, _chromaScale, scan);
            PutChroma(cr, crStride, chromaWidth, layout.Height, macroblock * chromaX, row * 16, macroblocks, is444);
            if (hasAlpha)
            {
                DecodeAlpha(data[(lumaSize + cbSize + crSize)..], header.AlphaChannelType == 1, alpha, alphaStride, header.Width, layout.Height, macroblock * 16, row * 16, macroblocks * 16);
            }

            macroblock += macroblocks;
        }

        return at;
    }

    /// <summary>
    /// scanned_alpha() (5.3.3, 7.1.2) of one slice into the alpha plane: runs of equal values, each coded as its
    /// difference from the run before, along the slice's rows (<paramref name="sliceWidth"/> values each, those past the
    /// picture's right edge discarded; 7.5.3). The document has no values for the rows below the picture's bottom edge
    /// (5.3), but FFmpeg's encoders code all 16 rows, so the last run may go on into those.
    /// </summary>
    private static void DecodeAlpha(ReadOnlySpan<byte> data, bool eightBits, Span<ushort> plane, int stride, int width, int height, int x, int y, int sliceWidth)
    {
        var reader = new Rdd36BitReader(data);
        int alphaBits = eightBits ? 8 : 16;
        int magnitudeBits = eightBits ? 3 : 6;
        int mask = (1 << alphaBits) - 1;
        int visible = Math.Min(sliceWidth, width - x);
        int rows = Math.Min(16, height - y);
        int alpha = -1;
        int run = 0;
        ushort sample = 0;
        for (int row = 0; row < rows; row++)
        {
            var line = plane.Slice(((y + row) * stride) + x, visible);
            int column = 0;
            while (column < sliceWidth)
            {
                if (run == 0)
                {
                    if (row == rows - 1 && column == sliceWidth - 1)
                    {
                        // FFmpeg's encoders leave out the run of a slice's last value if it is one, whose code no other can be.
                        alpha += reader.ReadAlphaDifference(alphaBits, magnitudeBits);
                        run = reader.OnlyPaddingLeft ? 1 : reader.ReadAlphaRun();
                    }
                    else
                    {
                        alpha += reader.ReadAlpha(alphaBits, magnitudeBits, out run);
                    }

                    alpha &= mask;

                    // To 12 bits as FFmpeg does (measured), which is within one of 7.5.2's rounding and has its ends: 8 bits
                    // repeated, 16 cut.
                    sample = (ushort)(eightBits ? (alpha << 4) | (alpha >> 4) : alpha >> 4);
                }

                if (run == 1 && column < line.Length)
                {
                    line[column++] = sample;
                    run = 0;
                    continue;
                }

                int count = Math.Min(run, sliceWidth - column);
                if (column < visible)
                {
                    line.Slice(column, Math.Min(count, visible - column)).Fill(sample);
                }

                column += count;
                run -= count;
            }
        }

        if (run > (16 - rows) * sliceWidth)
        {
            throw new InvalidDataException("A run of alpha values goes past the slice's last value.");
        }
    }

    /// <summary>The luma blocks of a slice's macroblocks, four each (Figure 6: 0 1 over 2 3), into the plane.</summary>
    private void PutLuma(Span<ushort> plane, int stride, int width, int height, int x, int y, int macroblocks, bool is444)
    {
        for (int block = 0; block < macroblocks * 4; block++)
        {
            PutBlock(plane, stride, width, height, x + ((block >> 2) * 16) + ((block & 1) * 8), y + ((block & 2) * 4), block, is444);
        }
    }

    /// <summary>
    /// The blocks of one chroma component of a slice's macroblocks into the plane: two each in 4:2:2 (Figure 7: 0 over
    /// 1), four in 4:4:4, which go down before they go right, unlike luma's (Figure 8: 0 2 over 1 3).
    /// </summary>
    private void PutChroma(Span<ushort> plane, int stride, int width, int height, int x, int y, int macroblocks, bool is444)
    {
        // Either way a pair of blocks, one over the other, is the next 8 columns.
        for (int block = 0; block < macroblocks * (is444 ? 4 : 2); block++)
        {
            PutBlock(plane, stride, width, height, x + ((block >> 1) * 8), y + ((block & 1) * 8), block, is444);
        }
    }

    /// <summary>
    /// One block's samples at (<paramref name="x"/>, <paramref name="y"/>) of a plane <paramref name="width"/> by
    /// <paramref name="height"/>: the samples past the picture's right and bottom edges, which the encoder appended to
    /// fill the macroblocks, are discarded (7.5.3).
    /// </summary>
    private void PutBlock(Span<ushort> plane, int stride, int width, int height, int x, int y, int block, bool twelveBits)
    {
        if (x >= width || y >= height)
        {
            return;
        }

        var coefficients = _blocks.AsSpan(block * 64, 64);
        if (x + 8 <= width && y + 8 <= height)
        {
            Transform(coefficients, plane[((y * stride) + x)..], stride, twelveBits);
            return;
        }

        Transform(coefficients, _edgeBlock, 8, twelveBits);
        int columns = Math.Min(8, width - x);
        int rows = Math.Min(8, height - y);
        for (int row = 0; row < rows; row++)
        {
            _edgeBlock.AsSpan(row * 8, columns).CopyTo(plane[(((y + row) * stride) + x)..]);
        }
    }

    private static void Transform(ReadOnlySpan<short> coefficients, Span<ushort> dest, int stride, bool twelveBits)
    {
        if (twelveBits)
        {
            Rdd36Idct12.Put(coefficients, dest, stride);
        }
        else
        {
            Rdd36Idct.Put(coefficients, dest, stride);
        }
    }
}
