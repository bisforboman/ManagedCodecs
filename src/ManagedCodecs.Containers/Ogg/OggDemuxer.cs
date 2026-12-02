using System.Buffers.Binary;

namespace ManagedCodecs.Containers;

/// <summary>
/// Ogg files of Opus (RFC 3533's pages, RFC 7845's Opus mapping: the usual .opus file): one audio stream, a packet per
/// Opus packet, at 48 kHz (docs/decisions/2026-11-29-opus-decoder.md, slice 5).
/// </summary>
/// <remarks>
/// <para>
/// The first logical stream whose first packet is an <c>OpusHead</c> is read; other streams multiplexed beside it are
/// skipped. <see cref="AudioStreamInfo.CodecPrivate"/> is that <c>OpusHead</c> (with its channel mapping table, for
/// <c>OpusDecoder</c>); the <c>OpusTags</c> packets after it are read past. A chained file (another stream starting after
/// the first has ended) and an Ogg file with no Opus stream throw <see cref="NotSupportedException"/>.
/// </para>
/// <para>
/// Timestamps are in samples at 48 kHz, as FFmpeg's: the first page with audio places its packets back from its granule
/// position (each packet's duration read from its TOC byte, RFC 6716 3.1; from 0 where that page is the stream's last),
/// and the pre-skip is taken off, so the first
/// packet starts at minus the pre-skip and drops it (<see cref="Packet.SkipSamples"/>). The last page's granule
/// position cuts its last packet (<see cref="Packet.SkipEndSamples"/>, the duration shortened by as much). A page whose
/// CRC is wrong is skipped (and the packets it carried a part of), as FFmpeg resynchronizes.
/// </para>
/// </remarks>
public sealed class OggDemuxer : IDemuxer
{
    private const int HeaderSize = 27;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;

    // Each packet's byte ranges (a packet can span pages) and its description.
    private readonly List<(long Position, int Length)> _ranges = [];
    private readonly List<(int FirstRange, int Ranges, PacketInfo Info)> _packets = [];

    // The first packet a read gives: 0 until a Seek moves it.
    private int _start;

    /// <summary>Reads the file's pages (and finds every packet); packets are read from the stream later, by <see cref="ReadPackets"/>.</summary>
    /// <param name="stream">A seekable stream holding the file.</param>
    /// <param name="leaveOpen">Whether <see cref="Dispose"/> leaves <paramref name="stream"/> open.</param>
    /// <exception cref="ArgumentException">The stream is not seekable.</exception>
    /// <exception cref="InvalidDataException">The file is not Ogg, or its Opus headers are malformed.</exception>
    /// <exception cref="NotSupportedException">No stream is Opus, or the file is chained.</exception>
    public OggDemuxer(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            throw new ArgumentException("The stream must be seekable.", nameof(stream));
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
        try
        {
            Audio = Scan();
        }
        catch (Exception e)
        {
            if (!Malformed.IsMalformedInput(e))
            {
                throw;
            }

            throw Malformed.Wrap(e, "Ogg");
        }
    }

    /// <summary>Always null: an Ogg Opus file is audio only.</summary>
    public VideoStreamInfo? Video => null;

    /// <summary>The Opus stream: 48 kHz, the channels and <c>OpusHead</c> its first packet gives.</summary>
    public AudioStreamInfo Audio { get; }

    /// <summary>Opens the file at <paramref name="path"/>, which the demuxer disposes with itself.</summary>
    public static OggDemuxer Open(string path) => new(File.OpenRead(path));

    /// <inheritdoc cref="OggDemuxer"/>
    public IEnumerable<Packet> ReadPackets() => ReadSteps.Run(_stream, Steps(), "Ogg");

    /// <inheritdoc cref="AviDemuxer.ReadPacketsAsync"/>
    public IAsyncEnumerable<Packet> ReadPacketsAsync(CancellationToken cancellationToken = default) => ReadSteps.RunAsync(_stream, Steps(), "Ogg", cancellationToken);

