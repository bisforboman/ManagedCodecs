using ManagedCodecs.Containers;
using ManagedCodecs.Mpeg2;

namespace ManagedCodecs.Tests.Mpeg2;

/// <summary>
/// Decodes every MPEG-2 sample (FFmpeg's encoder's streams, and tools/mpeg2-random.py's for what it never writes; in
/// Matroska, MXF, MP4, MOV and AVI) and compares each frame's MD5 and pts, its picture type, interlacing, colour properties and aspect
/// ratio with what FFmpeg's decoder gives (tools/make-samples.sh; docs/conformance.md).
/// </summary>
public class Mpeg2ConformanceTests
{
    public static TheoryData<string> Samples() =>
        new(TestSamples.WithReference(".framemd5").Where(name => name.Contains("mpeg2-", StringComparison.Ordinal) || name.StartsWith("mxf-", StringComparison.Ordinal))
            .Where(name => TestSamples.CodecOf(name) == CodecIds.Mpeg2));

    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegFrameByFrame(string sampleName) => CompareWithFfmpeg(sampleName, dispose: false, splitFields: false);

    /// <summary>
    /// The same with every frame overwritten and disposed once hashed, so that the pool gives its planes out again: a
    /// picture predicted from what the caller holds, or a sample left from the frame before, would show as a wrong frame.
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegWithDisposedFrames(string sampleName) => CompareWithFfmpeg(sampleName, dispose: true, splitFields: false);

    /// <summary>The same with each picture in a packet of its own, as some files hold the fields of a frame.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegWithAPacketAPicture(string sampleName) => CompareWithFfmpeg(sampleName, dispose: true, splitFields: true);

    /// <summary>The same with several threads, each picture's slices decoded in no order.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegWithThreads(string sampleName) => CompareWithFfmpeg(sampleName, dispose: true, splitFields: false, threads: 4);

    [Fact]
    public void TheSamplesAreThere()
    {
        // The theories above pass with no rows: with samples generated, the MPEG-2 ones must be among them.
        if (TestSamples.Directory is not null && File.Exists(TestSamples.PathOf("testsrc-420.avi")))
        {
            Assert.True(Samples().Count >= 34, $"{Samples().Count} MPEG-2 samples with references; tools/make-samples.sh makes 34.");
        }
    }

    private static void CompareWithFfmpeg(string sampleName, bool dispose, bool splitFields, int threads = 1)
    {
        var lines = File.ReadAllLines(TestSamples.ReferenceOf(sampleName, ".framemd5"));
        var expected = FrameMd5.Parse(lines).Where(e => e.StreamIndex == 0).ToList();
        var timeBase = FrameMd5.ParseTimeBase(lines);

        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var video = demuxer.Video!;
        var decoder = new Mpeg2Decoder(video) { Threads = threads };
        var types = PictureTypes.Read(sampleName);
        var interlacing = Interlacings.Read(sampleName);
        var colors = ColorReferences.Read(sampleName);
        Assert.NotNull(types);
        Assert.NotNull(interlacing);
        Assert.NotNull(colors);
        if (sampleName.StartsWith("mxf-d10-", StringComparison.Ordinal))
        {
            // The one place the frames' properties are not FFmpeg's: its D-10 muxer describes a picture that isn't square-sampled and its
            // demuxer doesn't say so, while the stream inside claims square samples. The container's is the frames', as for H.264.
            Assert.True(video.SampleAspectRatio.Numerator > 0);
            colors.Frames.ForEach(f => f["sample_aspect_ratio"] = $"{video.SampleAspectRatio.Numerator}:{video.SampleAspectRatio.Denominator}");
        }

        // QuickTime's sample entry for D-10 has the 576 lines to show, the stream 608: 32 more at the top (the blanking's),
        // which FFmpeg's decoder gives too.
        int shownHeight = video.Height;
        if (sampleName == "mpeg2-mov-d10.mov")
        {
            Assert.Equal(576, video.Height);
            shownHeight = 608;
        }

        int index = 0;
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == video.StreamIndex))
        {
            foreach (var part in splitFields ? Mpeg2Pictures.Split(packet) : [packet])
            {
                Check(decoder.Decode(part));
            }
        }

        Check(decoder.Flush());
        Assert.Equal(expected.Count, index);

        void Check(IReadOnlyList<VideoFrame> frames)
        {
            foreach (var frame in frames)
            {
                Assert.True(index < expected.Count, $"More frames than the reference ({expected.Count}).");
                Assert.True(expected[index].Md5 == FrameMd5.Hash(frame), $"Frame {index} ({frame.PictureType}) differs from FFmpeg.");
                Assert.True(
                    FrameMd5.SameTime(expected[index].Pts, timeBase, frame.Pts, video.TimeBase),
                    $"Frame {index}: pts {frame.Pts} ({video.TimeBase}) is not FFmpeg's {expected[index].Pts} ({timeBase}).");
                Assert.True(types[index] == frame.PictureType, $"Frame {index}: picture type {frame.PictureType} is not FFmpeg's {types[index]}.");
                interlacing.Check(index, frame);
                colors.Check(index, frame);
                Assert.Equal((video.Width, shownHeight), (frame.Width, frame.Height));
                index++;
                if (dispose)
                {
                    for (int plane = 0; plane < 3; plane++)
                    {
                        for (int y = 0; y < frame.Format.PlaneSize(plane, frame.Width, frame.Height).Height; y++)
                        {
                            frame.GetRow(plane, y).Fill(0xA5);
                        }
                    }

                    frame.Dispose();
                }
            }
        }
    }
}
