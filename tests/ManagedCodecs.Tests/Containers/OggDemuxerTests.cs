using System.Buffers.Binary;
using System.Globalization;
using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Containers;

/// <summary>
/// Ogg Opus (RFC 3533, RFC 7845): every samples/*.opus demuxed packet by packet against FFmpeg's (.packets.csv: pts,
/// dts, duration, size, MD5, and the skip-samples side data: the pre-skip on the first packet, the end's trim on the
/// last), and the cases libopus's files don't have, built from them: a damaged page, a packet over two pages, a stream
/// multiplexed beside another, a chained file, a file that isn't Opus.
/// </summary>
public class OggDemuxerTests
{
    private const string Sample = "opus-ogg-stereo.opus";

    public static TheoryData<string> Samples() =>
        new(TestSamples.WithReference(".packets.csv").Where(name => name.EndsWith(".opus", StringComparison.Ordinal)));

    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegPacketByPacket(string sampleName)
    {
        var expected = File.ReadAllLines(TestSamples.ReferenceOf(sampleName, ".packets.csv"));
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        Assert.IsType<OggDemuxer>(demuxer);
        var audio = demuxer.Audio!;
        Assert.Equal((CodecIds.Opus, 48000, new Rational(1, 48000)), (audio.Codec, audio.SampleRate, audio.TimeBase));
        Assert.Null(demuxer.Video);
        Assert.Equal("OpusHead"u8.ToArray(), audio.CodecPrivate[..8].ToArray());
        Assert.Equal(audio.CodecPrivate.Span[9], audio.Channels);

        var packets = demuxer.ReadPackets().ToList();
        Assert.Equal(expected.Length, packets.Count);
        Assert.Equal(expected.Length, audio.FrameCount);
        for (int i = 0; i < packets.Count; i++)
        {
            var f = expected[i].Split(',');
            bool skips = f.Length > 9 && f[7] == "Skip Samples";
            var p = packets[i];
            var want = (Pts: long.Parse(f[1], CultureInfo.InvariantCulture), Dts: long.Parse(f[2], CultureInfo.InvariantCulture), Duration: long.Parse(f[3], CultureInfo.InvariantCulture),
                Size: int.Parse(f[4], CultureInfo.InvariantCulture), Md5: f[6]["MD5:".Length..],
                Skip: skips ? int.Parse(f[8], CultureInfo.InvariantCulture) : 0, SkipEnd: skips ? int.Parse(f[9], CultureInfo.InvariantCulture) : 0);
            Assert.Equal(want, (p.Pts, p.Dts, p.Duration, p.Data.Length, FrameMd5.Hash(p.Data.Span), p.SkipSamples, p.SkipEndSamples));
            Assert.True(p.IsKeyframe);
        }

        Assert.Equal(packets.Select(p => (p.Pts, p.Size())), ((OggDemuxer)demuxer).ReadPacketInfo().Select(p => (p.Pts, p.Size)));
    }

