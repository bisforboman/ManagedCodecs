using System.Buffers.Binary;
using System.Text;
using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Containers;

public class AviDemuxerTests
{
    [Fact]
    public void ReadsHeaderAndVideoPackets()
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi()));

        Assert.Equal("MJPG", demuxer.Video.Codec);
        Assert.Equal(32, demuxer.Video.Width);
        Assert.Equal(16, demuxer.Video.Height);
        Assert.Equal(25.0, demuxer.Video.FramesPerSecond, precision: 6);
        Assert.Equal(2, demuxer.Video.FrameCount);
        Assert.Equal(new Rational(1, 25), demuxer.Video.TimeBase);

        var all = demuxer.ReadPackets().ToList();
        var packets = all.Where(p => p.StreamIndex == 0).ToList();

        // The audio chunk between them: a packet of the audio stream (a WAVEFORMATEX of zeros: format tag 0).
        Assert.Equal(new[] { 0, 1, 0 }, all.Select(p => p.StreamIndex));
        Assert.Equal("0x0000", demuxer.Audio!.Codec);
        Assert.Equal(new byte[] { 9, 9 }, all[1].Data.ToArray());

        Assert.Equal(2, packets.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, packets[0].Data.ToArray());          // odd size: padding skipped
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, packets[1].Data.ToArray());       // inside a 'rec ' list
        Assert.Equal(new long[] { 0, 1 }, packets.Select(p => p.Sequence).ToArray());
        Assert.Equal(new long[] { 0, 1 }, packets.Select(p => p.Pts).ToArray());
    }

    /// <summary>
    /// The FourCCs FFmpeg's AVI demuxer reads as MJPEG (each checked with `ffmpeg -c copy -tag:v X` and ffprobe), in any
    /// case as it matches them; others are left as they are. samples/mjpeg-fourcc-dmb1.avi decodes one against FFmpeg.
    /// </summary>
    [Theory]
    [InlineData("MJPG", "MJPG")]
    [InlineData("mjpg", "MJPG")]
    [InlineData("AVI1", "MJPG")]
    [InlineData("dmb1", "MJPG")]
    [InlineData("JPGL", "MJPG")]
    [InlineData("LJPG", "MJPG")]
    [InlineData("IJPG", "MJPG")]
    [InlineData("ACDV", "MJPG")]
    [InlineData("QIVG", "MJPG")]
    [InlineData("SLMJ", "MJPG")]
    [InlineData("CJPG", "MJPG")]
    [InlineData("jpeg", "MJPG")]
    [InlineData("MMJP", "MJPG")]
    [InlineData("MVJP", "MJPG")]
    [InlineData("mjpa", "MJPG")]
    [InlineData("MJPB", "MJPB")] // MJPEG-B, another codec
    [InlineData("XVID", "XVID")]
    public void MapsMjpegFourCCs(string fourCC, string codec)
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(fourCC: fourCC)));
        Assert.Equal(codec, demuxer.Video.Codec);
    }

    /// <summary>The FourCCs ffprobe reads as MPEG-2 (mpeg2-avi decodes one against FFmpeg); those that say MPEG-1 are left alone.</summary>
    [Theory]
    [InlineData("mpg2", CodecIds.Mpeg2)]
    [InlineData("MPG2", CodecIds.Mpeg2)]
    [InlineData("MPEG", CodecIds.Mpeg2)]
    [InlineData("hdv2", CodecIds.Mpeg2)]
    [InlineData("xdva", CodecIds.Mpeg2)]
    [InlineData("xd5b", CodecIds.Mpeg2)]
    [InlineData("mx5p", CodecIds.Mpeg2)]
    [InlineData("AVmp", CodecIds.Mpeg2)]
    [InlineData("DVR ", CodecIds.Mpeg2)]
    [InlineData("\u0002\0\0\u0010", CodecIds.Mpeg2)]
    [InlineData("mpg1", "mpg1")]
    [InlineData("PIM1", "PIM1")]
    [InlineData("xdvg", "xdvg")]
    public void MapsMpeg2FourCCs(string fourCC, string codec)
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(fourCC: fourCC)));
        Assert.Equal(codec, demuxer.Video.Codec);
    }

    /// <summary>
    /// An empty video chunk is a dropped frame: no packet comes out for it, but it takes its tick, as in FFmpeg, so the
    /// packets after it are a frame later.
    /// </summary>
    [Fact]
    public void CountsAnEmptyChunkAsADroppedFrame()
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(dropFrame: true)));

        var packets = demuxer.ReadPackets().Where(p => p.StreamIndex == demuxer.Video.StreamIndex).ToList();

        Assert.Equal(2, packets.Count);
        Assert.Equal(new long[] { 0, 1 }, packets.Select(p => p.Sequence).ToArray());
        Assert.Equal(new long[] { 0, 2 }, packets.Select(p => p.Pts).ToArray());
        Assert.Equal(new long[] { 0, 2 }, packets.Select(p => p.Dts).ToArray());
    }

    /// <summary>
    /// The sample for it really has the empty chunk (its pts, against FFmpeg's, are checked by the MJPEG conformance
    /// tests): a muxer that stops writing one would leave them nothing to catch.
    /// </summary>
    [Fact]
    public void DroppedFrameSampleHasAGap()
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("avi-dropped-frame.avi")))
        {
            return;
        }

        using var demuxer = AviDemuxer.Open(TestSamples.PathOf("avi-dropped-frame.avi"));
        var pts = demuxer.ReadPackets().Where(p => p.StreamIndex == demuxer.Video.StreamIndex).Select(p => p.Pts).ToList();

        Assert.True(pts.Count < pts[^1] + 1, $"No pts gap in {pts.Count} packets.");
    }

    public static TheoryData<string> Samples() =>
        new(TestSamples.WithReference(".framemd5").Where(name => name.EndsWith(".avi", StringComparison.Ordinal)));

    /// <summary>
    /// <see cref="AviDemuxer.ReadPacketInfo"/> gives <see cref="AviDemuxer.ReadPackets"/>'s packets (whose frames and
    /// timestamps the MJPEG conformance tests check against FFmpeg's) without their data, in the same order: its walk
    /// through the 'movi' list reads only chunk headers, 8 bytes each.
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void PacketInfo_IsThePacketsWithoutData(string sampleName)
    {
        using var stream = new ReadCountingStream(File.ReadAllBytes(TestSamples.PathOf(sampleName)));
        using var demuxer = new AviDemuxer(stream);
        var expected = demuxer.ReadPackets().Select(ReadCountingStream.InfoOf).ToList();

        stream.Reads.Clear();
        Assert.Equal(expected, demuxer.ReadPacketInfo());
        Assert.NotEmpty(stream.Reads);

        // CBR MP3's frames are found in its data, which is read too.
        if (demuxer.Audio is not { Codec: CodecIds.Mp3 } audio || audio.TimeBase != new Rational(1, audio.SampleRate))
        {
            Assert.All(stream.Reads, count => Assert.Equal(8, count));
        }
    }

    /// <summary>The packets without their data from a hand-built file: an odd-sized chunk, a 'rec ' list and a dropped frame.</summary>
    [Fact]
    public void PacketInfo_OfTinyAvi()
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(dropFrame: true)));
        Assert.Equal(demuxer.ReadPackets().Select(ReadCountingStream.InfoOf), demuxer.ReadPacketInfo());
        Assert.Equal(new long[] { 0, 2 }, demuxer.ReadPacketInfo().Where(p => p.StreamIndex == demuxer.Video.StreamIndex).Select(p => p.Pts));
    }

    /// <summary>
    /// MP3 in the CBR layout is re-split into whole frames, and bytes that start no frame are skipped, as FFmpeg's parser
    /// resynchronizes: four junk bytes put before the first audio chunk's data leave the frames as they were.
    /// </summary>
    [Fact]
    public void CbrMp3_SkipsBytesThatStartNoFrame()
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("avi-mjpeg-mp3-cbr.avi")))
        {
            return;
        }

        var file = File.ReadAllBytes(TestSamples.PathOf("avi-mjpeg-mp3-cbr.avi"));
        List<byte[]> Frames(byte[] data)
        {
            using var demuxer = new AviDemuxer(new MemoryStream(data));
            Assert.Equal(new Rational(1, demuxer.Audio!.SampleRate), demuxer.Audio.TimeBase); // the re-split layout
            return [.. demuxer.ReadPackets().Where(p => p.StreamIndex == demuxer.Audio.StreamIndex).Select(p => p.Data.ToArray())];
        }

        // The junk goes after the first '01wb' chunk's header in the 'movi' list (the header's 'indx' names the id too);
        // that chunk, the list and the RIFF grow by 4.
        int movi = file.AsSpan().IndexOf("movi"u8) - 8;
        int chunk = file.AsSpan(movi).IndexOf("01wb"u8) + movi;
        byte[] junk = [0xFF, 0x00, 0x12, 0x34];
        byte[] patched = [.. file.AsSpan(0, chunk + 8), .. junk, .. file.AsSpan(chunk + 8)];
        foreach (int sizeAt in new[] { 4, movi + 4, chunk + 4 })
        {
            BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(sizeAt), BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(sizeAt)) + 4);
        }

        var expected = Frames(file);
        var actual = Frames(patched);
        Assert.True(expected.Count > 10, "Too few frames to tell.");
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }

    /// <summary>
    /// Audio with a dwSampleSize, as FFmpeg's AVI demuxer cuts it (each case checked with ffprobe on an FFmpeg AVI whose
    /// PCM chunks were merged: FFmpeg's muxer writes chunks of 1024 samples, so no sample shows it): a chunk in pieces of
    /// 1024 blocks below 32 bytes a block, of one block from 32 bytes up, whole at 1 byte; each piece timed by all the
    /// bytes before it over dwSampleSize, rounded down (after two chunks of 1001 bytes at 2 bytes a block: 1001, not
    /// 1000), and lasting its own bytes over it. Empty chunks give nothing, and with a dwSampleSize of 0 (a packet a
    /// chunk, a tick each) take no tick either.
    /// </summary>
    [Theory]
    [InlineData(0, new[] { 2, 0, 3 }, new long[] { 2, 3 }, new long[] { 0, 1 }, new long[] { 1, 1 })]
    [InlineData(2, new[] { 5001, 0, 1001 }, new long[] { 2048, 2048, 905, 1001 }, new long[] { 0, 1024, 2048, 2500 }, new long[] { 1024, 1024, 452, 500 })]
    [InlineData(2, new[] { 1001, 1001, 1001 }, new long[] { 1001, 1001, 1001 }, new long[] { 0, 500, 1001 }, new long[] { 500, 500, 500 })]
    [InlineData(12, new[] { 30001 }, new long[] { 12288, 12288, 5425 }, new long[] { 0, 1024, 2048 }, new long[] { 1024, 1024, 452 })]
    [InlineData(32, new[] { 96 }, new long[] { 32, 32, 32 }, new long[] { 0, 1, 2 }, new long[] { 1, 1, 1 })]
    [InlineData(1, new[] { 5000, 3 }, new long[] { 5000, 3 }, new long[] { 0, 5000 }, new long[] { 5000, 3 })]
    public void CutsAudioChunksAsFfmpeg(int sampleSize, int[] chunks, long[] sizes, long[] pts, long[] durations)
    {
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(audioSampleSize: sampleSize, audioChunks: chunks)));
        var audio = demuxer.Audio!;
        Assert.Equal("0x0001", audio.Codec);
        Assert.Equal(new Rational(1, 8000), audio.TimeBase);

        var packets = demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex).ToList();
        Assert.Equal(sizes, packets.Select(p => (long)p.Data.Length));
        Assert.Equal(pts, packets.Select(p => p.Pts));
        Assert.Equal(durations, packets.Select(p => p.Duration));
        Assert.Equal(Enumerable.Range(0, sizes.Length).Select(i => (long)i), packets.Select(p => p.Sequence));

        // The pieces' bytes are the chunks' in order, and the descriptions (no data read) the packets'.
        var bytes = chunks.SelectMany(n => Enumerable.Range(0, n).Select(i => (byte)i)).ToArray();
        Assert.Equal(bytes, packets.SelectMany(p => p.Data.ToArray()));
        Assert.Equal(demuxer.ReadPackets().Select(ReadCountingStream.InfoOf), demuxer.ReadPacketInfo());
    }

    [Fact]
    public void RejectsNonAvi()
    {
        var data = Encoding.ASCII.GetBytes("RIFF\u0004\0\0\0WAVE");

        Assert.Throws<InvalidDataException>(() => new AviDemuxer(new MemoryStream(data)));
    }

    // AVI with one MJPEG video stream (index 0) and one audio stream (index 1); with an empty video chunk (a dropped
    // frame) between the two packets if asked.
    /// <summary>
    /// The 'vprp' sample aspect ratio, as FFmpeg's avidec reads it: the picture's ratio (dwFrameAspectRatio, Y in its low
    /// word) over the frame's (dwFrameWidthInPixels, dwFrameHeightInLines), in lowest terms; none with a zero anywhere,
    /// a chunk of 36 bytes or fewer, or no chunk.
    /// </summary>
    [Theory]
    [InlineData(16, 9, 320, 240, 36 + 8, 4, 3)]
    [InlineData(4, 3, 720, 576, 36 + 8, 16, 15)]
    [InlineData(4, 3, 320, 240, 36 + 8, 1, 1)]
    [InlineData(0, 3, 320, 240, 36 + 8, 0, 1)]
    [InlineData(4, 3, 0, 240, 36 + 8, 0, 1)]
    [InlineData(4, 3, 320, 240, 36, 0, 1)]
    public void AspectRatio_FromVprp(int x, int y, int width, int height, int size, int numerator, int denominator)
    {
        var vprp = new byte[size];
        BinaryPrimitives.WriteUInt16LittleEndian(vprp.AsSpan(20), (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(vprp.AsSpan(22), (ushort)x);
        BinaryPrimitives.WriteUInt32LittleEndian(vprp.AsSpan(24), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(vprp.AsSpan(28), (uint)height);
        using var demuxer = new AviDemuxer(new MemoryStream(TinyAvi(vprp: vprp)));
        Assert.Equal(new Rational(numerator, denominator), demuxer.Video!.SampleAspectRatio);
        using var none = new AviDemuxer(new MemoryStream(TinyAvi()));
        Assert.Equal(new Rational(0, 1), none.Video!.SampleAspectRatio);
    }

    /// <summary>The INFO list's 'ISMP', after other entries, padded or not; no other list's, and nothing that is no timecode.</summary>
    [Theory]
    [InlineData("INFO", "ISMP", "01:00:00:00\0", true)]
    [InlineData("INFO", "ISMP", "01:00:00:00", true)]
    [InlineData("INFO", "ISMP", "01:00:00:00 \0", true)]
    [InlineData("INFO", "ISMP", "", false)]
    [InlineData("INFO", "ISMP", "tape 7\0", false)]
    [InlineData("INFO", "INAM", "01:00:00:00\0", false)]
    [InlineData("INFX", "ISMP", "01:00:00:00\0", false)]
    public void ReadsTheTimecode(string list, string id, string text, bool expected)
    {
        byte[] file = [.. TinyAvi(), .. List(list, Chunk("ISFT", [65, 66, 0]), Chunk(id, System.Text.Encoding.ASCII.GetBytes(text)))];
        BitConverter.TryWriteBytes(file.AsSpan(4), file.Length - 8);
        using var demuxer = new AviDemuxer(new MemoryStream(file));
        Assert.Equal(expected ? "01:00:00:00" : null, demuxer.StartTimecode?.ToString());
    }

    private static byte[] TinyAvi(bool dropFrame = false, byte[]? vprp = null, string fourCC = "MJPG", int audioSampleSize = 0, int[]? audioChunks = null)
    {
        var avih = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(avih.AsSpan(0), 40_000); // microseconds per frame = 25 fps
        BinaryPrimitives.WriteUInt32LittleEndian(avih.AsSpan(16), 2);     // total frames
        BinaryPrimitives.WriteInt32LittleEndian(avih.AsSpan(32), 32);     // width
        BinaryPrimitives.WriteInt32LittleEndian(avih.AsSpan(36), 16);     // height

        var videoStrh = new byte[56];
        Encoding.ASCII.GetBytes("vidsMJPG").CopyTo(videoStrh, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(videoStrh.AsSpan(20), 2);  // dwScale
        BinaryPrimitives.WriteUInt32LittleEndian(videoStrh.AsSpan(24), 50); // dwRate: 2/50 = 1/25

        var videoStrf = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(videoStrf.AsSpan(0), 40);
        Encoding.ASCII.GetBytes(fourCC).CopyTo(videoStrf, 16);

        var audioStrh = new byte[56];
        Encoding.ASCII.GetBytes("auds").CopyTo(audioStrh, 0);
        var audioStrf = new byte[16];
        if (audioChunks is not null)
        {
            // PCM at 8 kHz, a tick a block: dwScale 1, dwRate 8000, dwSampleSize; WAVEFORMATEX's tag 1 (PCM).
            BinaryPrimitives.WriteUInt32LittleEndian(audioStrh.AsSpan(20), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(audioStrh.AsSpan(24), 8000);
            BinaryPrimitives.WriteUInt32LittleEndian(audioStrh.AsSpan(44), (uint)audioSampleSize);
            BinaryPrimitives.WriteUInt16LittleEndian(audioStrf.AsSpan(0), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(audioStrf.AsSpan(2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(audioStrf.AsSpan(4), 8000);
        }

        var audioData = audioChunks?.Select(n => Chunk("01wb", Enumerable.Range(0, n).Select(i => (byte)i).ToArray())).SelectMany(c => c).ToArray()
            ?? Chunk("01wb", [9, 9]);

        return Riff(
            "AVI ",
            List("hdrl",
                Chunk("avih", avih),
                List("strl", [.. Chunk("strh", videoStrh), .. Chunk("strf", videoStrf), .. vprp is null ? [] : Chunk("vprp", vprp)]),
                List("strl", Chunk("strh", audioStrh), Chunk("strf", audioStrf))),
            List("movi",
                Chunk("00dc", [1, 2, 3]),
                audioData,
                dropFrame ? Chunk("00dc", []) : [],
                List("rec ", Chunk("00dc", [4, 5, 6, 7]))));
    }

    private static byte[] Riff(string type, params byte[][] children) => Container("RIFF", type, children);

    private static byte[] List(string type, params byte[][] children) => Container("LIST", type, children);

    private static byte[] Container(string id, string type, byte[][] children) =>
        Chunk(id, [.. Encoding.ASCII.GetBytes(type), .. children.SelectMany(c => c)]);

    private static byte[] Chunk(string id, byte[] data)
    {
        var chunk = new byte[8 + data.Length + (data.Length & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)data.Length);
        data.CopyTo(chunk, 8);
        return chunk;
    }
}
