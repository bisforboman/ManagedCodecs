using System.Globalization;
using System.Text.Json;
using ManagedCodecs.Thumbnails;

namespace ManagedCodecs.Tests.Thumbnails;

/// <summary>
/// <see cref="VideoProbe"/> against ffprobe (<c>-show_entries format=duration:stream=...</c>, make-samples.sh's
/// name.probe.json) on every MP4 and AVI sample whose video this library decodes: duration, size, aspect ratio, rotation,
/// frame rate and the audio stream's codec, rate and channels.
/// </summary>
public class VideoProbeTests
{
    [Theory]
    [InlineData(0.2002, 2_002_000)] // Mono's TimeSpan.FromSeconds: 2_000_000, rounded to the millisecond
    [InlineData(7.999999999999999, 79_999_999)] // truncated, as on .NET; Mono's: 80_000_000
    [InlineData(0.0, 0)]
    [InlineData(-1.5, -15_000_000)]
    public void TimeTruncatesTicksOnEveryRuntime(double seconds, long ticks)
    {
        Assert.Equal(ticks, VideoProbe.Time(seconds).Ticks);
        Assert.Equal(TimeSpan.FromSeconds(seconds), VideoProbe.Time(seconds)); // .NET 10's own, which the tests run on
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e300)]
    public void TimeOverflowsAsTimeSpanDoes(double seconds)
    {
        Assert.Throws<OverflowException>(() => VideoProbe.Time(seconds));
        Assert.Throws<OverflowException>(() => TimeSpan.FromSeconds(seconds));
    }

    public static TheoryData<string> Files()
    {
        var files = new TheoryData<string>();
        if (TestSamples.Directory is not { } directory)
        {
            return files;
        }

        foreach (var file in Directory.EnumerateFiles(directory).Order())
        {
            if (Path.GetExtension(file) is ".avi" or ".mp4" or ".mov" or ".mkv" or ".mxf" && File.Exists(Path.ChangeExtension(file, ".probe.json"))
                && TestSamples.CodecOf(Path.GetRelativePath(directory, file)) is CodecIds.H264 or CodecIds.Mjpeg or CodecIds.Rdd36 or CodecIds.Mpeg2)
            {
                files.Add(Path.GetRelativePath(directory, file));
            }
        }

        return files;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void MatchesFfprobe(string name)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(TestSamples.PathOf(name), ".probe.json")));
        var root = json.RootElement;
        var streams = root.GetProperty("streams").EnumerateArray().ToList();
        var video = streams.First(s => s.GetProperty("codec_type").GetString() == "video");
        var info = VideoProbe.Read(TestSamples.PathOf(name));

        // A Matroska file without a Segment Duration (written live) has none in ffprobe: there it is from the first packet
        // ffprobe lists to the end of the last (name.packets.csv). AVI's counts its audio (avi-dropped-frame's MP3 runs
        // half a second past the video).
        var durationOf = root.GetProperty("format");
        double duration = durationOf.TryGetProperty("duration", out var listed)
            ? double.Parse(listed.GetString()!, CultureInfo.InvariantCulture)
            : PacketSpan(name);
        Assert.True(Math.Abs(info.Duration.TotalSeconds - duration) < 1.5e-6, $"Duration {info.Duration.TotalSeconds:F6} s, ffprobe's {duration:F6} s.");
        Assert.Equal(video.GetProperty("width").GetInt32(), info.Width);

        // D-10, where ffprobe has the decoder's say and the probe the container's: QuickTime's 576 lines to show of the
        // stream's 608, and MXF's ratio, that of the stored lines over the displayed ones (docs/conformance.md, MPEG-2).
        Assert.Equal(name == "mpeg2-mov-d10.mov" ? 576 : video.GetProperty("height").GetInt32(), info.Height);
        if (name.StartsWith("mxf-d10-", StringComparison.Ordinal))
        {
            Assert.Equal(info.Height == 608 ? new Rational(18, 19) : new Rational(243, 256), info.SampleAspectRatio);
        }
        else
        {
            Assert.Equal(Ratio(video, "sample_aspect_ratio") is { Numerator: > 0 } sar ? sar : new Rational(1, 1), info.SampleAspectRatio);
        }

        Assert.Equal(Rotation(video), info.Rotation);

        // ffprobe gives no average for RDD 36 in MXF (0/0), only r_frame_rate.
        var rate = Ratio(video, "avg_frame_rate") is { Denominator: > 0 } average ? average : Ratio(video, "r_frame_rate");
        Assert.True(Math.Abs(info.FramesPerSecond - rate.ToDouble()) < 1e-6, $"{info.FramesPerSecond} frames a second, ffprobe's {rate}.");

        var (width, height) = VideoProbe.DisplaySize(info.Width, info.Height, info.SampleAspectRatio, info.Rotation);
        Assert.Equal((width, height), (info.DisplayWidth, info.DisplayHeight));

        // The video's tag in MP4 and QuickTime, the file's in MXF.
        Assert.Equal(Timecode(video) ?? Timecode(root.GetProperty("format")), info.StartTimecode?.ToString());

        // The audio stream FFmpeg's command line plays (name.audioplayed; several in mp4-audio-tracks), else the first.
        string played = File.Exists(TestSamples.ReferenceOf(name, ".audioplayed")) ? File.ReadAllText(TestSamples.ReferenceOf(name, ".audioplayed")).Trim() : "";
        var audio = streams.FirstOrDefault(s => s.GetProperty("codec_type").GetString() == "audio"
            && (played.Length == 0 || s.GetProperty("index").GetInt32().ToString(CultureInfo.InvariantCulture) == played));
        if (audio.ValueKind == JsonValueKind.Undefined)
        {
            Assert.Null(info.Audio);
        }
        else
        {
            Assert.NotNull(info.Audio);
            Assert.Equal(int.Parse(audio.GetProperty("sample_rate").GetString()!, CultureInfo.InvariantCulture), info.Audio.SampleRate);
            Assert.Equal(audio.GetProperty("channels").GetInt32(), info.Audio.Channels);
        }
    }

    // Each stream's Duration (VideoStreamInfo, AudioStreamInfo) against ffprobe's stream duration, where it lists one.
    [Theory]
    [MemberData(nameof(Files))]
    public void StreamDurationsMatchFfprobe(string name)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(TestSamples.PathOf(name), ".probe.json")));
        using var demuxer = ManagedCodecs.Containers.Demuxer.Open(TestSamples.PathOf(name));
        foreach (var stream in json.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (!stream.TryGetProperty("duration", out var listed) || listed.GetString() is not { } text)
            {
                continue;
            }

            double expected = double.Parse(text, CultureInfo.InvariantCulture);
            string type = stream.GetProperty("codec_type").GetString()!;
            (long Duration, Rational TimeBase)? actual = type switch
            {
                "video" when demuxer.Video is { } v => (v.Duration, v.TimeBase),
                "audio" when demuxer.AudioTracks.FirstOrDefault(t => t.StreamIndex == stream.GetProperty("index").GetInt32()) is { } a => (a.Duration, a.TimeBase),
                _ => null,
            };

            if (actual is { } d)
            {
                double seconds = d.Duration * d.TimeBase.ToDouble();
                Assert.True(Math.Abs(seconds - expected) < 1.5e-6, $"The {type} stream lasts {seconds:F6} s, ffprobe's {expected:F6} s.");
            }
        }
    }

    // From the earliest packet's pts to the latest end (pts + duration) in ffprobe's packet list, in seconds: a Matroska
    // file's ticks are 1/1000, an MXF file's each stream's own time base (name.headers.json). An MXF file written to a
    // pipe has no duration in its header; without its index (mxf-h264-pipe-norip) ffprobe lists no video times, so the
    // sound's packets give the span alone.
    private static double PacketSpan(string name)
    {
        var timeBases = new Dictionary<int, double>();
        if (Path.GetExtension(name) == ".mxf")
        {
            using var headers = JsonDocument.Parse(File.ReadAllText(TestSamples.ReferenceOf(name, ".headers.json")));
            foreach (var stream in headers.RootElement.GetProperty("streams").EnumerateArray())
            {
                var parts = stream.GetProperty("time_base").GetString()!.Split('/');
                timeBases[stream.GetProperty("index").GetInt32()] = double.Parse(parts[0], CultureInfo.InvariantCulture) / double.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }

        var packets = File.ReadAllLines(TestSamples.ReferenceOf(name, ".packets.csv")).Select(line => line.Split(','))
            .Where(f => f[1] != "N/A")
            .Select(f => (Base: timeBases.GetValueOrDefault(int.Parse(f[0], CultureInfo.InvariantCulture), 1 / 1000.0), Pts: long.Parse(f[1], CultureInfo.InvariantCulture), Duration: long.Parse(f[3], CultureInfo.InvariantCulture)))
            .ToList();
        return packets.Max(p => (p.Pts + p.Duration) * p.Base) - packets.Min(p => p.Pts * p.Base);
    }

    [Theory]
    [InlineData(320, 240, 1, 1, 0, 320, 240)]
    [InlineData(320, 240, 4, 3, 0, 427, 240)] // wider pixels: the width grows, rounded to nearest
    [InlineData(720, 576, 16, 15, 0, 768, 576)]
    [InlineData(352, 480, 10, 11, 0, 352, 528)] // narrower pixels: the height grows
    [InlineData(320, 240, 0, 1, 0, 320, 240)] // unknown: square
    [InlineData(320, 240, 1, 1, 90, 240, 320)]
    [InlineData(320, 240, 4, 3, 270, 240, 427)]
    [InlineData(320, 240, 1, 1, 180, 320, 240)]
    public void DisplaySizeStretchesThenTurns(int width, int height, int sarNum, int sarDen, int rotation, int displayWidth, int displayHeight) =>
        Assert.Equal((displayWidth, displayHeight), VideoProbe.DisplaySize(width, height, new Rational(sarNum, sarDen), rotation));

    [Fact]
    public void RefusesACodecItCannotDecode()
    {
        Assert.Throws<NotSupportedException>(() => VideoProbe.Read(TestSamples.PathOf("mpeg4-bframes.mp4")));
    }

    [Fact]
    public void RefusesAFileWithoutVideo()
    {
        Assert.Throws<InvalidDataException>(() => VideoProbe.Read(TestSamples.PathOf("aac-stereo-48k.mp4")));
    }

    /// <summary>
    /// A timecode track that says nothing usable (here a timescale of 0) leaves the file as if it had none: 1 s of video,
    /// where with the track, which starts 0.2 s before it, the file is 1.2 s (mpeg2-mp4-timecode.probe.json).
    /// </summary>
    [Fact]
    public void AMalformedTimecodeTrackIsLeftOut()
    {
        byte[] file = File.ReadAllBytes(TestSamples.PathOf("mpeg2-mp4-timecode.mp4"));
        using (var whole = new MemoryStream(file))
        {
            Assert.Equal(TimeSpan.FromSeconds(1.2), VideoProbe.Read(whole).Duration);
        }

        // The last 'mdhd' is the timecode track's; its timescale is 12 bytes past the name and FullBox header.
        int mdhd = file.AsSpan().LastIndexOf("mdhd"u8);
        file.AsSpan(mdhd + 16, 4).Clear();
        using var malformed = new MemoryStream(file);
        Assert.Equal(TimeSpan.FromSeconds(1), VideoProbe.Read(malformed).Duration);
    }

    // ffprobe's display matrix rotation ("-90"), as the library gives it: 0 to 270 (DisplayTests).
    private static int Rotation(JsonElement stream)
    {
        if (!stream.TryGetProperty("side_data_list", out var sideData))
        {
            return 0;
        }

        foreach (var entry in sideData.EnumerateArray())
        {
            if (entry.TryGetProperty("rotation", out var rotation))
            {
                return ((rotation.GetInt32() % 360) + 360) % 360;
            }
        }

        return 0;
    }

    private static string? Timecode(JsonElement tagged) =>
        tagged.TryGetProperty("tags", out var tags) // "TIMECODE" in Matroska
            ? tags.EnumerateObject().Where(t => t.Name.Equals("timecode", StringComparison.OrdinalIgnoreCase)).Select(t => t.Value.GetString()).FirstOrDefault()
            : null;

    private static Rational Ratio(JsonElement stream, string property)
    {
        if (!stream.TryGetProperty(property, out var value) || value.GetString() is not { } text)
        {
            return new Rational(0, 1);
        }

        var parts = text.Split(':', '/');
        return new Rational(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }
}