    [Fact]
    public void ACrcOfTheRfcsDefinition()
    {
        // RFC 3533 6: CRC-32 with polynomial 0x04C11DB7, direct (not reflected), from 0, no final XOR; the CRC field
        // counts as zero. Against a bit-by-bit computation of the same.
        var random = new Random(3533);
        for (int n = 0; n < 50; n++)
        {
            var page = new byte[random.Next(27, 600)];
            random.NextBytes(page);
            uint expected = 0;
            for (int i = 0; i < page.Length; i++)
            {
                expected ^= (uint)(i is >= 22 and < 26 ? 0 : page[i]) << 24;
                for (int bit = 0; bit < 8; bit++)
                {
                    expected = (expected & 0x80000000) != 0 ? (expected << 1) ^ 0x04C11DB7 : expected << 1;
                }
            }

            Assert.Equal(expected, OggDemuxer.Crc(page));
        }

        // And every page of libopus's file carries its own.
        if (Available())
        {
            foreach (var (offset, length) in Pages(File.ReadAllBytes(TestSamples.PathOf(Sample))))
            {
                var page = File.ReadAllBytes(TestSamples.PathOf(Sample)).AsSpan(offset, length);
                Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(page[22..]), OggDemuxer.Crc(page));
            }
        }
    }

    [Fact]
    public void ADamagedPageIsSkippedWithItsPackets()
    {
        if (!Available())
        {
            return;
        }

        var file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        var pages = Pages(file);
        var whole = Packets(file);

        // A byte of the fourth page's body changed: its CRC no longer holds, and its packets are gone.
        var (offset, length) = pages[3];
        file[offset + length - 1] ^= 0xFF;
        int segments = file[offset + 26];
        int completed = 0;
        for (int i = 0; i < segments; i++)
        {
            completed += file[offset + 27 + i] < 255 ? 1 : 0;
        }

        var damaged = Packets(file);
        Assert.Equal(whole.Count - completed, damaged.Count);
        Assert.Equal(whole.Take(damaged.Count / 2).Select(p => p.Data.ToArray()), damaged.Take(damaged.Count / 2).Select(p => p.Data.ToArray()));
    }

    [Fact]
    public void APacketOverTwoPagesIsWhole()
    {
        if (!Available())
        {
            return;
        }

        // The audio pages rewritten with a page per lacing segment of 100 bytes at most: most packets then span pages.
        var file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        var packets = Packets(file);
        var split = Repage(file, 100);
        Assert.True(Pages(split).Count > Pages(file).Count * 3);
        var again = Packets(split);
        Assert.Equal(packets.Select(p => (p.Pts, p.Duration, p.SkipSamples, p.SkipEndSamples)), again.Select(p => (p.Pts, p.Duration, p.SkipSamples, p.SkipEndSamples)));
        Assert.Equal(packets.Select(p => p.Data.ToArray()), again.Select(p => p.Data.ToArray()));
    }

    [Fact]
    public void AChainedFileIsRefused()
    {
        if (!Available())
        {
            return;
        }

        var file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        var chained = file.Concat(File.ReadAllBytes(TestSamples.PathOf("opus-ogg-mono.opus"))).ToArray();
        var e = Assert.Throws<NotSupportedException>(() => Demuxer.Open(new MemoryStream(chained)));
        Assert.Contains("chained", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOggFileOfAnotherCodecIsRefused()
    {
        // A first page whose packet is a Vorbis identification header.
        var page = Page(2, 0, 7, 0, [[0x01, .. "vorbis"u8.ToArray(), .. new byte[23]]]);
        var e = Assert.Throws<NotSupportedException>(() => Demuxer.Open(new MemoryStream(page)));
        Assert.Contains("Opus", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherStreamBesideTheOpusOneIsSkipped()
    {
        if (!Available())
        {
            return;
        }

        // Another stream's first page before the Opus one's, and one of its pages between each of the Opus stream's.
        var file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        var packets = Packets(file);
        using var muxed = new MemoryStream();
        muxed.Write(Page(2, 0, 99, 0, [[.. "OtherHdr"u8.ToArray(), 1, 2, 3]]));
        uint sequence = 1;
        foreach (var (offset, length) in Pages(file))
        {
            muxed.Write(file.AsSpan(offset, length));
            muxed.Write(Page(0, 0, 99, sequence++, [[9, 9, 9]]));
        }

        var again = Packets(muxed.ToArray());
        Assert.Equal(packets.Select(p => p.Data.ToArray()), again.Select(p => p.Data.ToArray()));
        Assert.Equal(packets.Select(p => p.Pts), again.Select(p => p.Pts));
    }

    [Fact]
    public void SeeksToThePacketAtOrBeforeATime()
    {
        if (!Available())
        {
            return;
        }

        using var demuxer = OggDemuxer.Open(TestSamples.PathOf(Sample));
        var all = demuxer.ReadPackets().ToList();
        demuxer.Seek(all[10].Pts + 5, 0);
        var from = demuxer.ReadPackets().ToList();
        Assert.Equal(all[10].Pts, from[0].Pts);
        Assert.Equal(all.Count - 10, from.Count);
        demuxer.Seek(-100_000, 0);
        Assert.Equal(all.Count, demuxer.ReadPackets().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => demuxer.Seek(0, 1));
    }

    private static bool Available() => TestSamples.Directory is not null && File.Exists(TestSamples.PathOf(Sample));

    private static List<Packet> Packets(byte[] file)
    {
        using var demuxer = Demuxer.Open(new MemoryStream(file));
        return [.. demuxer.ReadPackets()];
    }

    // Each page's offset and length.
    private static List<(int Offset, int Length)> Pages(byte[] file)
    {
        var pages = new List<(int, int)>();
        for (int at = 0; at + 27 <= file.Length;)
        {
            int segments = file[at + 26];
            int length = 27 + segments;
            for (int i = 0; i < segments; i++)
            {
                length += file[at + 27 + i];
            }

            pages.Add((at, length));
            at += length;
        }

        return pages;
    }

    // A page of the given header type, granule position, serial and sequence holding whole packets.
    private static byte[] Page(int flags, long granule, uint serial, uint sequence, byte[][] packets)
    {
        var lacing = new List<byte>();
        foreach (var packet in packets)
        {
            int left = packet.Length;
            while (left >= 255)
            {
                lacing.Add(255);
                left -= 255;
            }

            lacing.Add((byte)left);
        }

        return Assemble(flags, granule, serial, sequence, [.. lacing], [.. packets.SelectMany(p => p)]);
    }

    private static byte[] Assemble(int flags, long granule, uint serial, uint sequence, byte[] lacing, byte[] body)
    {
        var page = new byte[27 + lacing.Length + body.Length];
        "OggS"u8.CopyTo(page);
        page[5] = (byte)flags;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = (byte)lacing.Length;
        lacing.CopyTo(page, 27);
        body.CopyTo(page, 27 + lacing.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), OggDemuxer.Crc(page));
        return page;
    }

    /// <summary>
    /// The file with its audio pages (after the first two, the headers' own) rewritten: the same packets, cut into pages
    /// of at most <paramref name="maxBody"/> bytes, each page's granule position the samples through the last packet it
    /// ends (-1 where it ends none), the last page marked as the stream's end.
    /// </summary>
    private static byte[] Repage(byte[] file, int maxBody)
    {
        var pages = Pages(file);
        using var demuxer = Demuxer.Open(new MemoryStream(file));
        var packets = demuxer.ReadPackets().ToList();
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(14));
        long lastGranule = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pages[^1].Offset + 6));
        int preSkip = BinaryPrimitives.ReadUInt16LittleEndian(demuxer.Audio!.CodecPrivate.Span[10..]);

        using var output = new MemoryStream();
        output.Write(file.AsSpan(0, pages[1].Offset + pages[1].Length)); // OpusHead and OpusTags
        uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pages[1].Offset + 18)) + 1;

        // Every packet's lacing values, then pages of whole segments up to the size.
        var segments = new List<(byte Lace, int Packet)>();
        for (int p = 0; p < packets.Count; p++)
        {
            int left = packets[p].Data.Length;
            while (left >= 255)
            {
                segments.Add((255, p));
                left -= 255;
            }

            segments.Add(((byte)left, p));
        }

        var bodies = packets.SelectMany(p => p.Data.ToArray()).ToArray();
        int bodyAt = 0;
        bool continued = false;
        for (int s = 0; s < segments.Count;)
        {
            var lacing = new List<byte>();
            int size = 0;
            int lastEnded = -1;
            while (s < segments.Count && lacing.Count < 255 && (lacing.Count == 0 || size + segments[s].Lace <= maxBody))
            {
                lacing.Add(segments[s].Lace);
                size += segments[s].Lace;
                if (segments[s].Lace < 255)
                {
                    lastEnded = segments[s].Packet;
                }

                s++;
            }

            long granule = lastEnded < 0 ? -1 : packets[lastEnded].Pts + preSkip + packets[lastEnded].Duration + packets[lastEnded].SkipEndSamples;
            int flags = (continued ? 1 : 0) | (s == segments.Count ? 4 : 0);
            if (s == segments.Count)
            {
                granule = lastGranule;
            }

            output.Write(Assemble(flags, granule, serial, sequence++, [.. lacing], bodies.AsSpan(bodyAt, size).ToArray()));
            bodyAt += size;
            continued = lacing[^1] == 255;
        }

        return output.ToArray();
    }
}

internal static class PacketSize
{
    public static int Size(this Packet packet) => packet.Data.Length;
}