    /// <summary>
    /// The packets <see cref="ReadPackets"/> gives, in its order and with its values, without their data: from the pages
    /// read when the file was opened, with no read of the file.
    /// </summary>
    public IEnumerable<PacketInfo> ReadPacketInfo() => _packets.Skip(_start).Select(p => p.Info);

    /// <inheritdoc/>
    /// <remarks>
    /// Every packet is a keyframe: reading starts at the last packet whose pts is at or before <paramref name="pts"/> (in
    /// samples), among those found when opening, with no read of the file; before the first at the first, past the last
    /// at the last. The packets keep their times and sequence numbers from the file's start. Opus decodes best from a
    /// little before (RFC 7845 4.6: 80 ms of pre-roll); that is the caller's choice.
    /// </remarks>
    public void Seek(long pts, int streamIndex)
    {
        if (streamIndex != Audio.StreamIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(streamIndex), streamIndex, "An Ogg Opus file has one stream, of index 0.");
        }

        int start = 0;
        for (int i = 0; i < _packets.Count && _packets[i].Info.Pts <= pts; i++)
        {
            start = i;
        }

        _start = start;
    }

    /// <summary>Disposes the stream, unless the demuxer was made to leave it open.</summary>
    public void Dispose()
    {
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    /// <summary>
    /// The Ogg CRC-32 of RFC 3533 6 (polynomial 0x04C11DB7, not reflected, starting at 0, no final XOR), over a page with
    /// its CRC field taken as zero.
    /// </summary>
    internal static uint Crc(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        for (int i = 0; i < page.Length; i++)
        {
            byte b = i is >= 22 and < 26 ? (byte)0 : page[i];
            crc = (crc << 8) ^ CrcTable[(int)((crc >> 24) ^ b)];
        }

        return crc;
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint r = i << 24;
            for (int bit = 0; bit < 8; bit++)
            {
                r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
            }

            table[i] = r;
        }

        return table;
    }

    // Each packet's reads (one a page it spans) and the packet.
    private IEnumerable<ReadStep> Steps()
    {
        for (int i = _start; i < _packets.Count; i++)
        {
            var (first, count, info) = _packets[i];
            var data = new byte[info.Size];
            int at = 0;
            for (int r = first; r < first + count; r++)
            {
                var (position, length) = _ranges[r];
                yield return ReadStep.Read(position, data.AsMemory(at, length));
                at += length;
            }

            yield return ReadStep.Yield(new Packet(info.StreamIndex, info.Sequence, data, info.IsKeyframe, info.Dts, info.Pts, info.Duration, info.SkipSamples)
            {
                SkipEndSamples = info.SkipEndSamples,
            });
        }
    }

    /// <summary>Reads every page: the Opus stream's headers, then its packets' byte ranges and times (the class's remarks).</summary>
    private AudioStreamInfo Scan()
    {
        uint? serial = null;
        bool ended = false;
        byte[]? head = null;
        int headers = 0; // header packets seen: OpusHead, then OpusTags
        var pending = new List<(long Position, int Length)>(); // the packet being put together
        bool pendingBroken = false;
        var audio = new List<(int FirstRange, int Ranges, int Size, int Samples)>();
        long? firstGranule = null;
        int firstPageAudio = 0;
        long lastGranule = -1;
        uint expectedSequence = 0;
        bool anyPage = false;
        var buffer = new byte[HeaderSize + 255 + (255 * 255)];

        long pos = 0;
        long length = _stream.Length;
        while (pos + HeaderSize <= length)
        {
            _stream.Position = pos;
            var header = buffer.AsSpan(0, HeaderSize);
            _stream.ReadExactly(header);
            if (!header[..4].SequenceEqual("OggS"u8) || header[4] != 0)
            {
                // Not a page here: resynchronize at the next capture pattern.
                long next = FindCapture(pos + 1);
                if (next < 0)
                {
                    break;
                }

                pos = next;
                continue;
            }

            int segments = header[26];
            int lacingEnd = HeaderSize + segments;
            if (pos + lacingEnd > length)
            {
                break;
            }

            _stream.ReadExactly(buffer.AsSpan(HeaderSize, segments));
            int bodyLength = 0;
            for (int i = 0; i < segments; i++)
            {
                bodyLength += buffer[HeaderSize + i];
            }

            if (pos + lacingEnd + bodyLength > length)
            {
                break; // a page cut short at the end of the file
            }

            _stream.ReadExactly(buffer.AsSpan(lacingEnd, bodyLength));
            var page = buffer.AsSpan(0, lacingEnd + bodyLength);
            if (Crc(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))
            {
                // A damaged page: skipped, with the packet it continued.
                long next = FindCapture(pos + 1);
                pendingBroken = pending.Count > 0;
                if (next < 0)
                {
                    break;
                }

                pos = next;
                continue;
            }

            anyPage = true;
            int flags = page[5];
            long granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
            uint pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(page[18..]);
            bool bos = (flags & 2) != 0;
            if (serial is null)
            {
                if (bos && page.Length > lacingEnd + 8 && page.Slice(lacingEnd, 8).SequenceEqual("OpusHead"u8))
                {
                    serial = pageSerial;
                    expectedSequence = sequence;
                }
                else if (!bos)
                {
                    throw new NotSupportedException("An Ogg file whose streams start with no Opus one is not supported.");
                }
            }
            else if (bos && ended)
            {
                throw new NotSupportedException("A chained Ogg file (another stream after the first has ended) is not supported.");
            }

            if (pageSerial != serial)
            {
                pos += page.Length;
                continue;
            }

            if (sequence != expectedSequence || ((flags & 1) == 0 && pending.Count > 0))
            {
                // A page was lost (or a packet left unfinished): the packet it continued is lost too.
                pendingBroken = pending.Count > 0;
            }

            expectedSequence = sequence + 1;
            if ((flags & 1) != 0 && pending.Count == 0)
            {
                pendingBroken = true; // continues a packet whose start never came
            }

            if ((flags & 1) == 0)
            {
                pending.Clear();
                pendingBroken = false;
            }

            // The packets the page completes (a lacing value below 255 ends one).
            long bodyStart = pos + lacingEnd;
            int segmentStart = 0;
            int pageAudio = 0;
            for (int i = 0; i < segments; i++)
            {
                int lace = page[HeaderSize + i];
                if (lace == 255 && i < segments - 1)
                {
                    continue;
                }

                int size = 0;
                for (int k = segmentStart; k <= i; k++)
                {
                    size += page[HeaderSize + k];
                }

                if (size > 0)
                {
                    pending.Add((bodyStart + SegmentOffset(page, segmentStart), size));
                }

                segmentStart = i + 1;
                if (lace == 255)
                {
                    break; // the last segment is full: the packet goes on in the next page
                }

                if (!pendingBroken)
                {
                    if (headers == 0)
                    {
                        head = ReadRanges(pending);
                        if (head.Length < 19 || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8) || head[8] >> 4 != 0)
                        {
                            throw new InvalidDataException("An OpusHead is too short or of an unknown version (RFC 7845 5.1).");
                        }

                        headers = 1;
                    }
                    else if (headers == 1)
                    {
                        headers = 2; // OpusTags, read past
                    }
                    else
                    {
                        int packetSize = pending.Sum(r => r.Length);
                        int samples = Samples(ReadFirstBytes(pending));
                        audio.Add((_ranges.Count, pending.Count, packetSize, samples));
                        _ranges.AddRange(pending);
                        pageAudio++;
                    }
                }

                pending.Clear();
                pendingBroken = false;
            }

            if (pageAudio > 0)
            {
                if (firstGranule is null && granule >= 0)
                {
                    // FFmpeg counts back from the first page's granule position only where that page isn't the last
                    // (an end-of-stream page's position is the trimmed end): a stream of one page starts at 0.
                    firstGranule = (flags & 4) != 0 ? audio.Count == 0 ? 0 : SumSamples(audio) : granule;
                    firstPageAudio = audio.Count;
                }

                if (granule >= 0)
                {
                    lastGranule = granule;
                }
            }

            if ((flags & 4) != 0)
            {
                ended = true;
            }

            pos += page.Length;
        }

        if (!anyPage)
        {
            throw new InvalidDataException("Not an Ogg file.");
        }

        if (head is null)
        {
            throw new NotSupportedException("An Ogg file with no Opus stream is not supported.");
        }

        int preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
        int channels = head[9];

        // The first page with audio places its packets back from its granule position; the pre-skip comes off.
        long time = 0;
        if (firstGranule is { } granuleStart)
        {
            long before = 0;
            for (int i = 0; i < firstPageAudio; i++)
            {
                before += audio[i].Samples;
            }

            time = granuleStart - before;
        }

        for (int i = 0; i < audio.Count; i++)
        {
            var (first, ranges, size, samples) = audio[i];
            long pts = time - preSkip;
            long duration = samples;
            int skipEnd = 0;
            if (i == audio.Count - 1 && ended && lastGranule >= 0 && time + samples > lastGranule)
            {
                // The last page's granule position ends the stream inside its last packet.
                skipEnd = (int)Math.Min(samples, time + samples - lastGranule);
                duration = samples - skipEnd;
            }

            var info = new PacketInfo(0, i, size, IsKeyframe: true, pts, pts, duration, i == 0 ? preSkip : 0) { SkipEndSamples = skipEnd };
            _packets.Add((first, ranges, info));
            time += samples;
        }

        return new AudioStreamInfo(CodecIds.Opus, 48000, channels, audio.Count, new Rational(1, 48000), head, 0);
    }

    private static long SumSamples(List<(int FirstRange, int Ranges, int Size, int Samples)> audio) => audio.Sum(a => (long)a.Samples);

    // Where the page's segment starts in its body.
    private static int SegmentOffset(ReadOnlySpan<byte> page, int segment)
    {
        int offset = 0;
        for (int i = 0; i < segment; i++)
        {
            offset += page[HeaderSize + i];
        }

        return offset;
    }

    private byte[] ReadRanges(List<(long Position, int Length)> ranges)
    {
        var data = new byte[ranges.Sum(r => r.Length)];
        int at = 0;
        foreach (var (position, length) in ranges)
        {
            _stream.Position = position;
            _stream.ReadExactly(data, at, length);
            at += length;
        }

        return data;
    }

    // A packet's first two bytes (the TOC byte and a code 3 packet's frame count), or fewer.
    private byte[] ReadFirstBytes(List<(long Position, int Length)> ranges)
    {
        var bytes = new byte[Math.Min(2, ranges.Sum(r => r.Length))];
        int at = 0;
        foreach (var (position, length) in ranges)
        {
            if (at == bytes.Length)
            {
                break;
            }

            int take = Math.Min(length, bytes.Length - at);
            _stream.Position = position;
            _stream.ReadExactly(bytes, at, take);
            at += take;
        }

        return bytes;
    }

    /// <summary>An Opus packet's samples at 48 kHz from its TOC byte (RFC 6716 3.1, 3.2): 0 for one too short to say.</summary>
    private static int Samples(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 1)
        {
            return 0;
        }

        int config = packet[0] >> 3;
        int frame = config switch
        {
            < 12 => (config & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 }, // SILK: 10, 20, 40, 60 ms
            < 16 => (config & 1) == 0 ? 480 : 960, // hybrid: 10, 20 ms
            _ => 120 << (config & 3), // CELT: 2.5, 5, 10, 20 ms
        };
        int frames = (packet[0] & 3) switch
        {
            0 => 1,
            1 or 2 => 2,
            _ => packet.Length > 1 ? packet[1] & 0x3F : 0,
        };
        return frame * frames;
    }

    // The next "OggS" at or after `from`, or -1.
    private long FindCapture(long from)
    {
        var chunk = new byte[4096];
        for (long at = from; at < _stream.Length; at += chunk.Length - 3)
        {
            _stream.Position = at;
            int read = _stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);
            int found = chunk.AsSpan(0, read).IndexOf("OggS"u8);
            if (found >= 0)
            {
                return at + found;
            }

            if (read < chunk.Length)
            {
                break;
            }
        }

        return -1;
    }
}
