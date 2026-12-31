namespace ManagedCodecs.Mpeg2;

/// <summary>
/// Decodes the slices of one picture into its frame (ITU-T H.262, 6.2.4 to 6.2.6 and 7): the macroblocks' types, motion
/// vectors and predictions; the coefficients are in the other part.
/// </summary>
internal sealed partial class Mpeg2SliceDecoder
{
    // PMV[r][s][t] and vector'[r][s][t], by r * 4 + s * 2 + t; motion_vertical_field_select[r][s] by r * 2 + s.
    private readonly int[] _predictors = new int[8];
    private readonly int[] _vectors = new int[8];
    private readonly int[] _fieldSelect = new int[4];
    private readonly int[] _dualPrime = new int[2];

    // A prediction that reaches past the reference's edges, gathered: a block of 16x16 and the half positions' row and column.
    private readonly byte[] _edge = new byte[17 * 17];

    private Mpeg2Sequence _sequence = null!;
    private Mpeg2PictureHeader _picture = null!;
    private Mpeg2Matrices _matrices = null!;
    private Mpeg2Frame _frame = null!;
    private Mpeg2Frame? _forward;
    private Mpeg2Frame? _backward;
    private bool _secondField;
    private Mpeg2Vlc _types = Mpeg2Vlc.TypeI;
    private int _columns;
    private int _rows;
    private int _nextAddress;

    /// <summary>Whether every macroblock of the picture has been decoded.</summary>
    public bool IsComplete => _nextAddress == _columns * _rows;

    /// <summary>Starts a picture.</summary>
    /// <param name="frame">The frame it is decoded into: the whole of it, or the field of its parity.</param>
    /// <param name="forward">The earlier reference, the only one of a P picture; null if there is none.</param>
    /// <param name="backward">The later reference of a B picture.</param>
    /// <param name="secondField">Whether <paramref name="frame"/> has the other field already, which a P picture's is then predicted from too.</param>
    public void Start(Mpeg2Sequence sequence, Mpeg2PictureHeader picture, Mpeg2Matrices matrices, Mpeg2Frame frame, Mpeg2Frame? forward, Mpeg2Frame? backward, bool secondField)
    {
        _sequence = sequence;
        _picture = picture;
        _matrices = matrices;
        _frame = frame;
        _forward = forward;
        _backward = backward;
        _secondField = secondField;
        _types = picture.Type switch
        {
            PictureType.I => Mpeg2Vlc.TypeI,
            PictureType.P => Mpeg2Vlc.TypeP,
            _ => Mpeg2Vlc.TypeB,
        };
        _columns = sequence.MacroblockColumns;
        _rows = picture.IsFrame ? sequence.MacroblockRows : sequence.MacroblockRows / 2;
        _nextAddress = 0;
        StartCoefficients();
    }

    /// <summary>Starts the picture that <paramref name="other"/> has, to decode some of its slices on another thread.</summary>
    public void Start(Mpeg2SliceDecoder other) =>
        Start(other._sequence, other._picture, other._matrices, other._frame, other._forward, other._backward, other._secondField);

    /// <summary>
    /// Decodes a slice: <paramref name="data"/> is what follows its start code, whose last byte is <paramref name="position"/>.
    /// Slices must follow each other without a gap (6.1.2's restricted slice structure, which every profile's levels have).
    /// </summary>
    /// <exception cref="InvalidDataException">The slice is damaged, or is not the next one of the picture.</exception>
    public void DecodeSlice(ReadOnlySpan<byte> data, int position)
    {
        int first = -1;
        _nextAddress = DecodeSlice(data, position, _nextAddress, ref first);
    }

    /// <summary>
    /// Takes in a slice that another decoder has decoded: like <see cref="DecodeSlice(ReadOnlySpan{byte}, int)"/>, it must
    /// start where the one before it ended.
    /// </summary>
    /// <param name="first">Its first macroblock.</param>
    /// <param name="end">The macroblock after its last.</param>
    /// <exception cref="InvalidDataException">It is not the next one of the picture.</exception>
    public void Follow(int first, int end)
    {
        CheckFollows(first, _nextAddress);
        _nextAddress = end;
    }

