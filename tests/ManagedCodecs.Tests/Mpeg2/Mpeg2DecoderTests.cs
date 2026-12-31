using ManagedCodecs.Containers;
using ManagedCodecs.Mpeg2;
using static ManagedCodecs.Tests.Mpeg2.Mpeg2Pictures;

namespace ManagedCodecs.Tests.Mpeg2;

/// <summary>
/// What the samples can't show: the order of frames and what is left out after a seek or an error, what is refused, and
/// the document's saturation, which FFmpeg's decoder leaves out. Pictures of 32x16 with one value each, so that a frame's
/// first sample says which it is.
/// </summary>
public class Mpeg2DecoderTests
{
    private static byte[] I(int value, int reference = 0) => [.. Picture(1, reference), .. FlatSlice(0, 2, value)];

    private static byte[] P(int value, int reference = 0) => [.. Picture(2, reference), .. FlatSlice(0, 2, value, type: 2)];

    private static byte[] CopyP() => [.. Picture(2), .. CopySlice(0, 2)];

    private static byte[] B(int value) => [.. Picture(3), .. FlatSlice(0, 2, value, type: 3)];

    // A B picture that is the mean of the two around it.
    private static byte[] MeanB() => [.. Picture(3), .. CopySlice(0, 2, type: 4)];

    private static byte[] ForwardB() => [.. Picture(3), .. CopySlice(0, 2, type: 3)];

    // Each frame's pts and first sample, once every sample of a plane is seen to be the same.
    private static List<(long Pts, int Value)> Values(IReadOnlyList<VideoFrame> frames) => frames.Select(f =>
    {
        int value = f.GetRow(0, 0)[0];
        for (int y = 0; y < f.Height; y++)
        {
            Assert.Equal(-1, f.GetRow(0, y)[..f.Width].IndexOfAnyExcept((byte)value));
        }

        return (f.Pts, value);
    }).ToList();

    [Fact]
    public void FramesComeInTheOrderTheyAreShown()
    {
        var decoder = new Mpeg2Decoder();

        Assert.Empty(decoder.Decode(Packet(0, Sequence(32, 16), Group(true), I(40))));
        Assert.Equal([(0, 40)], Values(decoder.Decode(Packet(3, P(80)))));
        Assert.Equal([(1, 60)], Values(decoder.Decode(Packet(1, MeanB()))));
        Assert.Equal([(2, 90)], Values(decoder.Decode(Packet(2, B(90)))));
        Assert.Equal([(3, 80)], Values(decoder.Decode(Packet(4, CopyP()))));
        Assert.Equal([(4, 80)], Values(decoder.Flush()));
        Assert.Empty(decoder.Flush());
    }

    // A container with decoding times only, AVI's, at two ticks a frame.
    private static Mpeg2Decoder WithDecodingTimes() =>
        new(new VideoStreamInfo(CodecIds.Mpeg2, 32, 16, 25, 0, new Rational(1, 50), default, 0) { HasDecodingTimesOnly = true });

    [Fact]
    public void WithDecodingTimesAFrameHasTheTimeOfThePictureItIsShownWith()
    {
        var decoder = WithDecodingTimes();

        Assert.Empty(decoder.Decode(Packet(0, Sequence(32, 16), Group(true), I(40))));
        Assert.Equal([(2, 40)], Values(decoder.Decode(Packet(2, P(80)))));
        Assert.Equal([(4, 60)], Values(decoder.Decode(Packet(4, MeanB()))));
        Assert.Equal([(6, 90)], Values(decoder.Decode(Packet(6, B(90)))));
        Assert.Equal([(8, 80)], Values(decoder.Decode(Packet(8, CopyP()))));
        Assert.Equal([(10, 80)], Values(decoder.Flush()));

        // After a seek, the B pictures left out take their time.
        Assert.Empty(decoder.Decode(Packet(100, Sequence(32, 16), Group(false), I(50))));
        Assert.Empty(decoder.Decode(Packet(102, MeanB())));
        Assert.Equal([(104, 50)], Values(decoder.Decode(Packet(104, P(51)))));
        Assert.Equal([(106, 51)], Values(decoder.Flush()));
    }

    [Fact]
    public void WithDecodingTimesLowDelayKeepsThePacketsTimes()
    {
        var decoder = WithDecodingTimes();

        Assert.Equal([(0, 40)], Values(decoder.Decode(Packet(0, Sequence(32, 16, lowDelay: true), I(40)))));
        Assert.Equal([(2, 41)], Values(decoder.Decode(Packet(2, P(41)))));
    }

