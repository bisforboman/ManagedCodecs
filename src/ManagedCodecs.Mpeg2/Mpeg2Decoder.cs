using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ManagedCodecs.Mpeg2;

/// <summary>
/// Decoder for MPEG-2 video (ITU-T H.262, ISO/IEC 13818-2): I, P and B pictures, frames and fields, 4:2:0, 4:2:2 and 4:4:4
/// at 8 bits. Frames come out in the order they are shown, so with B pictures an I or P picture's comes with a later packet.
/// </summary>
/// <remarks>
/// Implemented from ITU-T H.262 (https://www.itu.int/rec/T-REC-H.262). The document qualifies an inverse transform's accuracy
/// rather than fixing its arithmetic; this decoder's is FFmpeg's default one, so that frames are bit-exact with it. The
/// scalable extensions and MPEG-1 video are refused with <see cref="NotSupportedException"/>. Damage isn't concealed: a
/// damaged picture throws, and the pictures predicted from it are left out, up to the next I picture.
/// </remarks>
public sealed class Mpeg2Decoder : IVideoDecoder
{
    private const byte PictureStart = 0x00;
    private const byte LastSliceStart = 0xAF;
    private const byte SequenceHeader = 0xB3;
    private const byte Extension = 0xB5;
    private const byte GroupStart = 0xB8;

    private static ReadOnlySpan<byte> StartCodePrefix => [0, 0, 1];

    private readonly VideoFramePool _framePool = new();
    private readonly Mpeg2Matrices _matrices = new();
    private readonly Mpeg2SliceDecoder _slices = new();
    private readonly List<Mpeg2Frame> _unused = [];

    // With Threads above 1: the picture's slices, decoded when all are found, and a decoder for each thread that does.
    private readonly List<Slice> _waiting = [];
    private readonly ConcurrentBag<Mpeg2SliceDecoder> _threadSlices = [];
    private readonly int _threads = 1;
    private WorkerThreads? _sliceThreads;

    // The container's colour properties and aspect ratio, for what the stream leaves unspecified; null without one.
    private readonly VideoStreamInfo? _stream;

    // Frames ready to be shown, for the call that is running or, if that throws, the next.
    private List<VideoFrame> _ready = [];

    private Mpeg2Sequence? _sequence;
    private Mpeg2PictureHeader? _picture;

    // The two last I or P frames: a B picture is predicted from both, a P picture from the later.
    private Mpeg2Frame? _older;
    private Mpeg2Frame? _newer;

    // The frame being decoded, and whether it has only one of its fields yet.
    private Mpeg2Frame? _current;
    private Mpeg2PictureHeader? _firstField;

    // The temporal_reference of the last picture lost to an error: its other field, in a packet of its own, is lost too.
    private int? _lost;

    // For a container with decoding times only: the last picture's, and the time from the one before it.
    private long? _time;
    private long _interval = 1;
    private bool _started;
    private bool _skipped;
    private bool _closedGroup;

    /// <summary>A decoder that knows nothing of the container: it takes everything from the stream's own headers.</summary>
    public Mpeg2Decoder()
    {
    }

    /// <summary>
    /// A decoder for a container's stream: headers in its <see cref="VideoStreamInfo.CodecPrivate"/> (Matroska's) are read
    /// first, its colour properties are the frames' where the stream leaves them unspecified, and its sample aspect ratio is
    /// theirs where it has one.
    /// </summary>
    /// <exception cref="InvalidDataException">The headers in the stream's CodecPrivate are damaged.</exception>
    /// <exception cref="NotSupportedException">They are those of a scalable stream.</exception>
    public Mpeg2Decoder(VideoStreamInfo stream)
    {
        _stream = stream;
        Read(stream.CodecPrivate, 0, false);
    }