    /// <summary>
    /// <see cref="DecodeSlice(ReadOnlySpan{byte}, int)"/> wherever in the picture it is: slices share nothing but the pictures
    /// they are predicted from, so they can be decoded in any order.
    /// </summary>
    /// <param name="data">What follows its start code.</param>
    /// <param name="position">Its start code's last byte.</param>
    /// <param name="expected">The macroblock it must start at; null for any.</param>
    /// <param name="first">Set to its first macroblock as soon as that is known, before anything that throws for one after it.</param>
    /// <returns>The macroblock after its last.</returns>
    public int DecodeSlice(ReadOnlySpan<byte> data, int position, int? expected, ref int first)
    {
        var reader = new Mpeg2BitReader(data);
        int row = position - 1;
        if (_sequence.Height > 2800)
        {
            row += reader.Read(3) << 7;
        }

        SetScale(reader.Read(5));
        if (reader.Peek(1) != 0)
        {
            reader.Read(9); // slice_extension_flag, intra_slice, slice_picture_id_enable, slice_picture_id
            while (reader.Peek(1) != 0 && !reader.PastEnd)
            {
                reader.Read(9); // extra_bit_slice and extra_information_slice
            }
        }

        reader.Read(1); // extra_bit_slice
        if (row >= _rows)
        {
            throw new InvalidDataException("MPEG-2: a slice lies below the picture.");
        }

        ResetDc();
        Array.Clear(_predictors, 0, _predictors.Length);
        int end = (row + 1) * _columns;
        int address = (row * _columns) + ReadIncrement(ref reader) - 1;
        if (expected is { } start)
        {
            CheckFollows(address, start);
        }

        first = address;
        int next = address;

        var previous = Mpeg2MacroblockType.None;
        while (true)
        {
            if (address >= end)
            {
                throw new InvalidDataException("MPEG-2: a slice goes on past its row's end.");
            }

            for (; next < address; next++)
            {
                Skip(next, previous);
            }

            previous = DecodeMacroblock(ref reader, address);
            next = address + 1;
            if (reader.PastEnd)
            {
                throw new InvalidDataException("MPEG-2: a slice is cut short.");
            }

            // The slice ends at 23 zero bits, which no macroblock starts with.
            if (reader.Peek(23) == 0)
            {
                return next;
            }

            address += ReadIncrement(ref reader);
        }
    }

    private static void CheckFollows(int address, int expected)
    {
        if (address != expected)
        {
            throw new InvalidDataException("MPEG-2: a slice doesn't start where the one before it ended.");
        }
    }

    // macroblock_address_increment, with the escapes before it (6.3.17).
    private static int ReadIncrement(ref Mpeg2BitReader reader)
    {
        int increment = 0;
        while (reader.Peek(11) == 8)
        {
            reader.Skip(11);
            increment += 33;
        }

        return increment + Mpeg2Vlc.AddressIncrement.Read(ref reader);
    }

