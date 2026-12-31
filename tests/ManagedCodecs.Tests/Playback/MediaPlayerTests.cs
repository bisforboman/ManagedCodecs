using System.Diagnostics;
using ManagedCodecs.Aac;
using ManagedCodecs.Containers;
using ManagedCodecs.H264;
using ManagedCodecs.Mjpeg;
using ManagedCodecs.Mp3;
using ManagedCodecs.Playback;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// MediaPlayer against the decoders it runs: its frames are the decoder's, in order, converted as YuvToRgba converts
/// them and timed from the first; its audio is the AAC or MP3 decoder's, interleaved; frames already late are dropped, a loop
/// plays the file again after its last frame, and the options pick the matrix and range. The decoders themselves are
/// checked against FFmpeg elsewhere.
/// </summary>
public class MediaPlayerTests
{
    // Long enough for a loaded CI runner; a frame of these samples decodes in well under a millisecond.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static TheoryData<string> Samples() => ["h264-audio-edits.mp4", "testsrc-420.avi", "h264-mp3.mp4", "mkv-h264-mp3.mkv", "mkv-h264-opus.mkv"];

    // Audio in AVI: MP3 a frame a chunk and in the CBR layout, and AAC. (FFmpeg's muxer drops their second video frame
    // while interleaving the audio, so they are not for the tests that tick at the first frames' spacing.)
    public static TheoryData<string> AviAudioSamples() => ["avi-mjpeg-mp3.avi", "avi-mjpeg-mp3-cbr.avi", "avi-mjpeg-aac.avi", "avi-mjpeg-pcm.avi", "avi-mjpeg-pcm-u8.avi", "avi-mjpeg-ima.avi", "avi-mjpeg-ms-adpcm.avi"];

    // PCM in QuickTime and Matroska, one stereo format of each kind: 24-bit little-endian ('in24' and an 'enda'), 16-bit
    // big-endian (A_PCM/INT/BIG) and 64-bit float (A_PCM/FLOAT/IEEE).
    public static TheoryData<string> PcmSamples() => ["mov-pcm-s24le.mp4", "mkv-pcm-s16be.mkv", "mkv-pcm-f64le.mkv", "mxf-h264-pcm.mxf", "mxf-h264-index.mxf"];

    // SMPTE RDD 36 from MOV and MXF: 4:2:2, and 4:4:4 with alpha (left out: the pixels are opaque) beside PCM.
    public static TheoryData<string, int> Rdd36Samples() => new() { { "rdd36-ks-pcm.mov", 5 }, { "rdd36-ks-hq.mov", 5 }, { "mxf-rdd36-4444-alpha.mxf", 5 }, { "mxf-rdd36-tff.mxf", 5 } };

    [Theory]
    [MemberData(nameof(Rdd36Samples))]
    public void PlaysRdd36(string name, int atLeast) => Play(name, atLeast);

    [Theory]
    [InlineData("mpeg2-ipb.mkv")]
    [InlineData("mpeg2-mov-hdv.mov")]
    [InlineData("mpeg2-422.mkv")]
    [InlineData("mpeg2-avi.avi")]
    [InlineData("mxf-mpeg2-b.mxf")]
    public void PlaysMpeg2(string name) => Play(name, 20);

    [Theory]
    [MemberData(nameof(Samples))]
    [MemberData(nameof(AviAudioSamples))]
    [MemberData(nameof(PcmSamples))]
    public void PlaysTheDecodersFramesAndAudio(string name) => Play(name, 20);

    private static void Play(string name, int atLeast)
    {
        var (frames, audio) = Expected(name, null);
        Assert.True(frames.Count >= atLeast, "Too few frames to tell.");

        using var player = new MediaPlayer(TestSamples.PathOf(name));
        player.Start();
        var samples = new List<float>();
        foreach (var expected in frames)
        {
            var frame = Wait(player, () => player.TakeFrame(expected.Time), samples);
            Assert.Equal(expected.Time, frame.Time);
            Assert.Equal((player.Video.Width, player.Video.Height), (frame.Width, frame.Height));
            Assert.Equal(expected.Pixels, frame.Pixels);
            player.Return(frame);
        }

        Wait(player, () => player.IsFinished ? player : null, samples);
        while (player.TakeAudio() is { } chunk)
        {
            samples.AddRange(chunk.Samples);
        }

        Assert.Null(player.Error);
        Assert.Equal(audio, samples);
        var statistics = player.Statistics;
        Assert.Equal((frames.Count, frames.Count, 0L), (statistics.DecodedFrames, statistics.ConvertedFrames, statistics.DroppedFrames));
    }

