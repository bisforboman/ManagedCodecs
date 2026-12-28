using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace ManagedCodecs.Rdd36;

/// <summary>
/// Decoder for SMPTE RDD 36 video, progressive and interlaced: 4:2:2 to 10-bit frames
/// (<see cref="PixelFormat.Yuv422P10"/>), 4:4:4 to 12-bit ones (<see cref="PixelFormat.Yuv444P12"/>, or with an alpha channel
/// <see cref="PixelFormat.Yuva444P12"/>). Every frame stands alone (intra-only), so each packet gives one frame; an
/// interlaced one's two fields come woven together, row by row.
/// </summary>
/// <remarks>
/// Implemented from SMPTE RDD 36:2022 (https://pub.smpte.org/doc/rdd36/). RDD 36 qualifies an inverse transform's
/// accuracy rather than fixing its arithmetic; this decoder's follows FFmpeg's, found by measuring its output, so
/// that decoded frames are bit-exact with it. Alpha beside 4:2:2 is refused with <see cref="NotSupportedException"/>. The
/// document leaves the samples' bit depth to the decoder; here the frame's sampling decides it, where FFmpeg goes by the
/// container's sample entry (which says 4:4:4 for 4:4:4 frames, so the two agree).
/// </remarks>
public sealed class Rdd36Decoder : IVideoDecoder
{
    private readonly VideoFramePool _framePool = new();

    // The container's colour properties and aspect ratio, for what the frame header leaves unspecified; null without one.
    private readonly VideoStreamInfo? _stream;

    // One for the calling thread, and with Threads above 1 as many more as have been needed at once.
    private readonly ConcurrentBag<Rdd36SliceDecoder> _sliceDecoders = [];
    private readonly int _threads = 1;
    private WorkerThreads? _rowThreads;

    /// <summary>A decoder that knows nothing of the container: colour properties a frame's header leaves unspecified stay so.</summary>
    public Rdd36Decoder()
    {
    }

    /// <summary>
    /// A decoder for a container's stream: its colour properties are the frames' where a frame's header leaves them
    /// unspecified, and its sample aspect ratio where it has one.
    /// </summary>
    public Rdd36Decoder(VideoStreamInfo stream) => _stream = stream;