    private Mpeg2MacroblockType DecodeMacroblock(ref Mpeg2BitReader reader, int address)
    {
        var type = (Mpeg2MacroblockType)_types.Read(ref reader);
        bool intra = (type & Mpeg2MacroblockType.Intra) != 0;
        bool moves = (type & (Mpeg2MacroblockType.Forward | Mpeg2MacroblockType.Backward)) != 0;

        // frame_motion_type or field_motion_type (Tables 6-17 and 6-18): 3 is dual prime in both. Without one in the
        // stream, frame-based in a frame (2) and field-based in a field (1).
        int motion = _picture.IsFrame ? 2 : 1;
        if (moves && !(_picture.IsFrame && _picture.FramePredFrameDct))
        {
            motion = reader.Read(2);
            if (motion == 0)
            {
                throw new InvalidDataException("MPEG-2: a macroblock's motion type is reserved.");
            }
        }

        bool fieldDct = _picture.IsFrame && !_picture.FramePredFrameDct && (type & (Mpeg2MacroblockType.Intra | Mpeg2MacroblockType.Pattern)) != 0 && reader.ReadFlag();
        if ((type & Mpeg2MacroblockType.Quant) != 0)
        {
            SetScale(reader.Read(5));
        }

        if (intra)
        {
            if (_picture.ConcealmentVectors)
            {
                // For a decoder that conceals errors; here they only set the predictors (Tables 7-9 and 7-10).
                ReadVectors(ref reader, 0, motion);
                reader.Read(1); // marker_bit
            }
            else
            {
                Array.Clear(_predictors, 0, _predictors.Length);
            }

            DecodeIntraBlocks(ref reader, address, fieldDct);
            return type;
        }

        ResetDc();
        if (moves)
        {
            if ((type & Mpeg2MacroblockType.Forward) != 0)
            {
                ReadVectors(ref reader, 0, motion);
            }

            if ((type & Mpeg2MacroblockType.Backward) != 0)
            {
                ReadVectors(ref reader, 1, motion);
            }

            PredictMacroblock(address, type, motion);
        }
        else
        {
            PredictUnmoved(address);
        }

        if ((type & Mpeg2MacroblockType.Pattern) != 0)
        {
            DecodeNonIntraBlocks(ref reader, address, fieldDct);
        }

        return type;
    }

    /// <summary>A skipped macroblock (7.6.6): in a P picture the reference's own; in a B picture predicted as the one before it, with the predictors for vectors.</summary>
    private void Skip(int address, Mpeg2MacroblockType previous)
    {
        ResetDc();
        if (_picture.Type == PictureType.P)
        {
            PredictUnmoved(address);
            return;
        }

        if (_picture.Type == PictureType.I || (previous & (Mpeg2MacroblockType.Forward | Mpeg2MacroblockType.Backward)) == 0)
        {
            throw new InvalidDataException("MPEG-2: a macroblock is skipped in an I picture, or after an intra one in a B picture.");
        }

        Array.Copy(_predictors, _vectors, 4);
        _fieldSelect[0] = _fieldSelect[1] = _picture.Parity;
        PredictMacroblock(address, previous, _picture.IsFrame ? 2 : 1);
    }

    // A P picture's macroblock without a vector (7.6.3.5): the vector is zero and the predictors are reset.
    private void PredictUnmoved(int address)
    {
        Array.Clear(_predictors, 0, _predictors.Length);
        Array.Clear(_vectors, 0, _vectors.Length);
        _fieldSelect[0] = _picture.Parity;
        PredictMacroblock(address, Mpeg2MacroblockType.Forward, _picture.IsFrame ? 2 : 1);
    }

    /// <summary>motion_vectors(s) (6.2.5.2) and what they do to the predictors (Tables 7-9 and 7-10).</summary>
    private void ReadVectors(ref Mpeg2BitReader reader, int s, int motion)
    {
        bool dual = motion == 3;

        // Two vectors: field-based in a frame, 16x8 in a field.
        bool two = _picture.IsFrame ? motion == 1 : motion == 2;
        bool fieldInFrame = _picture.IsFrame && motion != 2;
        bool selects = two || (!dual && !_picture.IsFrame);

        // A concealment vector in a field picture is field-based, with its field select; in a frame frame-based.
        for (int r = 0; r < (two ? 2 : 1); r++)
        {
            if (selects)
            {
                _fieldSelect[(r * 2) + s] = reader.Read(1);
            }

            for (int t = 0; t < 2; t++)
            {
                int at = (r * 4) + (s * 2) + t;
                bool half = fieldInFrame && t == 1;
                int vector = ReadComponent(ref reader, _picture.FCode[(s * 2) + t], half ? _predictors[at] >> 1 : _predictors[at]);
                _vectors[at] = vector;
                _predictors[at] = half ? vector * 2 : vector;
                if (dual)
                {
                    // dmvector (Table B.11).
                    _dualPrime[t] = !reader.ReadFlag() ? 0 : reader.ReadFlag() ? -1 : 1;
                }
            }
        }

        if (!two)
        {
            _predictors[4 + (s * 2)] = _predictors[s * 2];
            _predictors[5 + (s * 2)] = _predictors[1 + (s * 2)];
        }
    }

