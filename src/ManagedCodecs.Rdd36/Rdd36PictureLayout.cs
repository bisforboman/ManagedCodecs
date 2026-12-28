using System.Buffers.Binary;

namespace ManagedCodecs.Rdd36;

/// <summary>The picture_header() and slice_table() of one picture (5.2), checked against the data there is.</summary>
internal readonly struct Rdd36PictureLayout
{
    private const int MinimumPictureHeaderSize = 8;

    private Rdd36PictureLayout(int size, int height, int widthInMacroblocks, int heightInMacroblocks, int log2DesiredSliceSize, int slicesInRow, int sliceTableOffset, int firstSliceOffset)
    {
        Size = size;
        Height = height;
        SlicesInRow = slicesInRow;
        WidthInMacroblocks = widthInMacroblocks;
        HeightInMacroblocks = heightInMacroblocks;
        Log2DesiredSliceSize = log2DesiredSliceSize;
        SliceTableOffset = sliceTableOffset;
        FirstSliceOffset = firstSliceOffset;
    }

    /// <summary>picture_size: the picture's bytes, its header's included.</summary>
    public int Size { get; }

    /// <summary>picture_vertical_size (6.2): the frame's height, or a field's.</summary>
    public int Height { get; }

    public int WidthInMacroblocks { get; }

    public int HeightInMacroblocks { get; }

    public int Log2DesiredSliceSize { get; }

    /// <summary>number_of_slices_per_mb_row (6.2).</summary>
    public int SlicesInRow { get; }

    public int SliceTableOffset { get; }

    public int FirstSliceOffset { get; }

    /// <summary>
    /// Reads the picture header and checks that the slice table and every slice it lists lie inside the picture,
    /// before anything is allocated for a picture of the header's size: a few bytes cannot ask for a large frame.
    /// </summary>
    public static Rdd36PictureLayout Read(ReadOnlySpan<byte> picture, int width, int height)
    {
        if (picture.Length < MinimumPictureHeaderSize)
        {
            throw new InvalidDataException("The frame is too short for a picture header.");
        }

        int headerSize = picture[0] >> 3;
        uint pictureSize = BinaryPrimitives.ReadUInt32BigEndian(picture[1..]);
        if (headerSize < MinimumPictureHeaderSize || pictureSize > (uint)picture.Length || headerSize > pictureSize)
        {
            throw new InvalidDataException($"The picture header (picture_header_size {headerSize}, picture_size {pictureSize}) does not fit the frame's {picture.Length} bytes.");
        }

        int log2DesiredSliceSize = (picture[7] >> 4) & 3;
        int widthInMacroblocks = (width + 15) / 16;
        int heightInMacroblocks = (height + 15) / 16;
        int slicesInRow = SliceSizes(widthInMacroblocks, log2DesiredSliceSize, []);
        long slices = (long)slicesInRow * heightInMacroblocks;
        long tableEnd = headerSize + (2 * slices);
        if (tableEnd > pictureSize)
        {
            throw new InvalidDataException($"The picture's {pictureSize} bytes are too few for the slice table of a {width}x{height} picture.");
        }

        long end = tableEnd;
        for (int i = 0; i < slices; i++)
        {
            end += BinaryPrimitives.ReadUInt16BigEndian(picture[(headerSize + (2 * i))..]);
        }

        if (end > pictureSize)
        {
            throw new InvalidDataException("The slice table's sizes add up to more than the picture's.");
        }

        return new Rdd36PictureLayout((int)pictureSize, height, widthInMacroblocks, heightInMacroblocks, log2DesiredSliceSize, slicesInRow, headerSize, (int)tableEnd);
    }

    /// <summary>
    /// slice_size_in_mb (6.2): slices of the desired size from the left of a macroblock row while they fit, then of
    /// half that size, and so on to the row's end. Returns the count of slices.
    /// </summary>
    internal static int SliceSizes(int widthInMacroblocks, int log2DesiredSliceSize, Span<int> sizes)
    {
        int count = 0;
        int sliceSize = 1 << log2DesiredSliceSize;
        int remaining = widthInMacroblocks;
        do
        {
            while (remaining >= sliceSize)
            {
                if (count < sizes.Length)
                {
                    sizes[count] = sliceSize;
                }

                count++;
                remaining -= sliceSize;
            }

            sliceSize /= 2;
        }
        while (remaining > 0);
        return count;
    }
}
