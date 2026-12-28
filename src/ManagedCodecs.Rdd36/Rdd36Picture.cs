using System.Buffers.Binary;

namespace ManagedCodecs.Rdd36;

/// <summary>One picture to decode into a frame: its slices by <see cref="Rdd36SliceDecoder"/>, a macroblock row at a time.</summary>
internal sealed class Rdd36Picture
{
    /// <param name="layout">The picture's header, read.</param>
    /// <param name="header">The frame's.</param>
    /// <param name="frame">The frame, which the picture is all of or a field of.</param>
    /// <param name="firstRow">The frame's row the picture's first is.</param>
    /// <param name="rowStep">The frame's rows from one of the picture's to the next (7.5.3: 2 for a field, the top one having the even rows).</param>
    public Rdd36Picture(Rdd36PictureLayout layout, Rdd36FrameHeader header, VideoFrame frame, int firstRow, int rowStep)
    {
        Layout = layout;
        Header = header;
        Frame = frame;
        FirstRow = firstRow;
        RowStep = rowStep;
        SliceSizes = new int[layout.SlicesInRow];
        Rdd36PictureLayout.SliceSizes(layout.WidthInMacroblocks, layout.Log2DesiredSliceSize, SliceSizes);
    }

    public Rdd36PictureLayout Layout { get; }

    public Rdd36FrameHeader Header { get; }

    public VideoFrame Frame { get; }

    public int FirstRow { get; }

    public int RowStep { get; }

    /// <summary>The macroblocks of each slice of a row.</summary>
    public int[] SliceSizes { get; }

    /// <summary>Where each macroblock row's first slice starts in <paramref name="picture"/>.</summary>
    public int[] RowOffsets(ReadOnlySpan<byte> picture)
    {
        var offsets = new int[Layout.HeightInMacroblocks];
        int at = Layout.FirstSliceOffset;
        int table = Layout.SliceTableOffset;
        for (int row = 0; row < offsets.Length; row++)
        {
            offsets[row] = at;
            for (int slice = 0; slice < SliceSizes.Length; slice++)
            {
                at += BinaryPrimitives.ReadUInt16BigEndian(picture[table..]);
                table += 2;
            }
        }

        return offsets;
    }
}