    // One component of a vector (7.6.3.1), wrapped into f_code's range.
    private static int ReadComponent(ref Mpeg2BitReader reader, int fCode, int prediction)
    {
        if (fCode is < 1 or > 9)
        {
            throw new InvalidDataException("MPEG-2: a picture has a motion vector and no range for it.");
        }

        int delta = Mpeg2Vlc.MotionMagnitude.Read(ref reader);
        if (delta != 0)
        {
            bool negative = reader.ReadFlag();
            if (fCode > 1)
            {
                delta = ((delta - 1) << (fCode - 1)) + reader.Read(fCode - 1) + 1;
            }

            delta = negative ? -delta : delta;
        }

        // Modulo 32 * f, from -16 * f on: the sum's low bits, sign extended.
        int unused = 32 - (4 + fCode);
        return ((prediction + delta) << unused) >> unused;
    }

    /// <summary>Predicts a macroblock from its vectors (7.6.5, Tables 7-13 and 7-14).</summary>
    private void PredictMacroblock(int address, Mpeg2MacroblockType type, int motion)
    {
        int column = address % _columns;
        int row = address / _columns;
        bool average = false;
        for (int s = 0; s < 2; s++)
        {
            if ((type & (s == 0 ? Mpeg2MacroblockType.Forward : Mpeg2MacroblockType.Backward)) == 0)
            {
                continue;
            }

            int x = _vectors[s * 2];
            int y = _vectors[(s * 2) + 1];
            if (motion == 3)
            {
                PredictDualPrime(column, row, x, y);
            }
            else if (_picture.IsFrame)
            {
                if (motion == 2)
                {
                    Predict(Reference(s, null), null, null, column, row * 16, 16, x, y, average);
                }
                else
                {
                    // The top field's lines, then the bottom's, each from the field its vector selects.
                    for (int field = 0; field < 2; field++)
                    {
                        int from = _fieldSelect[(field * 2) + s];
                        Predict(Reference(s, from), from, field, column, row * 8, 8, _vectors[(field * 4) + (s * 2)], _vectors[(field * 4) + (s * 2) + 1], average);
                    }
                }
            }
            else if (motion == 1)
            {
                int from = _fieldSelect[s];
                Predict(Reference(s, from), from, _picture.Parity, column, row * 16, 16, x, y, average);
            }
            else
            {
                // 16x8: the upper half, then the lower.
                for (int half = 0; half < 2; half++)
                {
                    int from = _fieldSelect[(half * 2) + s];
                    Predict(Reference(s, from), from, _picture.Parity, column, (row * 16) + (half * 8), 8, _vectors[(half * 4) + (s * 2)], _vectors[(half * 4) + (s * 2) + 1], average);
                }
            }

            average = true;
        }
    }

    /// <summary>
    /// Dual prime (7.6.3.6): each field from the reference field of its own parity by the vector, and averaged with that from
    /// the other parity's by the vector scaled to the fields' distance, with the small difference the stream gives.
    /// </summary>
    private void PredictDualPrime(int column, int row, int x, int y)
    {
        for (int field = 0; field < 2; field++)
        {
            if (!_picture.IsFrame && field != _picture.Parity)
            {
                continue;
            }

            // The distance in fields to the other parity's field (Table 7-11): in a frame, the field shown first is one
            // from it and the other three; a field picture's is always the field before it.
            bool shownFirst = _picture.TopFieldFirst == (field == 0);
            int distance = !_picture.IsFrame || shownFirst ? 1 : 3;
            int otherX = HalfAwayFromZero(x * distance) + _dualPrime[0];
            int otherY = HalfAwayFromZero(y * distance) + (field == 0 ? -1 : 1) + _dualPrime[1];
            int top = _picture.IsFrame ? row * 8 : row * 16;
            int height = _picture.IsFrame ? 8 : 16;
            Predict(Reference(0, field), field, field, column, top, height, x, y, average: false);
            Predict(Reference(0, 1 - field), 1 - field, field, column, top, height, otherX, otherY, average: true);
        }
    }

