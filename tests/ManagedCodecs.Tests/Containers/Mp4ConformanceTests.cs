using System.Globalization;
using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Containers;

/// <summary>
/// Demuxes every samples/*.mp4 and *.mov and compares each packet (dts, pts, duration, size, MD5, keyframe and discard flags)
/// with samples/*.packets.csv, written by <c>ffprobe -show_packets -show_data_hash MD5</c> (the demuxer's own
/// timestamps: <c>ffmpeg -c copy -f framemd5</c> makes decode timestamps go forward, which an edit list's discarded
/// packets don't), and the codec private data with samples/*.packets.framemd5. See samples/README.md.
/// </summary>
public class Mp4ConformanceTests
{
    public static TheoryData<string> Samples() =>
        new(TestSamples.WithReference(".packets.csv").Where(name => name.EndsWith(".mp4", StringComparison.Ordinal) || name.EndsWith(".mov", StringComparison.Ordinal)));

    [Theory]
    [MemberData(nameof(Samples))]
    public void MatchesFfmpegPacketByPacket(string sampleName)
    {
        var expected = File.ReadAllLines(TestSamples.ReferenceOf(sampleName, ".packets.csv")).Select(ProbedPacket.Parse).ToList();
        var lines = File.ReadAllLines(TestSamples.ReferenceOf(sampleName, ".packets.framemd5"));

        using var demuxer = Mp4Demuxer.Open(TestSamples.PathOf(sampleName));
        bool fragmented = HasMovieFragments(TestSamples.PathOf(sampleName));

        // framemd5 numbers streams as FFmpeg maps them: video first, then audio; ffprobe by track.
        var streams = new List<(int Index, long Count, ReadOnlyMemory<byte> CodecPrivate)>();
        if (demuxer.Video is { } video)
        {
            streams.Add((video.StreamIndex, video.FrameCount, video.CodecPrivate));
        }

        // Every sound track (several in mp4-audio-tracks and mkv-audio-tracks), each read after choosing it.
        int? played = demuxer.Audio?.StreamIndex;
        foreach (var audio in demuxer.AudioTracks)
        {
            streams.Add((audio.StreamIndex, audio.FrameCount, audio.CodecPrivate));
        }

        var reads = streams.Where(s => s.Index != demuxer.Video?.StreamIndex).ToDictionary(s => s.Index, s =>
        {
            demuxer.SelectAudio(s.Index);
            return demuxer.ReadPackets().ToList();
        });
        if (played is { } chosen)
        {
            demuxer.SelectAudio(chosen);
        }

        var packets = demuxer.ReadPackets().ToList();

        // A timecode track's one packet is FFmpeg's alone: only its times are read here (VideoProbeTests).
        int[] timecode = sampleName.StartsWith("mpeg2-mp4-timecode", StringComparison.Ordinal) ? [1] : [];
        Assert.Equal(expected.Select(e => e.StreamIndex).Distinct().Except(timecode).Order(), streams.Select(s => s.Index).Order());
        for (int mapped = 0; mapped < streams.Count; mapped++)
        {
            var (index, count, codecPrivate) = streams[mapped];

            // framemd5 maps every video and audio stream (-map 0:v? -map 0:a?): the video first, then the audio in file order.
            var extradata = FrameMd5.ParseExtradata(lines, mapped);
            if (extradata is null)
            {
                Assert.True(codecPrivate.IsEmpty, $"Stream {index}: FFmpeg reports no extradata but we found some.");
            }
            else if (codecPrivate.IsEmpty && index == demuxer.Video?.StreamIndex && demuxer.Video.Codec == CodecIds.Mpeg2)
            {
                // The file has none; libavformat's parser takes the headers from the first packet.
                var first = packets.First(p => p.StreamIndex == index);
                Assert.Equal(extradata.Value.Md5, FrameMd5.Hash(first.Data.Span[..extradata.Value.Size]));
            }
            else
            {
                Assert.Equal(extradata.Value, (codecPrivate.Length, FrameMd5.Hash(codecPrivate.Span)));
            }

            var theirs = expected.Where(e => e.StreamIndex == index).ToList();
            var ours = (reads.TryGetValue(index, out var read) ? read : packets).Where(p => p.StreamIndex == index).ToList();
            Assert.Equal(theirs.Count, ours.Count);
            Assert.Equal(theirs.Count, count);

            for (int i = 0; i < ours.Count; i++)
            {
                var p = ours[i];

                // In fragmented files FFmpeg gives every sample a composition offset entry, so its
                // demuxer leaves durations unset and libavformat fills them in from the codec (1024
                // for AAC), not from the file. There the file's duration is FFmpeg's next dts minus
                // this one, which is what is compared; the last packet's has nothing to compare
                // with (ReadsTrackFragments covers fragment durations).
                long duration = !fragmented ? theirs[i].Duration
                    : i + 1 < theirs.Count ? theirs[i + 1].Dts - theirs[i].Dts
                    : p.Duration;
                Assert.Equal(theirs[i] with { Duration = duration }, new ProbedPacket(index, p.Pts, p.Dts, p.Duration, p.Data.Length, p.IsKeyframe, p.Discard, FrameMd5.Hash(p.Data.Span)));
            }
        }
    }

