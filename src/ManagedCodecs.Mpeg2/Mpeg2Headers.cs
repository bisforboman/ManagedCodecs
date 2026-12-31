namespace ManagedCodecs.Mpeg2;

/// <summary>A sequence header and its extensions (ITU-T H.262, 6.2.2.1, 6.2.2.3 and 6.2.2.4).</summary>
internal sealed class Mpeg2Sequence
{
    private int _width;
    private int _height;
    private int _aspectRatio;

    /// <summary>horizontal_size and vertical_size: the picture as shown, at the coded one's top left.</summary>
    public int Width => _width;

    /// <summary>vertical_size, of a frame.</summary>
    public int Height => _height;

    /// <summary>Whether a sequence extension followed the header: without one the stream is MPEG-1's.</summary>
    public bool HasExtension { get; private set; }

    /// <summary>progressive_sequence: every picture is a progressive frame.</summary>
    public bool IsProgressive { get; private set; }

    /// <summary>chroma_format: 1 for 4:2:0, 2 for 4:2:2, 3 for 4:4:4.</summary>
    public int ChromaFormat { get; private set; }

    /// <summary>low_delay: no B pictures, so every picture is shown as it comes.</summary>
    public bool IsLowDelay { get; private set; }

    /// <summary>The coded size in macroblocks; an interlaced sequence's frame has whole macroblocks in each field (6.3.3).</summary>
    public int MacroblockColumns => (_width + 15) / 16;

    /// <summary>A frame's rows of macroblocks.</summary>
    public int MacroblockRows => IsProgressive ? (_height + 15) / 16 : 2 * ((_height + 31) / 32);

    public PixelFormat Format => ChromaFormat switch
    {
        1 => PixelFormat.Yuv420P,
        2 => PixelFormat.Yuv422P,
        _ => PixelFormat.Yuv444P,
    };

    public ColorPrimaries ColorPrimaries { get; private set; } = ColorPrimaries.Unspecified;

    public ColorTransfer ColorTransfer { get; private set; } = ColorTransfer.Unspecified;

    public ColorMatrix ColorMatrix { get; private set; } = ColorMatrix.Unspecified;

    // display_horizontal_size and display_vertical_size, or 0.
    private int DisplayWidth { get; set; }

    private int DisplayHeight { get; set; }

    /// <summary>
    /// The samples' shape (6.3.3): square, or what makes the picture, or the part of it that a sequence display extension
    /// says is for display, 4:3, 16:9 or 2.21:1. 0/1 for a reserved code.
    /// </summary>
    public Rational SampleAspectRatio
    {
        get
        {
            long width = DisplayWidth > 0 && DisplayHeight > 0 ? DisplayWidth : _width;
            long height = DisplayWidth > 0 && DisplayHeight > 0 ? DisplayHeight : _height;
            return _aspectRatio switch
            {
                1 => new Rational(1, 1),
                2 => ColorCodes.AspectRatio(4 * height, 3 * width),
                3 => ColorCodes.AspectRatio(16 * height, 9 * width),
                4 => ColorCodes.AspectRatio(221 * height, 100 * width),
                _ => new Rational(0, 1),
            };
        }
    }

    /// <summary>Reads a sequence header, after its start code; all matrices go back to their defaults, or to those it has.</summary>
    /// <exception cref="InvalidDataException">A size of 0, or the header is cut short.</exception>
    public static Mpeg2Sequence Read(ReadOnlySpan<byte> data, Mpeg2Matrices matrices)
    {
        var reader = new Mpeg2BitReader(data);
        var sequence = new Mpeg2Sequence
        {
            _width = reader.Read(12),
            _height = reader.Read(12),
            _aspectRatio = reader.Read(4),
        };

        reader.Read(4); // frame_rate_code
        reader.Read(18); // bit_rate_value
        reader.Read(12); // marker_bit, vbv_buffer_size_value, constrained_parameters_flag
        matrices.SetDefaults();
        matrices.Read(ref reader, chroma: false);
        if (reader.PastEnd)
        {
            throw new InvalidDataException("MPEG-2: a sequence header is cut short.");
        }

        if (sequence._width == 0 || sequence._height == 0)
        {
            throw new InvalidDataException("MPEG-2: a sequence header gives a size of 0.");
        }

        return sequence;
    }

