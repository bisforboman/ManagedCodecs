using System.Buffers.Binary;
using System.Text.Json;
using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Containers;

/// <summary>
/// <see cref="Mp4Demuxer.StartTimecode"/> against the <c>timecode</c> tag ffprobe gives the video (make-samples.sh's
/// name.probe.json), and the timecode tracks FFmpeg never writes by changing one's fields: what each should give is what
/// ffprobe 6.1 gives the same file, but where a test says otherwise.
/// </summary>
public class Mp4TimecodeTests
{
    private const string Sample = "mpeg2-mp4-timecode.mp4";

    public static TheoryData<string> Samples() =>
        new(TestSamples.Directory is null
            ? Enumerable.Empty<string>()
            : Directory.EnumerateFiles(TestSamples.Directory).Order()
                .Where(f => Path.GetExtension(f) is ".mp4" or ".mov" && File.Exists(Path.ChangeExtension(f, ".probe.json")))
                .Select(f => Path.GetFileName(f)));

    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfprobe(string sampleName)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(TestSamples.ReferenceOf(sampleName, ".probe.json")));
        string? expected = json.RootElement.GetProperty("streams").EnumerateArray()
            .Where(s => s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("timecode", out _))
            .Select(s => s.GetProperty("tags").GetProperty("timecode").GetString())
            .FirstOrDefault();

        using var demuxer = Mp4Demuxer.Open(TestSamples.PathOf(sampleName));
        Assert.Equal(expected, demuxer.StartTimecode?.ToString());
    }

    [Theory]
    [InlineData(Sample, 90_000, 25, false)]
    [InlineData("mpeg2-mp4-timecode-fragmented.mp4", 125_873, 30, true)] // 01:09:59;29: 63 minutes drop two codes each
    public void GivesTheFrameNumber(string sampleName, long frame, int timecodeBase, bool dropFrame)
    {
        using var demuxer = Mp4Demuxer.Open(TestSamples.PathOf(sampleName));
        Assert.Equal(new Timecode(frame, timecodeBase, dropFrame), demuxer.StartTimecode);
    }

    [Theory]
    [InlineData(0, 16_000, 640, 25, 90_000, "01:00:00:00")]
    [InlineData(2, 16_000, 640, 25, 2_160_025, "00:00:01:00")] // past midnight, wrapping at 24 hours
    [InlineData(0, 16_000, 640, 30, 90_000, "00:50:00:00")] // the base counts, not the frame duration
    [InlineData(1, 30_000, 1_001, 30, 107_892, "01:00:00;00")]
    [InlineData(1, 60_000, 1_001, 60, 215_784, "01:00:00;00")]
    [InlineData(1, 16_000, 640, 25, 90_000, null)] // drop frame at 25 frames a second
    [InlineData(0, 16_000, 640, 0, 90_000, null)]
    [InlineData(0, 0, 640, 25, 90_000, null)]
    [InlineData(0, 16_000, 0, 25, 90_000, null)]
    [InlineData(4, 16_000, 640, 25, -25, null)] // before midnight: ffprobe gives -00:00:01:00, which a Timecode can't say
    public void ReadsTheSampleDescription(int flags, int timescale, int frameDuration, byte timecodeBase, int frame, string? expected)
    {
        byte[] file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        var format = SampleEntry(file);
        BinaryPrimitives.WriteInt32BigEndian(format[12..], flags);
        BinaryPrimitives.WriteInt32BigEndian(format[16..], timescale);
        BinaryPrimitives.WriteInt32BigEndian(format[20..], frameDuration);
        format[24] = timecodeBase;
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(BinaryPrimitives.ReadInt32BigEndian(ChunkOffset(file))), frame);

        using var demuxer = new Mp4Demuxer(new MemoryStream(file));
        Assert.Equal(expected, demuxer.StartTimecode?.ToString());
    }

    /// <summary>A sample past the end of the file, as in one cut short, gives no timecode (ffprobe gives 00:00:00:00) and the file still opens.</summary>
    [Fact]
    public void ASamplePastTheEndGivesNone()
    {
        byte[] file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        BinaryPrimitives.WriteInt32BigEndian(ChunkOffset(file), file.Length - 2);

        using var demuxer = new Mp4Demuxer(new MemoryStream(file));
        Assert.Null(demuxer.StartTimecode);
        Assert.NotNull(demuxer.Video);
    }

    /// <summary>Another kind of sample entry in a timecode track ('tc64', 64-bit counters) isn't read as this one.</summary>
    [Fact]
    public void AnotherSampleEntryGivesNone()
    {
        byte[] file = File.ReadAllBytes(TestSamples.PathOf(Sample));
        "tc64"u8.CopyTo(file.AsSpan(file.AsSpan().LastIndexOf("tmcd"u8)));

        using var demuxer = new Mp4Demuxer(new MemoryStream(file));
        Assert.Null(demuxer.StartTimecode);
    }

    /// <summary>Of two timecode tracks, the one the video's 'tref' names is the file's; without a reference to either, the first.</summary>
    [Theory]
    [InlineData(2, "01:00:00:00")]
    [InlineData(3, "02:00:00:00")]
    [InlineData(9, "01:00:00:00")]
    public void TheVideosReferenceChoosesTheTrack(int reference, string expected)
    {
        byte[] file = WithSecondTimecodeTrack(File.ReadAllBytes(TestSamples.PathOf(Sample)));
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(file.AsSpan().LastIndexOf("tref"u8) + 12), reference);

        using var demuxer = new Mp4Demuxer(new MemoryStream(file));
        Assert.Equal(expected, demuxer.StartTimecode?.ToString());
    }

    /// <summary>The timecode is the file's, whichever tracks are asked for.</summary>
    [Fact]
    public void IsReadWithoutTheVideo()
    {
        using var demuxer = new Mp4Demuxer(File.OpenRead(TestSamples.PathOf(Sample)), MediaTypes.Audio);
        Assert.Null(demuxer.Video);
        Assert.Equal("01:00:00:00", demuxer.StartTimecode?.ToString());
    }

    // The 'tmcd' sample entry's payload: the file's last 'tmcd', after the handler's and the media header's.
    private static Span<byte> SampleEntry(byte[] file) => file.AsSpan(file.AsSpan().LastIndexOf("tmcd"u8) + 4);

    // The timecode track's one chunk offset: its 'stco' is the file's last.
    private static Span<byte> ChunkOffset(byte[] file) => file.AsSpan(file.AsSpan().LastIndexOf("stco"u8) + 12);

    // Copies the timecode track (the last 'trak') as track 3 with a sample of its own, 02:00:00:00, at the file's end ('moov' is
    // last in the sample, so no other offset moves).
    private static byte[] WithSecondTimecodeTrack(byte[] file)
    {
        int moov = file.AsSpan().LastIndexOf("moov"u8) - 4;
        int trak = file.AsSpan().LastIndexOf("trak"u8) - 4;
        int trakSize = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(trak));
        byte[] copy = file.AsSpan(trak, trakSize).ToArray();
        BinaryPrimitives.WriteInt32BigEndian(copy.AsSpan(copy.AsSpan().IndexOf("tkhd"u8) + 16), 3);
        BinaryPrimitives.WriteInt32BigEndian(ChunkOffset(copy), file.Length + trakSize + 8);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(moov), BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(moov)) + trakSize);
        return [.. file.AsSpan(0, trak + trakSize), .. copy, .. file.AsSpan(trak + trakSize), 0, 0, 0, 12, .. "free"u8, 0, 2, 0xBF, 0x20];
    }
}