    [Fact]
    public void WithDecodingTimesAFrameBeforeADamagedHeaderIsAnIntervalOn()
    {
        var decoder = WithDecodingTimes();
        decoder.Decode(Packet(0, Sequence(32, 16), Group(true), I(40)));
        decoder.Decode(Packet(2, P(80)));
        decoder.Decode(Packet(4, B(90)));

        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(6, FlatSlice(0, 2, 50))));
        Assert.Equal([(6, 80)], Values(decoder.Flush()));
    }

    [Fact]
    public void AFrameTheCallerWritesToIsNotAReference()
    {
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 16, lowDelay: true), I(40)))[0].GetRow(0, 0).Fill(200);

        Assert.Equal([(1, 40)], Values(decoder.Decode(Packet(1, CopyP()))));
    }

    [Fact]
    public void LowDelayShowsEveryPictureAtOnce()
    {
        var decoder = new Mpeg2Decoder();

        Assert.Equal([(0, 40)], Values(decoder.Decode(Packet(0, Sequence(32, 16, lowDelay: true), I(40)))));
        Assert.Equal([(1, 41)], Values(decoder.Decode(Packet(1, P(41)))));
        Assert.Empty(decoder.Flush());
    }

    [Fact]
    public void ADiscardedPacketsFrameIsDecodedAndNotReturned()
    {
        var decoder = new Mpeg2Decoder();

        Assert.Empty(decoder.Decode(Packet(0, Sequence(32, 16), I(40)) with { Discard = true }));
        Assert.Empty(decoder.Decode(Packet(1, CopyP())));
        Assert.Equal([(1, 40)], Values(decoder.Flush()));
    }

    [Fact]
    public void AfterASeekPicturesWaitForTheirReferences()
    {
        // P, then an open group whose B pictures lean on the P that was left out.
        var decoder = new Mpeg2Decoder();

        Assert.Empty(decoder.Decode(Packet(0, Sequence(32, 16), CopyP())));
        Assert.Empty(decoder.Decode(Packet(3, Group(false), I(40))));
        Assert.Empty(decoder.Decode(Packet(1, MeanB())));
        Assert.Equal([(3, 40)], Values(decoder.Decode(Packet(4, P(50)))));
        Assert.Equal([(4, 50)], Values(decoder.Flush()));
    }

    [Fact]
    public void AClosedGroupsBPicturesNeedOnlyTheLaterReference()
    {
        var decoder = new Mpeg2Decoder();

        Assert.Empty(decoder.Decode(Packet(2, Sequence(32, 16), Group(true), I(40))));
        Assert.Equal([(0, 90)], Values(decoder.Decode(Packet(0, B(90)))));

        // One that does predict from the earlier isn't what its group says.
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(1, ForwardB())));
        Assert.Equal([(2, 40)], Values(decoder.Flush()));
    }

    [Fact]
    public void PacketsBeforeTheFirstSequenceHeaderAreLeftOut()
    {
        var decoder = new Mpeg2Decoder();

        Assert.Empty(decoder.Decode(Packet(0, I(40))));
        Assert.Empty(decoder.Decode(Packet(1, Sequence(32, 16), I(50))));
        Assert.Equal([(1, 50)], Values(decoder.Flush()));
    }

    [Fact]
    public void TheContainersHeadersComeFirst()
    {
        var stream = new VideoStreamInfo(CodecIds.Mpeg2, 32, 16, 25, 0, new Rational(1, 25), Sequence(32, 16), 0);
        var decoder = new Mpeg2Decoder(stream);

        decoder.Decode(Packet(0, I(40)));

        Assert.Equal([(0, 40)], Values(decoder.Flush()));
    }

    [Fact]
    public void ANewSizeShowsWhatIsHeldAndStartsAgain()
    {
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 16), I(40)));

        Assert.Equal([(0, 40)], Values(decoder.Decode(Packet(1, Sequence(30, 16), I(50)))));
        var frame = Assert.Single(decoder.Flush());
        Assert.Equal((30, 50), (frame.Width, frame.GetRow(0, 0)[29]));

        // And a P picture of a new size has nothing to be predicted from.
        decoder.Decode(Packet(2, Sequence(32, 16), I(40)));
        Assert.Single(decoder.Decode(Packet(3, Sequence(30, 16), CopyP())));
        Assert.Empty(decoder.Flush());
    }

    [Fact]
    public void AMissingRowOrMacroblockIsAnError()
    {
        // Pictures are decoded into used buffers: what isn't there must not show what was.
        var decoder = new Mpeg2Decoder();
        byte[] sequence = Sequence(32, 32);
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(0, 2, 40), new byte[32])));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(1, 2, 40), new byte[32])));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(0, 1, 40), FlatSlice(1, 2, 40), new byte[32])));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(0, 3, 40), FlatSlice(1, 2, 40), new byte[32])));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(0, 2, 40), FlatSlice(1, 2, 40), FlatSlice(2, 2, 40))));
        Assert.Empty(decoder.Flush());

        decoder.Decode(Packet(0, sequence, Picture(1), FlatSlice(0, 2, 40), FlatSlice(1, 2, 40)));

        // In a P picture a lost slice isn't one of skipped macroblocks, which would repeat the reference.
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(1, Picture(2), CopySlice(1, 2), new byte[32])));
        Assert.Equal([(0, 40)], Values(decoder.Flush()));
    }

    [Fact]
    public void ALargePictureOfAFewBytesIsRefusedBeforeItsFrameIsMade()
    {
        var decoder = new Mpeg2Decoder();
        long before = GC.GetAllocatedBytesForCurrentThread();

        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, Sequence(4080, 4080), I(40))));

        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1_000_000);
    }

    [Fact]
    public void ADamagedBPictureIsLostAlone()
    {
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 16), I(40)));
        decoder.Decode(Packet(3, P(80)));

        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(1, Picture(3), FlatSlice(0, 1, 90, type: 3))));
        Assert.Equal([(2, 60)], Values(decoder.Decode(Packet(2, MeanB()))));
        Assert.Equal([(3, 80)], Values(decoder.Flush()));
    }

    [Fact]
    public void AfterADamagedReferenceNothingShowsUpToTheNextIntraPicture()
    {
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 16), I(40)));

        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(3, Picture(2), FlatSlice(0, 1, 80, type: 2))));

        // The frame held back is whole, and comes with the next call.
        Assert.Equal([(0, 40)], Values(decoder.Decode(Packet(1, MeanB()))));
        Assert.Empty(decoder.Decode(Packet(6, CopyP())));
        Assert.Empty(decoder.Decode(Packet(7, I(70))));
        Assert.Equal([(7, 70)], Values(decoder.Flush()));
    }

    // Two fields of 32x16: a frame of 32x32, whose lines alternate.
    private static byte[] Field(int type, int structure, int value, int reference) => [.. Picture(type, reference, structure), .. FlatSlice(0, 2, value, type)];

    private static (long Pts, int Top, int Bottom)[] Fields(IReadOnlyList<VideoFrame> frames) =>
        frames.Select(f => (f.Pts, (int)f.GetRow(0, 0)[0], (int)f.GetRow(0, 1)[0])).ToArray();

    [Fact]
    public void AFieldLostTakesItsFrameAndNoOther()
    {
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 32, progressive: false), Field(1, 1, 40, 0), Field(1, 2, 50, 0)));
        decoder.Decode(Packet(3, Field(2, 1, 60, 3), Field(2, 2, 70, 3)));

        // A B frame's first field is damaged; its second, in the next packet, must not pair up with the next frame's first.
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(1, Picture(3, 1, 1), FlatSlice(0, 1, 90, type: 3))));
        Assert.Empty(decoder.Decode(Packet(1, Field(3, 2, 100, 1))));
        Assert.Empty(decoder.Decode(Packet(2, Field(3, 1, 110, 2))));
        Assert.Equal([(2, 110, 120)], Fields(decoder.Decode(Packet(2, Field(3, 2, 120, 2)))));
        Assert.Equal([(3, 60, 70)], Fields(decoder.Flush()));
    }

    [Fact]
    public void AFrameWithOneFieldIsAnError()
    {
        // The B frame's second field never comes; the frame after it is an I frame, lost with the error and its second field too.
        var decoder = new Mpeg2Decoder();
        decoder.Decode(Packet(0, Sequence(32, 32, progressive: false), Field(1, 1, 40, 0), Field(1, 2, 50, 0)));
        decoder.Decode(Packet(2, Field(2, 1, 60, 2), Field(2, 2, 70, 2)));
        Assert.Empty(decoder.Decode(Packet(1, Field(3, 1, 90, 1))));

        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(3, Field(1, 1, 100, 3))));
        Assert.Equal([(2, 60, 70)], Fields(decoder.Decode(Packet(3, Field(1, 2, 110, 3)))));
        Assert.Empty(decoder.Decode(Packet(4, Field(1, 1, 120, 4), Field(1, 2, 130, 4))));
        Assert.Equal([(4, 120, 130)], Fields(decoder.Flush()));
    }

    [Fact]
    public void FieldsThatAreNoPairAreAnError()
    {
        // Twice the same parity, and a field picture in a progressive sequence.
        var decoder = new Mpeg2Decoder();
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, Sequence(32, 32, progressive: false), Field(1, 1, 40, 0), Field(1, 1, 50, 0))));
        Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, Sequence(32, 16), Field(1, 1, 40, 0), Field(1, 2, 50, 0))));
        Assert.Empty(decoder.Flush());
    }

    [Fact]
    public void Mpeg1IsRefusedByName()
    {
        var exception = Assert.Throws<NotSupportedException>(() => new Mpeg2Decoder().Decode(Packet(0, Sequence(32, 16)[..12], I(40))));
        Assert.Contains("MPEG-1", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    public void ScalableStreamsAreRefused(int extension) =>
        Assert.Throws<NotSupportedException>(() => new Mpeg2Decoder().Decode(Packet(0, Sequence(32, 16), Unit(0xB5, $"{extension}:4 0:28"), I(40))));

    [Theory]
    [InlineData("0:5 0 1 1")] // quantiser_scale_code 0
    [InlineData("2:5 0 1 00")] // no such macroblock_type
    [InlineData("2:5 0 0000000001 1")] // no such address increment
    [InlineData("2:5 0 1 1 100 000001 1:6 0:12 10")] // an escape's level of 0
    [InlineData("2:5 0 1 1 100 000001 63:6 1:12 10")] // past the 64th coefficient
    [InlineData("2:5 0 1 1 100 0000000000000001")] // no such coefficient
    public void DamagedSlicesAreErrors(string slice) =>
        Assert.Throws<InvalidDataException>(() => new Mpeg2Decoder().Decode(Packet(0, Sequence(32, 16), Picture(1), Unit(1, slice + " 0:200"))));

    [Fact]
    public void SkippingInAnIntraPictureIsAnError() =>
        Assert.Throws<InvalidDataException>(() => new Mpeg2Decoder().Decode(Packet(
            0, Sequence(48, 16), Picture(1), Unit(1, "2:5 0 1 1 10010 10010 10010 10010 0010 0010 011 1 10010 10010 10010 10010 0010 0010"))));

    [Fact]
    public void CoefficientsAreSaturated()
    {
        // 7.4.3: 2 * 2047 * 16 * 62 / 32 is far over 2047, and FFmpeg's decoder keeps it (so no sample can have one).
        // The first block's second coefficient, both ways; the DC is 1024 and the sum odd, so 7.4.4 changes nothing.
        foreach (int level in new[] { 2047, -2047 })
        {
            var decoder = new Mpeg2Decoder();
            string blocks = $"100 000001 0:6 {level & 0xFFF}:12 10 10010 10010 10010 0010 0010";
            decoder.Decode(Packet(0, Sequence(16, 16), Picture(1), Unit(1, $"31:5 0 1 1 {blocks}")));
            using var frame = Assert.Single(decoder.Flush());
            var block = new short[64];
            block[0] = 1024;
            block[1] = (short)(level > 0 ? 2047 : -2048);

            // -2048 leaves the sum even.
            block[63] = (short)(level > 0 ? 0 : 1);
            var expected = new byte[64];
            SimpleIdct.PutScalar(block, expected, 8);
            for (int y = 0; y < 8; y++)
            {
                Assert.True(expected.AsSpan(y * 8, 8).SequenceEqual(frame.GetRow(0, y)[..8]), $"Level {level}, row {y}.");
            }
        }
    }

    [Fact]
    public void VectorsOutOfThePictureReadItsEdges()
    {
        // The document forbids them (7.6.3.8) and FFmpeg leaves the macroblock as it was, so no sample has one. The left
        // macroblock is 40 and the right 80; the first vector is -7.5 samples both ways, the second 7.5 (as -1 more, wrapped).
        var decoder = new Mpeg2Decoder();
        string left = "1 1 111110 39:7 10 10010 10010 10010 0010 0010"; // -88 from 128: 7 bits, -88 + 127
        string right = "1 1 11110 40:6 10 10010 10010 10010 0010 0010"; // 40 more
        decoder.Decode(Packet(0, Sequence(32, 16), Picture(1), Unit(1, $"2:5 0 {left} {right}")));
        Assert.Single(decoder.Decode(Packet(1, Picture(2), Unit(1, "2:5 0 1 001 0000001101 1 0000001101 1 1 001 001 1 001 1"))));

        using var frame = Assert.Single(decoder.Flush());
        for (int y = 0; y < 16; y++)
        {
            Assert.Equal(-1, frame.GetRow(0, y)[..16].IndexOfAnyExcept((byte)40));
            Assert.Equal(-1, frame.GetRow(0, y)[16..32].IndexOfAnyExcept((byte)80));
        }
    }

    [Fact]
    public async Task TheAsynchronousCallsGiveTheSame()
    {
        var decoder = new Mpeg2Decoder();
        Assert.Empty(await decoder.DecodeAsync(Packet(0, Sequence(32, 16), I(40))));
        Assert.Equal([(0, 40)], Values(await decoder.FlushAsync()));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await decoder.DecodeAsync(Packet(0, I(40)), new CancellationToken(true)));
    }

    [Fact]
    public void WithThreadsTheFirstSlicesErrorIsThrown()
    {
        // The second row is missing, and the third is damaged in another way, which the threads find first or not.
        byte[] damaged = Unit(3, "2:5 0 1 1 100 000001 1:6 0:12 10 0:200");
        byte[][] picture = [Sequence(32, 48), Picture(1), FlatSlice(0, 2, 40), damaged, new byte[32]];
        for (int round = 0; round < 50; round++)
        {
            var decoder = new Mpeg2Decoder { Threads = 3 };
            var exception = Assert.Throws<InvalidDataException>(() => decoder.Decode(Packet(0, picture)));
            Assert.Contains("doesn't start where", exception.Message, StringComparison.Ordinal);

            // And the next picture is none the worse.
            decoder.Decode(Packet(1, Sequence(32, 48), Picture(1), FlatSlice(0, 2, 50), FlatSlice(1, 2, 50), FlatSlice(2, 2, 50)));
            Assert.Equal([(1, 50)], Values(decoder.Flush()));
        }
    }

    [Fact]
    public void WithThreadsAPictureBegunInTheContainersHeadersGoesOn()
    {
        byte[] start = [.. Sequence(32, 32), .. Picture(1), .. FlatSlice(0, 2, 40)];
        var stream = new VideoStreamInfo(CodecIds.Mpeg2, 32, 32, 25, 0, new Rational(1, 25), start, 0);
        var decoder = new Mpeg2Decoder(stream) { Threads = 2 };

        decoder.Decode(Packet(0, FlatSlice(1, 2, 40)));

        Assert.Equal([(0, 40)], Values(decoder.Flush()));
    }

    [Theory]
    [InlineData("mpeg2-ipb.mkv")]
    [InlineData("mpeg2-interlaced.mkv")]
    public void WithThreadsDamagedStreamsGiveTheSame(string sampleName)
    {
        if (TestSamples.Directory is null)
        {
            return;
        }

        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var video = demuxer.Video!;
        var packets = demuxer.ReadPackets().Where(p => p.StreamIndex == video.StreamIndex).Select(p => p with { Data = p.Data.ToArray() }).ToList();
        var random = new Random(638);
        int failures = 0;
        for (int round = 0; round < 12; round++)
        {
            var one = new Mpeg2Decoder(video);
            var several = new Mpeg2Decoder(video) { Threads = 3 };
            foreach (var packet in packets)
            {
                var data = packet.Data.ToArray();
                if (random.Next(3) == 0)
                {
                    for (int i = random.Next(1, 4); i > 0; i--)
                    {
                        data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
                    }
                }

                string expected = Outcome(() => one.Decode(packet with { Data = data }));
                Assert.Equal(expected, Outcome(() => several.Decode(packet with { Data = data })));
                failures += expected.StartsWith("MPEG-2", StringComparison.Ordinal) ? 1 : 0;
            }

            Assert.Equal(Outcome(one.Flush), Outcome(several.Flush));
        }

        Assert.True(failures > 10, $"Only {failures} packets failed.");

        static string Outcome(Func<IReadOnlyList<VideoFrame>> decode)
        {
            try
            {
                return string.Join(' ', decode().Select(f => $"{f.Pts}:{FrameMd5.Hash(f)}"));
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException)
            {
                return e.Message;
            }
        }
    }

    [Fact]
    public void FlushEndsItsThreads()
    {
        var decoder = new Mpeg2Decoder { Threads = 3 };
        for (int round = 0; round < 3; round++)
        {
            decoder.Decode(Packet(0, Sequence(32, 48), Picture(1), FlatSlice(0, 2, 50), FlatSlice(1, 2, 50), FlatSlice(2, 2, 50)));
            Assert.Equal(2, decoder.LiveThreads);
            Assert.Single(decoder.Flush());

            // Well within the two seconds after which they would end by themselves.
            Assert.True(SpinWait.SpinUntil(() => decoder.LiveThreads == 0, TimeSpan.FromSeconds(1.5)), "The threads did not end.");
        }
    }

    [Fact]
    public void NeedsAThread()
    {
        Assert.Equal(1, new Mpeg2Decoder().Threads);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Mpeg2Decoder { Threads = 0 });
    }
}