    /// <summary>Reads a sequence extension, after its identifier.</summary>
    /// <exception cref="InvalidDataException">A reserved chroma_format, or the extension is cut short.</exception>
    public void ReadExtension(ref Mpeg2BitReader reader)
    {
        reader.Read(8); // profile_and_level_indication
        IsProgressive = reader.ReadFlag();
        ChromaFormat = reader.Read(2);
        _width |= reader.Read(2) << 12;
        _height |= reader.Read(2) << 12;
        reader.Read(21); // bit_rate_extension, marker_bit, vbv_buffer_size_extension
        IsLowDelay = reader.ReadFlag();
        reader.Read(7); // frame_rate_extension_n and _d
        if (reader.PastEnd || ChromaFormat == 0)
        {
            throw new InvalidDataException("MPEG-2: a sequence extension is cut short, or its chroma_format is reserved.");
        }

        HasExtension = true;
    }

    /// <summary>Reads a sequence display extension, after its identifier; one that is cut short changes nothing (it doesn't bear on decoding).</summary>
    public void ReadDisplayExtension(ref Mpeg2BitReader reader)
    {
        reader.Read(3); // video_format
        bool described = reader.ReadFlag();
        int primaries = 2;
        int transfer = 2;
        int matrix = 2;
        if (described)
        {
            primaries = reader.Read(8);
            transfer = reader.Read(8);
            matrix = reader.Read(8);
        }

        int width = reader.Read(14);
        reader.Read(1);
        int height = reader.Read(14);
        if (reader.PastEnd)
        {
            return;
        }

        ColorPrimaries = ColorCodes.PrimariesOf(primaries);
        ColorTransfer = ColorCodes.TransferOf(transfer);
        ColorMatrix = ColorCodes.MatrixOf(matrix);
        DisplayWidth = width;
        DisplayHeight = height;
    }

    /// <summary>Whether pictures of <paramref name="other"/> can be predicted from this one's.</summary>
    public bool HasSamePictures(Mpeg2Sequence other) =>
        _width == other._width && _height == other._height && ChromaFormat == other.ChromaFormat && MacroblockRows == other.MacroblockRows;
}

/// <summary>The four quantiser matrices (6.3.11), each in the block's order.</summary>
internal sealed class Mpeg2Matrices
{
    public byte[] Intra { get; } = new byte[64];

    public byte[] NonIntra { get; } = new byte[64];

    public byte[] ChromaIntra { get; } = new byte[64];

    public byte[] ChromaNonIntra { get; } = new byte[64];

    public void SetDefaults()
    {
        Mpeg2Tables.DefaultIntraMatrix.CopyTo(Intra);
        Mpeg2Tables.DefaultIntraMatrix.CopyTo(ChromaIntra);
        NonIntra.AsSpan().Fill(16);
        ChromaNonIntra.AsSpan().Fill(16);
    }

    /// <summary>
    /// Reads the matrices that are there, each behind a flag. A matrix for luma is the chroma's too, unless a quant
    /// matrix extension (<paramref name="chroma"/>) brings that one after it.
    /// </summary>
    public void Read(ref Mpeg2BitReader reader, bool chroma)
    {
        if (reader.ReadFlag())
        {
            ReadMatrix(ref reader, Intra);
            Intra.CopyTo(ChromaIntra.AsSpan());
        }

        if (reader.ReadFlag())
        {
            ReadMatrix(ref reader, NonIntra);
            NonIntra.CopyTo(ChromaNonIntra.AsSpan());
        }

        if (chroma && reader.ReadFlag())
        {
            ReadMatrix(ref reader, ChromaIntra);
        }

        if (chroma && reader.ReadFlag())
        {
            ReadMatrix(ref reader, ChromaNonIntra);
        }
    }