    /// <summary>
    /// How many threads decode a picture's slices at once, the calling one among them; the others are the decoder's own, and
    /// end at <see cref="Flush"/> or after two seconds without a picture. A picture's slices don't depend on each other, so more
    /// threads decode it faster on more cores and give the same samples; it is whole when <see cref="Decode(Packet)"/> returns,
    /// so there is no more delay than with one. 1, the default, decodes on the calling thread, as WebAssembly in a browser needs.
    /// </summary>
    public int Threads
    {
        get => _threads;
        init => _threads = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "At least one thread is needed.");
    }

    /// <summary>The threads the decoder has beside its caller's, at work or waiting for a picture.</summary>
    internal int LiveThreads => _sliceThreads?.Alive ?? 0;

    /// <summary>
    /// Decodes one packet: a frame, or a field of one, with the headers before it. Returns the frames that can be shown
    /// after it, which may be none; <see cref="Flush"/> gives the last.
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is damaged, or its picture is predicted from one that is missing.</exception>
    /// <exception cref="NotSupportedException">A scalable stream, or MPEG-1 video.</exception>
    public IReadOnlyList<VideoFrame> Decode(Packet packet)
    {
        try
        {
            Read(packet.Data, packet.Pts, packet.Discard);
            FinishPicture();
        }
        catch
        {
            Abandon();
            throw;
        }

        return TakeReady();
    }

    /// <summary>
    /// Ends the stream: returns the frame held back for B pictures, and forgets the pictures decoded, so that the next
    /// packet may be from anywhere, as after a seek. Pictures that lean on earlier ones are then left out up to the first I picture.
    /// Its threads end (<see cref="Threads"/>); a later packet starts new ones.
    /// </summary>
    public IReadOnlyList<VideoFrame> Flush()
    {
        _sliceThreads?.Stop();
        _time += _interval;
        Show(_newer);
        Forget();
        _time = null;
        return TakeReady();
    }

    /// <summary><see cref="Decode(Packet)"/>, as a completed task: the calling thread works until the packet is decoded.</summary>
    public ValueTask<IReadOnlyList<VideoFrame>> DecodeAsync(Packet packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(Decode(packet));
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<VideoFrame>> FlushAsync(CancellationToken cancellationToken = default) => new(Flush());

    /// <summary>
    /// The largest frame that a packet's sequence headers (6.2.2.1, with 6.2.2.3's extension) declare, read without decoding; null
    /// without one: for a caller that refuses large frames before the decoder allocates them (the Thumbnails package).
    /// </summary>
    internal static (int Width, int Height)? LargestFrameSize(ReadOnlySpan<byte> packet)
    {
        (int Width, int Height)? largest = null;
        int width = 0;
        int height = 0;
        for (int at = packet.IndexOf(StartCodePrefix); at >= 0; at = packet.IndexOf(StartCodePrefix))
        {
            packet = packet[(at + 3)..];
            if (packet.Length > 3 && packet[0] == SequenceHeader)
            {
                (width, height) = ((packet[1] << 4) | (packet[2] >> 4), ((packet[2] & 15) << 8) | packet[3]);
            }
            else if (packet.Length > 3 && packet[0] == Extension && packet[1] >> 4 == 1)
            {
                // Two more bits of each, after eight of profile and level, one flag and two of chroma format.
                width = (width & 0xFFF) | ((packet[2] & 1) << 13) | ((packet[3] & 0x80) << 5);
                height = (height & 0xFFF) | ((packet[3] & 0x60) << 7);
            }
            else
            {
                continue;
            }

            if (largest is not { } size || (long)width * height > (long)size.Width * size.Height)
            {
                largest = (width, height);
            }
        }

        return largest;
    }

    private List<VideoFrame> TakeReady()
    {
        var ready = _ready;
        _ready = [];
        return ready;
    }

    // The data between start codes (6.2.1), one after another.
    private void Read(ReadOnlyMemory<byte> packet, long pts, bool discard)
    {
        var data = packet.Span;
        int at = data.IndexOf(StartCodePrefix);
        while (at >= 0 && at + 3 < data.Length)
        {
            byte code = data[at + 3];
            data = data[(at + 4)..];
            at = data.IndexOf(StartCodePrefix);
            var unit = at < 0 ? data : data[..at];
            switch (code)
            {
                case PictureStart:
                    FinishPicture();
                    _picture = Mpeg2PictureHeader.Read(unit);
                    break;
                case <= LastSliceStart:
                    if (!_started)
                    {
                        StartPicture(pts, discard, data.Length);
                    }

                    if (_skipped)
                    {
                        break;
                    }

                    if (_threads == 1)
                    {
                        _slices.DecodeSlice(unit, code);
                    }
                    else
                    {
                        _waiting.Add(new Slice(packet.Slice(packet.Length - data.Length, unit.Length), code));
                    }

                    break;
                case SequenceHeader:
                    FinishPicture();
                    StartSequence(Mpeg2Sequence.Read(unit, _matrices));
                    break;
                case Extension:
                    ReadExtension(unit);
                    break;
                case GroupStart:
                    FinishPicture();

                    // After time_code's 25 bits.
                    _closedGroup = unit.Length > 3 && (unit[3] & 0x40) != 0;
                    break;
            }
        }
    }

    private void ReadExtension(ReadOnlySpan<byte> data)
    {
        // Extensions follow a header; one among slices, or without either, says nothing.
        if (_started || _sequence is not { } sequence)
        {
            return;
        }

        var reader = new Mpeg2BitReader(data);
        int identifier = reader.Read(4);
        switch (identifier)
        {
            case 1 when _picture is null && !sequence.HasExtension:
                sequence.ReadExtension(ref reader);
                break;
            case 2 when _picture is null:
                sequence.ReadDisplayExtension(ref reader);
                break;
            case 3 when _picture is not null:
                _matrices.Read(ref reader, chroma: true);
                break;
            case 8 when _picture is { HasExtension: false } picture:
                picture.ReadExtension(ref reader);
                break;
            case 5 or 9 or 10:
                throw new NotSupportedException("MPEG-2's scalable extensions are not supported.");
        }
    }

    // A sequence header comes again before most I pictures; only one that changes the pictures ends what came before.
    private void StartSequence(Mpeg2Sequence sequence)
    {
        _picture = null;
        _sequence = sequence;
    }

    // At a picture's first slice, when all its headers have been read.
    private void StartPicture(long pts, bool discard, int dataLeft)
    {
        if (_sequence is not { } sequence)
        {
            // Nothing can be decoded before the first sequence header: a stream cut from the middle of another.
            _started = _skipped = true;
            return;
        }

        if (_picture is not { } picture)
        {
            throw new InvalidDataException("MPEG-2: a slice has no picture header before it.");
        }

        if (!sequence.HasExtension)
        {
            throw new NotSupportedException("MPEG-1 video is not supported (the sequence header has no MPEG-2 extension).");
        }

        if (!picture.HasExtension)
        {
            throw new InvalidDataException("MPEG-2: a picture has no picture coding extension.");
        }

        if (sequence.IsProgressive && !picture.IsFrame)
        {
            throw new InvalidDataException("MPEG-2: a field picture in a progressive sequence.");
        }

        _started = true;
        int? lost = _lost;
        _lost = null;
        if (lost == picture.TemporalReference && !picture.IsFrame && _firstField is null)
        {
            // The error has been told of; paired with another frame's field it would give a wrong picture.
            _skipped = true;
            return;
        }

        bool second = _firstField is { } first && !picture.IsFrame && picture.Structure != first.Structure && picture.TemporalReference == first.TemporalReference
            && (picture.Type == first.Type || (first.Type == PictureType.I && picture.Type == PictureType.P));
        if (_firstField is not null && !second)
        {
            throw new InvalidDataException("MPEG-2: a frame has only one of its two fields.");
        }

        if (!second)
        {
            if (pts > _time)
            {
                _interval = pts - _time.Value;
            }

            _time = pts;
            if (_newer is not null && !_newer.Sequence.HasSamePictures(sequence))
            {
                Show(_newer);
                Forget();
                _unused.Clear();
                _started = true;
                _picture = picture;
            }

            // Without the pictures it leans on: after a seek, or a cut. A closed group's B pictures need only the later.
            bool missing = picture.Type switch
            {
                PictureType.P => _newer is null,
                PictureType.B => _newer is null || (_older is null && !_closedGroup),
                _ => false,
            };
            if (missing)
            {
                _skipped = true;
                return;
            }

            // Every row of macroblocks has a slice, of six bytes at the least: no large frame for a few bytes that can't fill it.
            int rows = picture.IsFrame ? sequence.MacroblockRows : sequence.MacroblockRows / 2;
            if (dataLeft < (rows * 6) - 4)
            {
                throw new InvalidDataException("MPEG-2: a picture is cut short.");
            }

            _current = TakeFrame(sequence);
            _current.Pts = pts;
            _current.Discard = discard;
            _current.Type = picture.Type;
            _current.IsInterlaced = !picture.IsProgressive;
            _current.IsTopFieldFirst = picture.IsFrame ? picture.TopFieldFirst : picture.Parity == 0;
            _current.IsShown = false;
        }

        _waiting.Clear();
        _firstField = second || picture.IsFrame ? null : picture;
        bool isB = picture.Type == PictureType.B;
        _slices.Start(sequence, picture, _matrices, _current!, isB ? _older : _newer, isB ? _newer : null, second);
    }

    // The picture's slices on several threads.
    private void DecodeWaiting()
    {
        int count = _waiting.Count;
        if (count == 0)
        {
            return;
        }

        var slices = _waiting;
        _sliceThreads ??= new WorkerThreads("MPEG-2 slices", TimeSpan.FromSeconds(2));
        var results = new SliceResult[count];
        int next = -1;
        _sliceThreads.Run(DecodeSlices, Math.Min(_threads, count) - 1);
        slices.Clear();

        // In their order: the first that doesn't follow the one before it, or failed, is what one thread would have thrown for.
        foreach (var result in results)
        {
            if (result.First < 0)
            {
                result.Failure!.Throw();
            }

            _slices.Follow(result.First, result.End);
            result.Failure?.Throw();
        }

        // On each thread: a slice at a time, whichever is next, so that none is left with several when the others are done.
        void DecodeSlices()
        {
            var decoder = _threadSlices.TryTake(out var used) ? used : new Mpeg2SliceDecoder();
            decoder.Start(_slices);
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                int first = -1;
                int end = 0;
                ExceptionDispatchInfo? failure = null;
                try
                {
                    end = decoder.DecodeSlice(slices[i].Data.Span, slices[i].Position, null, ref first);
                }
                catch (Exception e)
                {
                    // No more slices; those before this one are done or being decoded.
                    failure = ExceptionDispatchInfo.Capture(e);
                    Interlocked.Exchange(ref next, count);
                }

                results[i] = new SliceResult(first, end, failure);
            }

            _threadSlices.Add(decoder);
        }
    }

    // At the next header, or the packet's end.
    private void FinishPicture()
    {
        if (!_started)
        {
            return;
        }

        DecodeWaiting();
        if (!_skipped && !_slices.IsComplete)
        {
            throw new InvalidDataException("MPEG-2: a picture is cut short.");
        }

        _started = false;
        _picture = null;
        if (_skipped)
        {
            _skipped = false;
            return;
        }

        if (_firstField is not null)
        {
            return;
        }

        var frame = _current!;
        _current = null;
        if (frame.Type == PictureType.B)
        {
            Show(frame);
            _unused.Add(frame);
            return;
        }

        Show(_newer);
        if (_older is not null)
        {
            _unused.Add(_older);
        }

        _older = _newer;
        _newer = frame;
        if (frame.Sequence.IsLowDelay)
        {
            Show(frame);
        }
    }

    // After an exception: the picture is lost, and unless it was a B picture, so are those that lean on it.
    private void Abandon()
    {
        _lost = _picture is { IsFrame: false } picture ? picture.TemporalReference : null;
        if (_picture?.Type != PictureType.B || _current is { Type: not PictureType.B })
        {
            if (!_started)
            {
                // Lost before its time was read.
                _time += _interval;
            }

            Show(_newer);
            Forget();
            return;
        }

        if (_current is not null)
        {
            _unused.Add(_current);
        }

        _current = null;
        _firstField = null;
        _picture = null;
        _started = _skipped = false;
    }

    private void Forget()
    {
        foreach (var frame in new[] { _older, _newer, _current })
        {
            if (frame is not null)
            {
                _unused.Add(frame);
            }
        }

        _older = _newer = _current = null;
        _firstField = null;
        _picture = null;
        _started = _skipped = false;
        _closedGroup = false;
    }

    private Mpeg2Frame TakeFrame(Mpeg2Sequence sequence)
    {
        while (_unused.Count > 0)
        {
            var frame = _unused[^1];
            _unused.RemoveAt(_unused.Count - 1);
            if (frame.Sequence.HasSamePictures(sequence))
            {
                frame.Sequence = sequence;
                return frame;
            }
        }

        return new Mpeg2Frame(sequence);
    }

    // Copies the frame's shown part: later pictures are predicted from the frame itself, whatever becomes of the copy.
    private void Show(Mpeg2Frame? source)
    {
        if (source is null || source.IsShown)
        {
            return;
        }

        source.IsShown = true;
        if (source.Discard)
        {
            return;
        }

        var sequence = source.Sequence;
        var frame = _framePool.Rent(sequence.Width, sequence.Height, sequence.Format);
        for (int plane = 0; plane < 3; plane++)
        {
            var (width, height) = sequence.Format.PlaneSize(plane, sequence.Width, sequence.Height);
            for (int y = 0; y < height; y++)
            {
                source.Planes[plane].AsSpan(y * source.Strides[plane], width).CopyTo(frame.GetRow(plane, y));
            }
        }

        // Decoding times (AVI's): a frame is shown when the picture is decoded that lets it go, a B picture's its own, as
        // FFmpeg has it. With one picture of delay (H.262 C.3), that is the time a decoder shows it.
        frame.Pts = _stream is { HasDecodingTimesOnly: true } && _time is { } time ? time : source.Pts;
        frame.PictureType = source.Type;
        frame.IsInterlaced = source.IsInterlaced;
        frame.IsTopFieldFirst = source.IsTopFieldFirst;
        frame.ColorRange = ColorRange.Limited;
        frame.ColorPrimaries = sequence.ColorPrimaries != ColorPrimaries.Unspecified ? sequence.ColorPrimaries : _stream?.ColorPrimaries ?? ColorPrimaries.Unspecified;
        frame.ColorTransfer = sequence.ColorTransfer != ColorTransfer.Unspecified ? sequence.ColorTransfer : _stream?.ColorTransfer ?? ColorTransfer.Unspecified;
        frame.ColorMatrix = sequence.ColorMatrix != ColorMatrix.Unspecified ? sequence.ColorMatrix : _stream?.ColorMatrix ?? ColorMatrix.Unspecified;
        frame.ChromaLocation = sequence.ChromaFormat == 1 ? ChromaLocation.Left : ChromaLocation.TopLeft;
        frame.SampleAspectRatio = _stream is { SampleAspectRatio.Numerator: > 0 } ? _stream.SampleAspectRatio : sequence.SampleAspectRatio;
        _ready.Add(frame);
    }

    /// <param name="Data">What follows its start code.</param>
    /// <param name="Position">Its start code's last byte.</param>
    private readonly record struct Slice(ReadOnlyMemory<byte> Data, int Position);

    /// <param name="First">Its first macroblock; -1 if it failed before that was read.</param>
    /// <param name="End">The macroblock after its last.</param>
    /// <param name="Failure">What it threw, if it did.</param>
    private readonly record struct SliceResult(int First, int End, ExceptionDispatchInfo? Failure);
}