    private static int HalfAwayFromZero(int value) => (value + (value > 0 ? 1 : 0)) >> 1;

    /// <summary>
    /// The frame that a prediction reads (7.6.2). A P frame's second field is predicted from the two fields decoded last,
    /// so the other parity's is this same frame's.
    /// </summary>
    /// <param name="s">0 for forward, 1 for backward.</param>
    /// <param name="parity">The field read; null for the frame.</param>
    private Mpeg2Frame Reference(int s, int? parity)
    {
        if (_secondField && _picture.Type == PictureType.P && parity != _picture.Parity)
        {
            return _frame;
        }

        return (s == 0 ? _forward : _backward) ?? throw new InvalidDataException("MPEG-2: a picture is predicted from one that isn't there.");
    }

    /// <summary>Predicts <paramref name="height"/> lines of a macroblock, in all three planes.</summary>
    /// <param name="reference">The frame read.</param>
    /// <param name="from">The field of it that is read; null for its lines as a frame.</param>
    /// <param name="to">The field written, likewise.</param>
    /// <param name="column">The macroblock's column.</param>
    /// <param name="top">The first luma line written, in the field or the frame.</param>
    /// <param name="height">Luma lines.</param>
    /// <param name="vectorX">The vector, in half luma samples.</param>
    /// <param name="vectorY">Its vertical component.</param>
    /// <param name="average">Whether what is there is a first prediction, to be averaged with this one.</param>
    private void Predict(Mpeg2Frame reference, int? from, int? to, int column, int top, int height, int vectorX, int vectorY, bool average)
    {
        for (int plane = 0; plane < 3; plane++)
        {
            int shiftX = plane == 0 ? 0 : _frame.ChromaShiftX;
            int shiftY = plane == 0 ? 0 : _frame.ChromaShiftY;

            // The chroma's vector is the luma's halved, towards zero (7.6.3.7), where it has half the samples.
            int x = shiftX == 0 ? vectorX : vectorX / 2;
            int y = shiftY == 0 ? vectorY : vectorY / 2;
            int stride = _frame.Strides[plane];
            int width = 16 >> shiftX;
            int lines = height >> shiftY;
            int left = column * width;
            int line = top >> shiftY;
            var output = _frame.Planes[plane].AsSpan(to is { } written ? (((line * 2) + written) * stride) + left : (line * stride) + left);
            int outputStride = to is null ? stride : stride * 2;
            int sourceX = left + (x >> 1);
            int sourceY = line + (y >> 1);
            bool halfX = (x & 1) != 0;
            bool halfY = (y & 1) != 0;
            int sourceHeight = from is null ? reference.Heights[plane] : reference.Heights[plane] / 2;
            int sourceStart = from is { } read ? read * stride : 0;
            int sourceStride = from is null ? stride : stride * 2;
            var samples = reference.Planes[plane].AsSpan(sourceStart);
            int neededWidth = width + (halfX ? 1 : 0);
            int neededLines = lines + (halfY ? 1 : 0);
            if (sourceX < 0 || sourceY < 0 || sourceX + neededWidth > stride || sourceY + neededLines > sourceHeight)
            {
                // No stream should point there (7.6.3.8); the samples at the edge go on, so that one that does reads nothing else.
                for (int j = 0; j < neededLines; j++)
                {
                    var row = samples.Slice(Math.Clamp(sourceY + j, 0, sourceHeight - 1) * sourceStride, stride);
                    for (int i = 0; i < neededWidth; i++)
                    {
                        _edge[(j * 17) + i] = row[Math.Clamp(sourceX + i, 0, stride - 1)];
                    }
                }

                Mpeg2Prediction.Predict(_edge, 17, output, outputStride, width, lines, halfX, halfY, average);
                continue;
            }

            Mpeg2Prediction.Predict(samples.Slice((sourceY * sourceStride) + sourceX), sourceStride, output, outputStride, width, lines, halfX, halfY, average);
        }
    }
}
