using ManagedCodecs.Aac;
using ManagedCodecs.Containers;
using ManagedCodecs.Mp3;
using ManagedCodecs.Playback;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// <see cref="AudioPlayer"/>: every audio-only sample (.wav, raw MP3 and AAC, Ogg Opus) of one or two channels plays its decoder's
/// own output, as interleaved stereo in file order (more channels: <see cref="DownmixTests"/>); Loop plays it again; what ends the decoding is kept in Error.
/// </summary>
public class AudioPlayerTests
{
    public static TheoryData<string> Samples()
    {
        var names = new TheoryData<string>();
        if (TestSamples.Directory is null)
        {
            return names;
        }

        foreach (var file in Directory.EnumerateFiles(TestSamples.Directory).Order())
        {
            // More than two channels are downmixed: DownmixTests compares them with FFmpeg's (name.stereo.f32); ambisonics
            // are decoded as Expected says.
            if (Path.GetExtension(file) is ".wav" or ".mp3" or ".aac" or ".opus" && !File.Exists(TestSamples.ReferenceOf(file, ".stereo.f32")))
            {
                names.Add(Path.GetFileName(file));
            }
        }

        return names;
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void PlaysTheDecodersOutput(string name)
    {
        var expected = Expected(name);
        using var player = new AudioPlayer(TestSamples.PathOf(name));
        Assert.Null(Record.Exception(() => player.Start()));
        var played = Drain(player, expected.Count + 1);
        Assert.Null(player.Error);
        Assert.True(player.IsFinished);
        Assert.Equal(expected, played);
    }

    /// <summary>Loop plays the file again after its end, from its start: each pass the same samples, gapless MP3 included.</summary>
    [Theory]
    [InlineData("wav-pcm-s16.wav")]
    [InlineData("mp3-raw-cbr.mp3")]
    [InlineData("aac-pulse.aac")]
    public void Loop_PlaysTheFileAgain(string name)
    {
        var once = Expected(name);
        using var player = new AudioPlayer(TestSamples.PathOf(name), new PlaybackOptions { Loop = true });
        player.Start();
        var played = Drain(player, (once.Count * 3) + 1, stopAfter: once.Count * 3);
        Assert.Null(player.Error);
        Assert.False(player.IsFinished);
        Assert.Equal([.. once, .. once, .. once], played);
    }

    /// <summary>A file without audio, or with audio no decoder here takes, is refused when opened.</summary>
    [Fact]
    public void RefusesAFileWithoutAudioItPlays()
    {
        Assert.Throws<NotSupportedException>(() => new AudioPlayer(TestSamples.PathOf("testsrc-420.avi")));
    }

    /// <summary>A file cut short in a frame gives the audio before it, then ends with the demuxer's error in Error.</summary>
    [Fact]
    public void KeepsWhatEndsTheDecodingInError()
    {
        // Cut 10 bytes into the last ADTS frame (the file ends with it: no tag after).
        var bytes = File.ReadAllBytes(TestSamples.PathOf("aac-pulse.aac"));
        int last;
        using (var demuxer = new AdtsDemuxer(new MemoryStream(bytes)))
        {
            last = demuxer.ReadPacketInfo().Last().Size;
        }

        using var player = new AudioPlayer(new MemoryStream(bytes[..(bytes.Length - last + 10)]));
        player.Start();
        var played = Drain(player, int.MaxValue);
        Assert.True(player.IsFinished);
        Assert.IsType<InvalidDataException>(player.Error);
        Assert.NotEmpty(played);
    }

    /// <summary>Disposed without being started, the player is finished: no thread will end its queue.</summary>
    [Fact]
    public void DisposedUnstarted_IsFinished()
    {
        var player = new AudioPlayer(TestSamples.PathOf("wav-pcm-s16.wav"));
        player.Dispose();
        Assert.True(player.IsFinished);
        Assert.Throws<ObjectDisposedException>(player.Start);
    }

    /// <summary>
    /// An MXF file's mono track a channel (mxf-h264-mono4, four sines): the track <see cref="PlaybackOptions.AudioTrack"/>
    /// names is the left channel and the next the right, sample for sample what FFmpeg's <c>join</c> filter makes of the
    /// two (name.pair01.f32, name.pair23.f32); the last track, with none after it, plays on both; a track the file
    /// doesn't have is refused.
    /// </summary>
    [Theory]
    [InlineData(0, 1, "pair01", 0, "pair01", 1)]
    [InlineData(1, 2, "pair01", 1, "pair23", 0)]
    [InlineData(2, 3, "pair23", 0, "pair23", 1)]
    [InlineData(3, 4, "pair23", 1, "pair23", 1)]
    public void PlaysAnMxfFilesMonoTracksAsLeftAndRight(int track, int streamIndex, string left, int leftChannel, string right, int rightChannel)
    {
        const string Name = "mxf-h264-mono4.mxf";
        var expected = Interleave(Channel(Name, left, leftChannel), Channel(Name, right, rightChannel));
        using var player = new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = track });
        Assert.Equal(streamIndex, player.Audio.StreamIndex);
        player.Start();
        var played = Drain(player, expected.Count + 1);
        Assert.Null(player.Error);
        Assert.Equal(expected.Count, played.Count);
        Assert.Equal(expected, played);
    }

    /// <summary>
    /// <see cref="PlaybackOptions.PairMonoTracks"/> false: mxf-h264-mono4's track plays alone, its mono samples on both
    /// speakers (each a channel of FFmpeg's join of it and the next, name.pair01.f32 and name.pair23.f32), whichever
    /// track is named.
    /// </summary>
    [Theory]
    [InlineData(null, 1, "pair01", 0)]
    [InlineData(1, 2, "pair01", 1)]
    [InlineData(2, 3, "pair23", 0)]
    public void PlaysAnMxfFilesMonoTrackAloneWhenNotPaired(int? track, int streamIndex, string reference, int channel)
    {
        const string Name = "mxf-h264-mono4.mxf";
        var mono = Channel(Name, reference, channel);
        var expected = Interleave(mono, mono);
        using var player = new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = track, PairMonoTracks = false });
        Assert.Equal(streamIndex, player.Audio.StreamIndex);
        player.Start();
        var played = Drain(player, expected.Count + 1);
        Assert.Null(player.Error);
        Assert.Equal(expected, played);
        Assert.True(new PlaybackOptions().PairMonoTracks);
    }

    /// <summary>Loop plays a pair of mono tracks again as it played them, nothing of one pass waiting into the next.</summary>
    [Fact]
    public void Loop_PlaysAPairOfMonoTracksAgain()
    {
        const string Name = "mxf-h264-mono4.mxf";
        var once = Interleave(Channel(Name, "pair01", 0), Channel(Name, "pair01", 1));
        using var player = new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { Loop = true });
        player.Start();
        var played = Drain(player, (once.Count * 2) + 1, stopAfter: once.Count * 2);
        Assert.Null(player.Error);
        Assert.Equal([.. once, .. once], played);
    }

    /// <summary>
    /// <see cref="PlaybackOptions.AudioTrack"/> on tracks that are not mono (mxf-prores-pcm16's two stereo ones): the
    /// track named plays alone, as its decoder gives it. A track the file doesn't have, or a negative one, is refused,
    /// in a file with one track too.
    /// </summary>
    [Fact]
    public void PlaysTheTrackTheOptionsName()
    {
        const string Name = "mxf-prores-pcm16.mxf";
        using (var first = new AudioPlayer(TestSamples.PathOf(Name)))
        using (var second = new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = 1 }))
        {
            Assert.Equal((1, 2), (first.Audio.StreamIndex, second.Audio.StreamIndex));
            first.Start();
            second.Start();
            var (expectedFirst, expectedSecond) = (Expected(Name, 0), Expected(Name, 1));
            Assert.NotEqual(expectedFirst, expectedSecond); // 440 Hz and 660 Hz
            Assert.Equal(expectedFirst, Drain(first, expectedFirst.Count + 1));
            Assert.Equal(expectedSecond, Drain(second, expectedSecond.Count + 1));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioPlayer(TestSamples.PathOf("wav-pcm-s16.wav"), new PlaybackOptions { AudioTrack = 1 }));
    }

    /// <summary>
    /// <see cref="PlaybackOptions.AudioTrack"/> in an AVI file of three audio streams (MP3, PCM and AAC): each plays
    /// alone, as its decoder gives it, mono on both speakers (only MXF's mono tracks are paired).
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public void PlaysTheAviStreamTheOptionsName(int track, int streamIndex)
    {
        const string Name = "avi-mjpeg-three-audio.avi";
        var expected = Expected(Name, track);
        using var player = new AudioPlayer(TestSamples.PathOf(Name), new PlaybackOptions { AudioTrack = track });
        Assert.Equal(streamIndex, player.Audio.StreamIndex);
        player.Start();
        Assert.Equal(expected, Drain(player, expected.Count + 1));
        Assert.Null(player.Error);
    }

    /// <summary>
    /// The pairing itself, on hand-made 16-bit packets: a track's samples wait for the other's, whatever the packets'
    /// sizes and order; what one track has past the other's end plays beside silence; packets of other streams and
    /// discarded ones give nothing. And only an MXF file's mono tracks are a pair: elsewhere two mono tracks are two
    /// languages as likely as two channels.
    /// </summary>
    [Fact]
    public void PairsMonoTracksSampleBySample()
    {
        static AudioStreamInfo Mono(int index) => new(CodecIds.PcmS16Le, 48000, 1, 0, new Rational(1, 48000), default, index);
        static Packet Pcm(int stream, params short[] samples) =>
            new(stream, 0, samples.SelectMany(BitConverter.GetBytes).ToArray(), true, 0, 0, samples.Length);

        using var mxf = MxfDemuxer.Open(TestSamples.PathOf("mxf-h264-mono4.mxf"));
        var played = PlayedAudio.Choose(mxf, new PlaybackOptions())!;
        Assert.Equal((1, 2), (played.Track.StreamIndex, played.Right!.StreamIndex));
        played.Select(mxf);
        Assert.Equal([0, 1, 2], mxf.ReadPackets().Select(p => p.StreamIndex).Distinct().Order());

        // Not an MXF demuxer: no pair.
        Assert.Null(PlayedAudio.Choose(new Tracks(true, Mono(1), Mono(2)), new PlaybackOptions())!.Right);

        var decoding = new PlayedAudio(Mono(1), Mono(2)).Decode();
        Assert.Null(decoding.Decode(Pcm(1, 16384, 8192, 4096)));
        Assert.Null(decoding.Decode(Pcm(0, 1, 2)));
        Assert.Null(decoding.Decode(Pcm(2, -16384) with { Discard = true }));
        Assert.Equal([0.5f, -0.5f, 0.25f, -0.25f], decoding.Decode(Pcm(2, -16384, -8192))!.Samples);
        Assert.Null(decoding.Decode(Pcm(1, 2048)));
        Assert.Equal([0.125f, -0.125f, 0.0625f, -0.0625f], decoding.Decode(Pcm(2, -4096, -2048, -1024))!.Samples);
        var rest = decoding.Flush()!;
        Assert.Equal(48000, rest.SampleRate);
        Assert.Equal([0f, -0.03125f], rest.Samples);
        Assert.Null(decoding.Flush());

        // One track alone: each packet a chunk, nothing to flush.
        var alone = PlayedAudio.Choose(new Tracks(false, Mono(1)), new PlaybackOptions())!.Decode();
        Assert.Equal([0.5f, 0.5f], alone.Decode(Pcm(1, 16384))!.Samples);
        Assert.Null(alone.Flush());
    }

    /// <summary>
    /// Unset, <see cref="PlaybackOptions.AudioTrack"/> plays the track the demuxer gives unasked, wherever it is in the
    /// list; a number counts from 0 in the file's order, whichever that is.
    /// </summary>
    [Fact]
    public void PlaysTheDemuxersAudioUnasked()
    {
        static AudioStreamInfo Stereo(int index) => new(CodecIds.PcmS16Le, 48000, 2, 0, new Rational(1, 48000), default, index);
        var demuxer = new Tracks(true, Stereo(1), Stereo(2)) { Unasked = 1 };
        Assert.Equal(2, PlayedAudio.Choose(demuxer, new PlaybackOptions())!.Track.StreamIndex);
        Assert.Equal(1, PlayedAudio.Choose(demuxer, new PlaybackOptions { AudioTrack = 0 })!.Track.StreamIndex);
        Assert.Equal(1, PlayedAudio.Choose(new Tracks(true, Stereo(1), Stereo(2)), new PlaybackOptions())!.Track.StreamIndex);
    }

    private sealed class Tracks(bool several, params AudioStreamInfo[] tracks) : IDemuxer
    {
        /// <summary>Which track <see cref="Audio"/> is.</summary>
        public int Unasked { get; init; }

        public VideoStreamInfo? Video => null;

        public AudioStreamInfo? Audio => tracks[Unasked];

        public IReadOnlyList<AudioStreamInfo> AudioTracks => several ? tracks : [tracks[0]];

        public IEnumerable<Packet> ReadPackets() => [];

        public void Dispose()
        {
        }
    }

    // One channel of a stereo reference (name.pairNM.f32: FFmpeg's join of two mono tracks).
    private static float[] Channel(string name, string reference, int channel)
    {
        var bytes = File.ReadAllBytes(TestSamples.ReferenceOf(name, $".{reference}.f32"));
        var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes);
        var samples = new float[floats.Length / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = floats[(2 * i) + channel];
        }

        return samples;
    }

    private static List<float> Interleave(float[] left, float[] right)
    {
        var samples = new List<float>(left.Length * 2);
        for (int i = 0; i < left.Length; i++)
        {
            samples.Add(left[i]);
            samples.Add(right[i]);
        }

        return samples;
    }

    // The samples the player should give: each audio packet not discarded, decoded and interleaved as stereo; of
    // several tracks, the one at `track` in the demuxer's list.
    private static List<float> Expected(string name, int track = 0)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(name));
        if (track > 0)
        {
            demuxer.SelectAudio(demuxer.AudioTracks[track].StreamIndex);
        }

        var audio = demuxer.Audio!;
        IAudioDecoder decoder = audio.Codec switch
        {
            CodecIds.Aac => new AacDecoder(audio),
            CodecIds.Mp3 => new Mp3Decoder(audio),
            CodecIds.AdpcmImaWav => new ImaAdpcmDecoder(audio),
            CodecIds.AdpcmMs => new MsAdpcmDecoder(audio),
            CodecIds.AdpcmG726 => new G726Decoder(audio),
            CodecIds.Opus => new ManagedCodecs.Opus.OpusDecoder(audio),
            _ => new PcmDecoder(audio),
        };

        // Ambisonic Opus (RFC 8486's families 2 and 3) as a pair of cardioids facing left and right, (W ± Y) / 2, and
        // the non-diegetic pair after the ambisonic channels added as it is.
        bool ambisonic = audio.Codec == CodecIds.Opus && audio.CodecPrivate.Length > 18 && audio.CodecPrivate.Span[18] is 2 or 3;
        var samples = new List<float>();
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            var frame = decoder.Decode(packet);
            int square = (int)Math.Sqrt(frame.Channels);
            bool nonDiegetic = square * square != frame.Channels;
            for (int i = 0; i < frame.SampleCount; i++)
            {
                if (ambisonic)
                {
                    float w = frame.Samples[0][i];
                    float y = square >= 2 ? frame.Samples[1][i] : 0f;
                    float left = nonDiegetic ? frame.Samples[^2][i] : 0f;
                    float right = nonDiegetic ? frame.Samples[^1][i] : 0f;
                    samples.Add((0.5f * (w + y)) + left);
                    samples.Add((0.5f * (w - y)) + right);
                    continue;
                }

                samples.Add(frame.Samples[0][i]);
                samples.Add(frame.Samples[frame.Channels > 1 ? 1 : 0][i]);
            }
        }

        return samples;
    }

    // The player's samples until it finishes or gives stopAfter of them, within 30 s.
    private static List<float> Drain(AudioPlayer player, int limit, int stopAfter = int.MaxValue)
    {
        var samples = new List<float>();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (samples.Count < stopAfter && DateTime.UtcNow < deadline)
        {
            if (player.TakeAudio() is { } chunk)
            {
                samples.AddRange(chunk.Samples);
                Assert.True(samples.Count <= limit, $"More than {limit} samples.");
            }
            else if (player.IsFinished)
            {
                break;
            }
            else
            {
                Thread.Sleep(1);
            }
        }

        return samples.Count > stopAfter ? samples[..stopAfter] : samples;
    }
}