    /// <summary>
    /// <see cref="PlaybackOptions.AudioTrack"/> beside video, on an MXF file's mono track a channel (mxf-h264-mono4): the
    /// track named and the next play as left and right, FFmpeg's <c>join</c> of the two (name.pair01.f32,
    /// name.pair23.f32), and the picture plays as ever. A track the file doesn't have is refused.
    /// </summary>
    [Theory]
    [InlineData(0, 1, "pair01")]
    [InlineData(2, 3, "pair23")]
    public void PlaysAnMxfFilesMonoTracksAsLeftAndRight(int track, int streamIndex, string reference)
    {
        const string Name = "mxf-h264-mono4.mxf";
        using var player = new MediaPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = track });
        Assert.Equal(streamIndex, player.Audio!.StreamIndex);
        Assert.Null(player.SkippedAudioCodec);
        player.Start();
        var samples = new List<float>();
        MediaPlayer? TakeAll()
        {
            while (player.TakeFrame(TimeSpan.FromHours(1)) is { } frame)
            {
                player.Return(frame);
            }

            return player.IsFinished ? player : null;
        }

        Wait(player, TakeAll, samples);
        while (player.TakeAudio() is { } chunk)
        {
            samples.AddRange(chunk.Samples);
        }

        Assert.Null(player.Error);
        Assert.Equal(25, player.Statistics.ConvertedFrames);
        var expected = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(TestSamples.ReferenceOf(Name, $".{reference}.f32"))).ToArray();
        Assert.Equal(expected.Length, samples.Count);
        Assert.Equal(expected, samples);

        Assert.Throws<ArgumentOutOfRangeException>(() => new MediaPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = 4 }));
    }

    /// <summary>
    /// Audio it doesn't decode plays as none and is named, for the engines' warning: AC-3 in Matroska (its Codec ID). AAC,
    /// MP3 (in MP4, QuickTime's '.mp3' entry and Matroska) and Opus play, and they and a file without audio name nothing.
    /// </summary>
    [Theory]
    [InlineData("mkv-h264-ac3.mkv", "A_AC3", false)]
    [InlineData("mkv-h264-opus.mkv", null, true)]
    [InlineData("h264-mp3.mp4", null, true)]
    [InlineData("h264-mp3-mov.mp4", null, true)]
    [InlineData("mkv-h264-mp3.mkv", null, true)]
    [InlineData("h264-audio-edits.mp4", null, true)]
    [InlineData("testsrc-420.avi", null, false)]
    [InlineData("avi-mjpeg-pcm.avi", null, true)]
    [InlineData("avi-mjpeg-ima.avi", null, true)]
    [InlineData("avi-mjpeg-ms-adpcm.avi", null, true)]
    [InlineData("avi-mjpeg-mp3-cbr.avi", null, true)]
    public void NamesTheAudioItSkips(string name, string? skipped, bool plays)
    {
        using var player = new MediaPlayer(TestSamples.PathOf(name));

        Assert.Equal(skipped, player.SkippedAudioCodec);
        Assert.Equal(plays, player.Audio is not null);
        if (skipped is null)
        {
            return;
        }

        player.Start();
        int shown = 0;
        var samples = new List<float>();
        MediaPlayer? TakeAll()
        {
            if (player.TakeFrame(TimeSpan.MaxValue) is { } frame)
            {
                shown++;
                player.Return(frame);
            }

            return player.IsFinished ? player : null;
        }

        Wait(player, TakeAll, samples);
        Assert.Null(player.Error);
        Assert.Empty(samples);
        Assert.Equal(25, shown + player.Statistics.DroppedFrames);
    }

    // A game ticking at the video's own rate (Godot's Movie Maker mode, 60 fps video at 60 Hz) sums its frame times in
    // doubles, which falls a rounding error short of some frames' times. Each tick still shows its frame: none is shown
    // late and then dropped as it was when a frame was due only at its exact time (1 in 5 of a 24 fps film's).
    [Theory]
    [MemberData(nameof(Samples))]
    public void ClockAtTheFrameRate_ShowsEveryFrame(string name)
    {
        var (frames, _) = Expected(name, null);
        double interval = (frames[1].Time - frames[0].Time).TotalSeconds;
        using var player = new MediaPlayer(TestSamples.PathOf(name));
        player.Start();
        double clock = 0;
        int short_ = 0;
        for (int k = 0; k < frames.Count; k++, clock += interval)
        {
            var position = TimeSpan.FromSeconds(clock);
            short_ += position < frames[k].Time ? 1 : 0;

            // Decoded ahead (or the file finished), as a player keeping up would be, then one tick.
            Wait(player, () => player.IsFinished || player.Statistics.ConvertedFrames > Math.Min(k + 1, frames.Count - 1) ? player : null, []);
            var frame = player.TakeFrame(position);
            Assert.True(frame is not null, $"Tick {k} at {position} showed nothing.");
            Assert.Equal(frames[k].Time, frame.Time);
            player.Return(frame);
        }

        Assert.True(short_ > 0, "The clock never fell short of a frame's time: the test shows nothing.");
        Assert.Equal(0, player.Statistics.DroppedFrames);
    }

    [Fact]
    public void FramesAlreadyLate_AreDropped()
    {
        var (frames, _) = Expected("h264-audio-edits.mp4", null);
        using var player = new MediaPlayer(TestSamples.PathOf("h264-audio-edits.mp4"));
        player.Start();
        RgbaFrame? last = null;
        int shown = 0;
        var watch = Stopwatch.StartNew();
        while (!player.IsFinished)
        {
            Assert.True(watch.Elapsed < Patience, "The player did not finish.");
            if (player.TakeFrame(TimeSpan.MaxValue) is { } frame)
            {
                last = frame;
                shown++;
            }

            while (player.TakeAudio() is not null)
            {
            }

            Thread.Yield();
        }

        Assert.NotNull(last);
        Assert.Equal(frames[^1].Time, last.Time);
        Assert.Equal(frames[^1].Pixels, last.Pixels);
        Assert.Equal(frames.Count, shown + player.Statistics.DroppedFrames);
        Assert.Null(player.TakeFrame(TimeSpan.MaxValue));
    }

    /// <summary>Loop seeks back to the start: in MP4, and in a raw H.264 file, whose demuxer seeks to IDR pictures.</summary>
    [Theory]
    [InlineData("h264-audio-edits.mp4")]
    [InlineData("h264-raw.h264")]
    public void Loop_PlaysTheFileAgainAfterItsLastFrame(string name)
    {
        var (frames, _) = Expected(name, null);
        var interval = frames[1].Time - frames[0].Time;
        var length = frames[^1].Time + interval;
        using var player = new MediaPlayer(TestSamples.PathOf(name), new PlaybackOptions { Loop = true });
        player.Start();
        var samples = new List<float>();
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (var expected in frames)
            {
                var time = expected.Time + (length * pass);
                var frame = Wait(player, () => player.TakeFrame(time), samples);
                Assert.Equal(time, frame.Time);
                Assert.Equal(expected.Pixels, frame.Pixels);
            }
        }

        Assert.False(player.IsFinished);
        Assert.Equal(0, player.Statistics.DroppedFrames);
    }

    [Fact]
    public void Options_ChooseTheMatrixAndRange()
    {
        var options = new PlaybackOptions { Matrix = ColorMatrix.Bt2020Ncl, Range = ColorRange.Full, DecoderThreads = 1 };
        var (frames, _) = Expected("h264-audio-edits.mp4", options);
        var (plain, _) = Expected("h264-audio-edits.mp4", null);
        Assert.NotEqual(plain[0].Pixels, frames[0].Pixels);

        using var player = new MediaPlayer(TestSamples.PathOf("h264-audio-edits.mp4"), options);
        player.Start();
        var frame = Wait(player, () => player.TakeFrame(TimeSpan.Zero), []);
        Assert.Equal(frames[0].Pixels, frame.Pixels);
    }

    [Fact]
    public void Stream_PlaysAsTheFileDoes()
    {
        var (frames, _) = Expected("testsrc-420.avi", null);
        using var player = new MediaPlayer(new MemoryStream(File.ReadAllBytes(TestSamples.PathOf("testsrc-420.avi")), writable: false));
        player.Start();

        // The newest frame decoded by then: frame 3 once it is, the frames before it dropped or shown on the way.
        int shown = 0;
        RgbaFrame frame;
        do
        {
            frame = Wait(player, () => player.TakeFrame(frames[3].Time), []);
            shown++;
        }
        while (frame.Time < frames[3].Time);

        Assert.Equal(frames[3].Time, frame.Time);
        Assert.Equal(frames[3].Pixels, frame.Pixels);
        Assert.Equal(4, shown + player.Statistics.DroppedFrames);
    }

    [Fact]
    public void AFileWithoutVideo_IsRefused()
    {
        Assert.Throws<NotSupportedException>(() => new MediaPlayer(TestSamples.PathOf("aac-stereo-48k.mp4")));
    }

    [Fact]
    public void Dispose_StopsTheDecodingThreadAndStartAfterThrows()
    {
        var player = new MediaPlayer(TestSamples.PathOf("h264-audio-edits.mp4"), new PlaybackOptions { Loop = true });
        player.Start();
        player.Start();
        Wait(player, () => player.TakeFrame(TimeSpan.Zero), []);

        // Not taken from here on: the decoding thread waits on the full queues until Dispose stops it.
        Thread.Sleep(50);
        player.Dispose();
        player.Dispose();
        Assert.Throws<ObjectDisposedException>(player.Start);

        var watch = Stopwatch.StartNew();
        while (player.TakeFrame(TimeSpan.MaxValue) is not null || !player.IsFinished)
        {
            Assert.True(watch.Elapsed < Patience, "The decoding thread did not stop.");
        }

        Assert.Null(player.Error);
    }

    [Fact]
    public void Dispose_BeforeStart_Finishes()
    {
        var player = new MediaPlayer(TestSamples.PathOf("testsrc-420.avi"));
        player.Dispose();
        Assert.True(player.IsFinished);
        Assert.Null(player.TakeFrame(TimeSpan.MaxValue));
        Assert.Throws<ObjectDisposedException>(player.Start);
    }

    [Fact]
    public void ADamagedFile_PlaysUpToTheDamageAndFinishes()
    {
        // The second half of the file overwritten: chunk headers and JPEG markers alike.
        byte[] file = File.ReadAllBytes(TestSamples.PathOf("testsrc-420.avi"));
        new Random(1).NextBytes(file.AsSpan(file.Length / 2, file.Length / 4));
        using var player = new MediaPlayer(new MemoryStream(file, writable: false));
        player.Start();
        int shown = 0;
        var watch = Stopwatch.StartNew();
        while (!player.IsFinished)
        {
            Assert.True(watch.Elapsed < Patience, "The player did not finish.");
            if (player.TakeFrame(TimeSpan.MaxValue) is not null)
            {
                shown++;
            }

            while (player.TakeAudio() is not null)
            {
            }
        }

        // The frames before the damage play; the decoder's error ends the file rather than reaching the game loop.
        Assert.IsType<InvalidDataException>(player.Error);
        Assert.InRange(shown + player.Statistics.DroppedFrames, 1, 49);
    }

    [Fact]
    public void ADamagedRdd36Frame_EndsTheFile()
    {
        // On the decoder's several threads: its own exception, not an AggregateException.
        byte[] file = File.ReadAllBytes(TestSamples.PathOf("rdd36-ks-hq.mov"));
        file.AsSpan(file.Length / 2, file.Length / 4).Clear();
        using var player = new MediaPlayer(new MemoryStream(file, writable: false), new PlaybackOptions { DecoderThreads = 3 });
        player.Start();
        var watch = Stopwatch.StartNew();
        while (!player.IsFinished)
        {
            Assert.True(watch.Elapsed < Patience, "The player did not finish.");
            player.TakeFrame(TimeSpan.MaxValue);
        }

        Assert.IsType<InvalidDataException>(player.Error);
        Assert.InRange(player.Statistics.ConvertedFrames, 1, 9);
    }

    // Waits for the player to give something, taking (and keeping) its audio meanwhile so that the decoding goes on.
    private static T Wait<T>(MediaPlayer player, Func<T?> take, List<float> samples)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            // Read before taking: once finished, every frame and every chunk is queued, so one more pass that finds
            // nothing means there is nothing left (the decoding thread can finish between a take and this check).
            bool finished = player.IsFinished;
            while (player.TakeAudio() is { } chunk)
            {
                samples.AddRange(chunk.Samples);
            }

            if (take() is { } value)
            {
                return value;
            }

            Assert.True(watch.Elapsed < Patience, "The player gave nothing in time.");
            Assert.False(finished, "The player finished early.");
            Thread.Yield();
        }
    }

    // The file decoded here, as the player should: each frame's RGBA by YuvToRgba and its time from the first frame's,
    // and the AAC or MP3 decoder's output of the packets not discarded, interleaved as stereo.
    private static (List<(TimeSpan Time, byte[] Pixels)> Frames, List<float> Audio) Expected(string name, PlaybackOptions? options)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(name));
        var video = demuxer.Video!;
        IVideoDecoder decoder = video.Codec switch
        {
            CodecIds.H264 => new H264Decoder(video),
            CodecIds.Rdd36 => new ManagedCodecs.Rdd36.Rdd36Decoder(video),
            CodecIds.Mpeg2 => new ManagedCodecs.Mpeg2.Mpeg2Decoder(video),
            _ => new MjpegDecoder(video),
        };
        IAudioDecoder? aac = demuxer.Audio switch
        {
            { Codec: CodecIds.Aac } audio => new AacDecoder(audio),
            { Codec: CodecIds.Mp3 } audio => new Mp3Decoder(audio),
            { Codec: CodecIds.Opus } audio => new ManagedCodecs.Opus.OpusDecoder(audio),
            { Codec: CodecIds.AdpcmImaWav } audio => new ImaAdpcmDecoder(audio),
            { Codec: CodecIds.AdpcmMs } audio => new MsAdpcmDecoder(audio),
            { Codec: CodecIds.AdpcmG726 } audio => new G726Decoder(audio),
            { } audio when PcmDecoder.CanDecode(audio.Codec) => new PcmDecoder(audio),
            _ => null,
        };
        var frames = new List<(TimeSpan, byte[])>();
        var samples = new List<float>();
        long? first = null;
        void Add(IReadOnlyList<VideoFrame> decoded)
        {
            foreach (var frame in decoded)
            {
                first ??= frame.Pts;
                var pixels = new byte[frame.Width * frame.Height * 4];
                YuvToRgba.For(frame, options?.Matrix, options?.Range).Convert(frame, pixels);
                frames.Add((TimeSpan.FromSeconds((frame.Pts - first.Value) * (double)video.TimeBase.Numerator / video.TimeBase.Denominator), pixels));
                frame.Dispose();
            }
        }

        foreach (var packet in demuxer.ReadPackets())
        {
            if (packet.StreamIndex == video.StreamIndex)
            {
                Add(decoder.Decode(packet));
            }
            else if (aac is not null && packet.StreamIndex == demuxer.Audio!.StreamIndex)
            {
                // A packet to discard is decoded for its state, as the player does, and gives nothing.
                var frame = aac.Decode(packet);
                var right = frame.Channels > 1 ? frame.Samples[1] : frame.Samples[0];
                for (int i = 0; i < frame.SampleCount; i++)
                {
                    samples.Add(frame.Samples[0][i]);
                    samples.Add(right[i]);
                }
            }
        }

        Add(decoder.Flush());
        return (frames, samples);
    }
}