    private static void ReadMatrix(ref Mpeg2BitReader reader, byte[] matrix)
    {
        foreach (byte at in Mpeg2Tables.Zigzag)
        {
            matrix[at] = (byte)reader.Read(8);
        }
    }
}

/// <summary>A picture header and its picture coding extension (6.2.3 and 6.2.3.1).</summary>
internal sealed class Mpeg2PictureHeader
{
    /// <summary>f_code[s][t], by s * 2 + t.</summary>
    public int[] FCode { get; } = new int[4];

    /// <summary>temporal_reference: the picture's place in its group, the same for both fields of a frame.</summary>
    public int TemporalReference { get; private set; }

    /// <summary>I, P or B (picture_coding_type 1, 2 and 3).</summary>
    public PictureType Type { get; private set; }

    /// <summary>Whether the picture coding extension has been read: MPEG-2 pictures have one each.</summary>
    public bool HasExtension { get; private set; }

    public int IntraDcPrecision { get; private set; }

    /// <summary>picture_structure: 1 for a top field, 2 for a bottom one, 3 for a frame.</summary>
    public int Structure { get; private set; }

    public bool IsFrame => Structure == 3;

    /// <summary>The parity of a field picture: 0 for top, 1 for bottom.</summary>
    public int Parity => Structure - 1;

    public bool TopFieldFirst { get; private set; }

    public bool FramePredFrameDct { get; private set; }

    public bool ConcealmentVectors { get; private set; }

    public bool NonLinearScale { get; private set; }

    public bool IntraVlcFormat { get; private set; }

    public bool AlternateScan { get; private set; }

    public bool IsProgressive { get; private set; }

    /// <summary>Reads a picture header, after its start code.</summary>
    /// <exception cref="InvalidDataException">The picture is none of I, P and B, or the header is cut short.</exception>
    public static Mpeg2PictureHeader Read(ReadOnlySpan<byte> data)
    {
        var reader = new Mpeg2BitReader(data);
        int temporalReference = reader.Read(10);
        int type = reader.Read(3);
        if (reader.PastEnd || type is < 1 or > 3)
        {
            throw new InvalidDataException("MPEG-2: a picture header is cut short, or its picture is none of I, P and B.");
        }

        // The rest (vbv_delay, and MPEG-1's vectors' ranges) isn't needed.
        return new Mpeg2PictureHeader { TemporalReference = temporalReference, Type = type switch { 1 => PictureType.I, 2 => PictureType.P, _ => PictureType.B } };
    }

    /// <summary>Reads the picture coding extension, after its identifier.</summary>
    /// <exception cref="InvalidDataException">A reserved picture_structure, or the extension is cut short.</exception>
    public void ReadExtension(ref Mpeg2BitReader reader)
    {
        for (int i = 0; i < 4; i++)
        {
            FCode[i] = reader.Read(4);
        }

        IntraDcPrecision = reader.Read(2);
        Structure = reader.Read(2);
        TopFieldFirst = reader.ReadFlag();
        FramePredFrameDct = reader.ReadFlag();
        ConcealmentVectors = reader.ReadFlag();
        NonLinearScale = reader.ReadFlag();
        IntraVlcFormat = reader.ReadFlag();
        AlternateScan = reader.ReadFlag();
        reader.Read(2); // repeat_first_field, chroma_420_type
        IsProgressive = reader.ReadFlag();
        if (reader.PastEnd || Structure == 0)
        {
            throw new InvalidDataException("MPEG-2: a picture coding extension is cut short, or its picture_structure is reserved.");
        }

        HasExtension = true;
    }
}