    /// <summary>
    /// How many threads decode a frame's macroblock rows at once, the calling one among them; the others are the decoder's
    /// own, and end at <see cref="Flush"/> or after two seconds without a frame. A frame's slices
    /// share nothing, so more threads decode a frame faster on more cores and give the same samples; the frame is
    /// whole when <see cref="Decode(Packet)"/> returns, so there is no more delay than with one. 1, the default, decodes on the calling
    /// thread, as WebAssembly in a browser needs.
    /// </summary>
    public int Threads
    {
        get => _threads;
        init => _threads = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "At least one thread is needed.");
    }

    /// <summary>
    /// Decodes one packet, a whole frame, so exactly one frame comes out; none for a <see cref="Packet.Discard"/>
    /// packet (which, every frame standing alone, is not decoded at all).
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is not an RDD 36 frame, or is damaged.</exception>
    /// <exception cref="NotSupportedException">An alpha channel beside 4:2:2 sampling, or a bitstream version after 1.</exception>
    public IReadOnlyList<VideoFrame> Decode(Packet packet)
    {
        if (packet.Discard)
        {
            return [];
        }

        var frame = Decode(packet.Data.Span, packet.Data);
        frame.Pts = packet.Pts;
        return [frame];
    }

    /// <summary>The decoder holds no frames back: none. Its threads end (<see cref="Threads"/>); a later packet starts new ones.</summary>
    public IReadOnlyList<VideoFrame> Flush()
    {
        _rowThreads?.Stop();
        return [];
    }

    /// <summary><see cref="Decode(Packet)"/>, as a completed task: the calling thread works until the frame is done.</summary>
    public ValueTask<IReadOnlyList<VideoFrame>> DecodeAsync(Packet packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(Decode(packet));
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<VideoFrame>> FlushAsync(CancellationToken cancellationToken = default) => new(Flush());

    /// <summary>
    /// Decodes one frame: frame_size, the 'icpf' identifier, the frame header and one picture, or two of an
    /// interlaced frame. Bytes after frame_size are ignored. Disposing the frame when done with it gives its planes back for a later frame.
    /// </summary>
    /// <exception cref="InvalidDataException">The data is not an RDD 36 frame, or is damaged.</exception>
    /// <exception cref="NotSupportedException">An alpha channel beside 4:2:2 sampling, or a bitstream version after 1.</exception>
    public VideoFrame Decode(ReadOnlySpan<byte> packet)
    {
        if (_threads == 1)
        {
            return Decode(packet, default);
        }

        // Other threads can't have the caller's span.
        var copy = ArrayPool<byte>.Shared.Rent(packet.Length);
        try
        {
            packet.CopyTo(copy);
            return Decode(packet, copy.AsMemory(0, packet.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    /// <param name="packet">The frame's data.</param>
    /// <param name="memory">The same for other threads, if there are any.</param>
    private VideoFrame Decode(ReadOnlySpan<byte> packet, ReadOnlyMemory<byte> memory)
    {
        var header = Rdd36FrameHeader.Parse(packet);
        if (header.AlphaChannelType != 0 && header.ChromaFormat != 3)
        {
            throw new NotSupportedException("RDD 36 frames with an alpha channel are supported with 4:4:4 sampling alone.");
        }

        // The frame's one picture, or its fields in the order they were taken (6.2): the top field has the odd row of an
        // odd height. Both pictures are checked against the data before a frame is allocated.
        bool interlaced = header.InterlaceMode != 0;
        bool topFirst = header.InterlaceMode == 1;
        int topHeight = (header.Height + 1) / 2;
        int bottomHeight = header.Height / 2;
        var first = packet[header.PictureOffset..header.FrameSize];
        var firstLayout = Rdd36PictureLayout.Read(first, header.Width, !interlaced ? header.Height : topFirst ? topHeight : bottomHeight);
        Rdd36PictureLayout secondLayout = default;
        if (interlaced)
        {
            // The second picture starts where the first's picture_size says (6.2.1).
            secondLayout = Rdd36PictureLayout.Read(first[firstLayout.Size..], header.Width, topFirst ? bottomHeight : topHeight);
        }

        var frame = _framePool.Rent(header.Width, header.Height, FormatOf(header));
        try
        {
            int second = header.PictureOffset + firstLayout.Size;
            if (interlaced)
            {
                DecodePicture(packet[header.PictureOffset..], Slice(memory, header.PictureOffset), new Rdd36Picture(firstLayout, header, frame, topFirst ? 0 : 1, 2));
                DecodePicture(packet[second..], Slice(memory, second), new Rdd36Picture(secondLayout, header, frame, topFirst ? 1 : 0, 2));
            }
            else
            {
                DecodePicture(packet[header.PictureOffset..], Slice(memory, header.PictureOffset), new Rdd36Picture(firstLayout, header, frame, 0, 1));
            }
        }
        catch
        {
            frame.Dispose();
            throw;
        }

        frame.PictureType = PictureType.I;
        frame.IsInterlaced = interlaced;
        frame.IsTopFieldFirst = topFirst;
        SetColor(frame, header);
        return frame;
    }

    /// <summary>
    /// The size a packet's frame header gives, read without decoding the frame, which decodes to exactly it: for a caller
    /// that refuses large frames before the decoder allocates their planes (the Thumbnails package).
    /// </summary>
    /// <exception cref="InvalidDataException">The packet does not start with a whole RDD 36 frame header, or the frame is cut short.</exception>
    /// <exception cref="NotSupportedException">A bitstream version after 1.</exception>
    internal static (int Width, int Height) FrameSize(ReadOnlySpan<byte> packet)
    {
        var header = Rdd36FrameHeader.Parse(packet);
        return (header.Width, header.Height);
    }

    /// <summary>The threads the decoder has beside its caller's, at work or waiting for a frame.</summary>
    internal int LiveThreads => _rowThreads?.Alive ?? 0;

    private static PixelFormat FormatOf(Rdd36FrameHeader header) =>
        header.ChromaFormat != 3 ? PixelFormat.Yuv422P10 : header.AlphaChannelType == 0 ? PixelFormat.Yuv444P12 : PixelFormat.Yuva444P12;

    /// <summary>
    /// The frame's colour properties and aspect ratio. A frame header's colour codes are those of ITU-T H.273 (the
    /// notes of 6.1.1); where a code is 0 or 2, both unknown/unspecified in RDD 36, the container's value stands, if
    /// the decoder has a stream. The range is limited (7.5.1: black at 64 and nominal peak at 940 of 10 bits). The
    /// aspect ratio is the container's where it has one (as ffprobe shows frames), else the header's
    /// aspect_ratio_information: square pixels, or the pixel shape that makes the picture 4:3 or 16:9.
    /// </summary>
    private void SetColor(VideoFrame frame, Rdd36FrameHeader header)
    {
        frame.ColorRange = ColorRange.Limited;
        frame.ColorPrimaries = Specified(header.ColorPrimaries) ? ColorCodes.PrimariesOf(header.ColorPrimaries) : _stream?.ColorPrimaries ?? ColorPrimaries.Unspecified;
        frame.ColorTransfer = Specified(header.TransferCharacteristic) ? ColorCodes.TransferOf(header.TransferCharacteristic) : _stream?.ColorTransfer ?? ColorTransfer.Unspecified;
        frame.ColorMatrix = Specified(header.MatrixCoefficients) ? ColorCodes.MatrixOf(header.MatrixCoefficients) : _stream?.ColorMatrix ?? ColorMatrix.Unspecified;
        frame.SampleAspectRatio = _stream is { SampleAspectRatio.Numerator: > 0 }
            ? _stream.SampleAspectRatio
            : header.AspectRatioInformation switch
            {
                1 => new Rational(1, 1),
                2 => ColorCodes.AspectRatio(4L * header.Height, 3L * header.Width),
                3 => ColorCodes.AspectRatio(16L * header.Height, 9L * header.Width),
                _ => new Rational(0, 1),
            };
    }

    private static bool Specified(int code) => code is not (0 or 2);

    // Nothing of no memory (one thread).
    private static ReadOnlyMemory<byte> Slice(ReadOnlyMemory<byte> memory, int start) => memory.IsEmpty ? memory : memory[start..];

    private void DecodePicture(ReadOnlySpan<byte> data, ReadOnlyMemory<byte> memory, Rdd36Picture picture)
    {
        int rows = picture.Layout.HeightInMacroblocks;
        if (_threads == 1 || rows == 1)
        {
            var decoder = TakeSliceDecoder();
            int at = picture.Layout.FirstSliceOffset;
            for (int row = 0; row < rows; row++)
            {
                at = decoder.DecodeRow(data, picture, row, at);
            }

            _sliceDecoders.Add(decoder);
            return;
        }

        var offsets = picture.RowOffsets(data);
        _rowThreads ??= new WorkerThreads("RDD 36 rows", TimeSpan.FromSeconds(2));
        int next = -1;
        object failure = new();
        int failedRow = int.MaxValue;
        ExceptionDispatchInfo? failed = null;
        _rowThreads.Run(DecodeRows, Math.Min(_threads, rows) - 1);
        failed?.Throw();

        // On each thread: a row at a time, whichever is next, so that none is left with several when the others are done.
        void DecodeRows()
        {
            var decoder = TakeSliceDecoder();
            int row;
            while ((row = Interlocked.Increment(ref next)) < rows)
            {
                try
                {
                    decoder.DecodeRow(memory.Span, picture, row, offsets[row]);
                }
                catch (Exception e)
                {
                    // No more rows; those above this one are done or being decoded, so the uppermost damaged row's
                    // exception, which one thread would have thrown, is among those caught.
                    Interlocked.Exchange(ref next, rows);
                    lock (failure)
                    {
                        if (row < failedRow)
                        {
                            failedRow = row;
                            failed = ExceptionDispatchInfo.Capture(e);
                        }
                    }
                }
            }

            _sliceDecoders.Add(decoder);
        }
    }

    private Rdd36SliceDecoder TakeSliceDecoder()
    {
        var decoder = _sliceDecoders.TryTake(out var used) ? used : new Rdd36SliceDecoder();
        decoder.Start();
        return decoder;
    }
}