    /// <summary>
    /// <see cref="Mp4Demuxer.ReadPacketInfo"/> gives <see cref="Mp4Demuxer.ReadPackets"/>'s packets (checked against
    /// FFmpeg's above) without their data, in the same order, and reads nothing from the file to do it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void PacketInfo_IsThePacketsWithoutData(string sampleName)
    {
        var bytes = File.ReadAllBytes(TestSamples.PathOf(sampleName));
        using var stream = new ReadCountingStream(bytes);
        using var demuxer = new Mp4Demuxer(stream);
        var expected = demuxer.ReadPackets().Select(ReadCountingStream.InfoOf).ToList();

        stream.Reads.Clear();
        Assert.Equal(expected, demuxer.ReadPacketInfo());
        Assert.Empty(stream.Reads);
    }

    /// <summary>
    /// A demuxer asked for one track describes and gives that track's packets as one reading both does, and leaves the
    /// other out as if the file had none, in fragmented files too (whose fragments it still reads past).
    /// </summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void OneTrack_IsThatTrackOfBoth(string sampleName)
    {
        using var both = Mp4Demuxer.Open(TestSamples.PathOf(sampleName));
        var packets = both.ReadPackets().Select(p => (p.StreamIndex, p.Sequence, FrameMd5.Hash(p.Data.Span), p.IsKeyframe, p.Dts, p.Pts, p.Duration, p.SkipSamples, p.Discard)).ToList();
        foreach (var tracks in new[] { MediaTypes.Video, MediaTypes.Audio })
        {
            using var one = new Mp4Demuxer(File.OpenRead(TestSamples.PathOf(sampleName)), tracks);
            var video = tracks == MediaTypes.Video ? both.Video : null;
            var audio = tracks == MediaTypes.Audio ? both.Audio : null;
            Assert.Equal(Described(video), Described(one.Video));
            Assert.Equal(Described(audio), Described(one.Audio));

            int?[] kept = [video?.StreamIndex, audio?.StreamIndex];
            Assert.Equal(
                packets.Where(p => kept.Contains(p.StreamIndex)),
                one.ReadPackets().Select(p => (p.StreamIndex, p.Sequence, FrameMd5.Hash(p.Data.Span), p.IsKeyframe, p.Dts, p.Pts, p.Duration, p.SkipSamples, p.Discard)));
        }
    }

    // A stream's description to compare: the records compare CodecPrivate by reference, so its bytes as a string.
    private static string? Described(VideoStreamInfo? info) => info is null ? null : $"{info with { CodecPrivate = default }} {Convert.ToHexString(info.CodecPrivate.Span)}";

    private static string? Described(AudioStreamInfo? info) => info is null ? null : $"{info with { CodecPrivate = default }} {Convert.ToHexString(info.CodecPrivate.Span)}";

    /// <summary>Whether the file has a top-level 'moof' box.</summary>
    private static bool HasMovieFragments(string path)
    {
        var data = File.ReadAllBytes(path);
        for (long pos = 0; pos + 8 <= data.Length;)
        {
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)pos));
            if (System.Text.Encoding.ASCII.GetString(data, (int)pos + 4, 4) == "moof")
            {
                return true;
            }

            if (size < 8)
            {
                return false; // 64-bit or open-ended sizes: none of the samples need them here
            }

            pos += size;
        }

        return false;
    }

    /// <summary>A line of <c>ffprobe -show_packets -show_data_hash MD5 -of csv=p=0</c>: stream, pts, dts, duration, size, flags, hash, then any side data.</summary>
    private sealed record ProbedPacket(int StreamIndex, long Pts, long Dts, long Duration, int Size, bool IsKeyframe, bool Discard, string Md5)
    {
        public static ProbedPacket Parse(string line)
        {
            var f = line.Split(',');
            long Number(string field) => field == "N/A" ? long.MinValue : long.Parse(field, CultureInfo.InvariantCulture); // unset (fragments' durations)
            return new ProbedPacket(
                int.Parse(f[0], CultureInfo.InvariantCulture),
                Number(f[1]),
                Number(f[2]),
                Number(f[3]),
                int.Parse(f[4], CultureInfo.InvariantCulture),
                f[5][0] == 'K',
                f[5][1] == 'D',
                f[6]["MD5:".Length..]);
        }
    }
}
