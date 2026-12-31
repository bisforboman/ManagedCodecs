namespace ManagedCodecs.Mpeg2;

/// <summary>A decoded frame at its coded size, whole macroblocks, as later pictures are predicted from it.</summary>
internal sealed class Mpeg2Frame
{
    public Mpeg2Frame(Mpeg2Sequence sequence)
    {
        Sequence = sequence;
        int width = sequence.MacroblockColumns * 16;
        int height = sequence.MacroblockRows * 16;
        ChromaShiftX = sequence.ChromaFormat == 3 ? 0 : 1;
        ChromaShiftY = sequence.ChromaFormat == 1 ? 1 : 0;
        Strides = [width, width >> ChromaShiftX, width >> ChromaShiftX];
        Heights = [height, height >> ChromaShiftY, height >> ChromaShiftY];
        Planes = [new byte[width * height], new byte[Strides[1] * Heights[1]], new byte[Strides[2] * Heights[2]]];
    }

    public byte[][] Planes { get; }

    /// <summary>Each plane's width, and the distance between its rows.</summary>
    public int[] Strides { get; }

    public int[] Heights { get; }

    public int ChromaShiftX { get; }

    public int ChromaShiftY { get; }

    // What the frame shown from it says.
    public long Pts { get; set; }

    public bool Discard { get; set; }

    public PictureType Type { get; set; }

    public bool IsInterlaced { get; set; }

    public bool IsTopFieldFirst { get; set; }

    /// <summary>Whether the frame is shown yet: an I or P picture waits for the B pictures shown before it.</summary>
    public bool IsShown { get; set; }

    /// <summary>The sequence it was decoded in: its size and colour.</summary>
    public Mpeg2Sequence Sequence { get; set; }
}
