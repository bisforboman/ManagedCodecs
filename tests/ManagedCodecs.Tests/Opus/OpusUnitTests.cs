using System.Buffers.Binary;
using ManagedCodecs.Containers;
using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// The Opus decoder's parts by their definitions: packet framing (RFC 6716 3.2) and its malformed packets (3.4), the
/// PVQ codebook (4.3.4.2), the FFT against its definition, the deterministic exp2 and cos against the runtime's, what each
/// sample reaches (the decoder's statistics), and malformed input.
/// </summary>
public class OpusUnitTests
{
    private static readonly string[] Tools =
    [
        "Silence", "Padding", "Transient", "AntiCollapse", "Intensity", "DualStereo", "PostFilter", "Boost", "Mono", "Stereo",
        "SilkNb", "SilkMb", "SilkWb", "Inactive", "Unvoiced", "Voiced", "MidOnly", "Lbrr", "Redundant", "Hybrid",
    ];

    /// <summary>A sample's name and the statistic it is named for.</summary>
    public static TheoryData<string, string> NamedSamples() => new()
    {
        { "opus-celt-2_5ms.webm", "LM0" },
        { "opus-celt-5ms.webm", "LM1" },
        { "opus-celt-10ms.webm", "LM2" },
        { "opus-celt-stereo.webm", "LM3" },
        { "opus-celt-mono.webm", "Mono" },
        { "opus-celt-40ms.webm", "TwoFrames" },
        { "opus-celt-60ms.webm", "Code3" },
        { "opus-celt-nb.webm", "End13" },
        { "opus-celt-wb.webm", "End17" },
        { "opus-celt-swb.webm", "End19" },
        { "opus-celt-transient.webm", "AntiCollapse" },
        { "opus-celt-silence.webm", "Silence" },
        { "opus-celt-24k.webm", "Intensity" },
        { "opus-celt-10ms.webm", "DualStereo" },
        { "opus-silk-nb.webm", "SilkNb" },
        { "opus-silk-mb.webm", "SilkMb" },
        { "opus-silk-wb-stereo.webm", "SilkWb" },
        { "opus-silk-wb-stereo.webm", "MidOnly" },
        { "opus-silk-nb.webm", "Voiced" },
        { "opus-silk-nb.webm", "Unvoiced" },
        { "opus-silk-nb.webm", "Inactive" },
        { "opus-silk-fec.webm", "Lbrr" },
        { "opus-silk-to-celt.webm", "Redundant" },
        { "opus-hybrid-fb.webm", "Hybrid" },
        { "opus-hybrid-swb.webm", "Hybrid" },
        { "opus-hybrid-10ms.webm", "Hybrid" },
        { "opus-hybrid-fb.webm", "Redundant" },
    };

    [Theory]
    [MemberData(nameof(NamedSamples))]
    public void EachSampleReachesWhatItIsNamedFor(string sampleName, string tool)
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf(sampleName)))
        {
            return; // make-samples.sh not run
        }

        var s = DecodeSample(sampleName);
        int count = tool switch
        {
            "LM0" => s.FramesBySize[0],
            "LM1" => s.FramesBySize[1],
            "LM2" => s.FramesBySize[2],
            "LM3" => s.FramesBySize[3],
            "TwoFrames" => s.PacketCodes[1] + s.PacketCodes[2],
            "Code3" => s.PacketCodes[3],
            "End13" => s.EndBands.GetValueOrDefault(13),
            "End17" => s.EndBands.GetValueOrDefault(17),
            "End19" => s.EndBands.GetValueOrDefault(19),
            _ => Count(s, tool),
        };
        Assert.True(count > 0, $"{sampleName} reaches no {tool}.");
    }

    /// <summary>Every tool is reached by some of the samples or the test vectors (packet padding by vector 01 alone).</summary>
    [Fact]
    public void TheSamplesAndVectorsReachEveryTool()
    {
        var all = TestSamples.WithReference(".opus.f32").Where(OpusConformanceTests.IsOpus).Select(DecodeSample).ToList();
        if (all.Count == 0)
        {
            return;
        }

        var vectors = Path.Combine(TestSamples.Directory!, "opus", "testvector01.bit");
        if (File.Exists(vectors))
        {
            var decoder = new OpusDecoder(2);
            var bytes = File.ReadAllBytes(vectors);
            for (int at = 0; at + 8 <= bytes.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
                decoder.Decode(bytes.AsSpan(at + 8, length));
                at += 8 + length;
            }

            all.Add(decoder.Statistics);
        }

        foreach (var tool in Tools)
        {
            Assert.True(all.Sum(s => Count(s, tool)) > 0, $"Nothing reaches {tool}.");
        }

        for (int lm = 0; lm < 4; lm++)
        {
            Assert.True(all.Sum(s => s.FramesBySize[lm]) > 0, $"No frame of LM {lm}.");
        }

        for (int code = 0; code < 4; code++)
        {
            Assert.True(all.Sum(s => s.PacketCodes[code]) > 0, $"No packet of code {code}.");
        }
    }

    [Fact]
    public void ParsesEachFrameCountCode()
    {
        Span<(int, int)> frames = stackalloc (int, int)[48];

        // Code 0: one frame; config 31 is CELT fullband 20 ms.
        var p = OpusPacket.Parse([31 << 3, 1, 2, 3], frames);
        Assert.Equal((1, OpusMode.Celt, 960, 21), (p.FrameCount, p.Mode, p.FrameSamples, p.EndBand));
        Assert.Equal([1, 2, 3], p.Frame(0).ToArray());

        // Code 1: two equal frames, stereo.
        p = OpusPacket.Parse([(31 << 3) | 4 | 1, 1, 2, 3, 4], frames);
        Assert.True(p.IsStereo);
        Assert.Equal([3, 4], p.Frame(1).ToArray());

        // Code 2: the first frame's size, then both; config 16 is CELT narrowband 2.5 ms.
        p = OpusPacket.Parse([(16 << 3) | 2, 1, 9, 8, 7], frames);
        Assert.Equal((120, 13), (p.FrameSamples, p.EndBand));
        Assert.Equal([9], p.Frame(0).ToArray());
        Assert.Equal([8, 7], p.Frame(1).ToArray());

        // Code 3, VBR with padding: 3 frames, padding 255 + 1 (254 + 1 bytes), sizes 1 and 2.
        var vbr = new List<byte> { (31 << 3) | 3, 0x80 | 0x40 | 3, 255, 1, 1, 2, 5, 6, 6, 7, 7, 7 };
        vbr.AddRange(new byte[255]);
        p = OpusPacket.Parse(vbr.ToArray(), frames);
        Assert.Equal(3, p.FrameCount);
        Assert.Equal([5], p.Frame(0).ToArray());
        Assert.Equal([6, 6], p.Frame(1).ToArray());
        Assert.Equal([7, 7, 7], p.Frame(2).ToArray());

        // Code 3, CBR: two frames of what is left.
        p = OpusPacket.Parse([(31 << 3) | 3, 2, 1, 2, 3, 4], frames);
        Assert.Equal([3, 4], p.Frame(1).ToArray());

        // A two-byte frame length: 252 + 4 * 1 = 256.
        var two = new byte[3 + 256 + 10];
        two[0] = (31 << 3) | 2;
        two[1] = 252;
        two[2] = 1;
        p = OpusPacket.Parse(two, frames);
        Assert.Equal((256, 10), (p.Frame(0).Length, p.Frame(1).Length));
    }

    public static TheoryData<byte[]> MalformedPackets() => new()
    {
        Array.Empty<byte>(),                                  // no TOC
        new byte[] { (31 << 3) | 1, 1, 2, 3 },                // code 1, odd length (R3)
        new byte[] { (31 << 3) | 2, 9, 1 },                   // code 2, first frame past the end (R4)
        new byte[] { (31 << 3) | 3 },                         // code 3, no count byte (R6)
        new byte[] { (31 << 3) | 3, 0 },                      // code 3, no frames (R5)
        new byte[] { (31 << 3) | 3, 7 },                      // 7 frames of 20 ms: over 120 ms (R5)
        new byte[] { (31 << 3) | 3, 0x40 | 1, 255 },          // padding length running past the end (R7)
        new byte[] { (31 << 3) | 3, 0x40 | 1, 9, 1 },         // padding longer than the packet (R7)
        new byte[] { (31 << 3) | 3, 2, 1, 2, 3 },             // CBR, not a multiple of the count (R6)
        new byte[] { (31 << 3) | 3, 0x80 | 2, 9, 1 },         // VBR, a frame past the end (R7)
    };

    [Theory]
    [MemberData(nameof(MalformedPackets))]
    public void RefusesMalformedPackets(byte[] packet)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            Span<(int, int)> frames = stackalloc (int, int)[48];
            OpusPacket.Parse(packet, frames);
        });
    }

    [Fact]
    public void RefusesAFrameOver1275Bytes()
    {
        var packet = new byte[1 + 1276];
        packet[0] = 31 << 3;
        Assert.Throws<InvalidDataException>(() =>
        {
            Span<(int, int)> frames = stackalloc (int, int)[48];
            OpusPacket.Parse(packet, frames);
        });
    }

    [Fact]
    public void CodebookSizesFollowTheirRecurrence()
    {
        // V(N,K): the integer vectors of N dimensions whose magnitudes sum to K.
        var v = CeltBands.CodebookSizes(3, 2);
        Assert.Equal(4UL, v[(2 * 3) + 1]);  // V(2,1)
        Assert.Equal(8UL, v[(2 * 3) + 2]);  // V(2,2)
        Assert.Equal(6UL, v[(3 * 3) + 1]);  // V(3,1)
        Assert.Equal(18UL, v[(3 * 3) + 2]); // V(3,2)
    }

    [Fact]
    public void TheCodebookRowsHoldEverySizeThatFits32Bits()
    {
        // The recurrence's own table against the rows: equal in each row, and the first V past a row's end over 32 bits
        // (a sum of three below 2^32, so not yet wrapped around). V grows in K, so the rest are larger still.
        int w = CeltBands.MaxPulses + 1;
        var v = CeltBands.CodebookSizes(CeltBands.MaxDimensions, CeltBands.MaxPulses);
        for (int n = 0; n <= CeltBands.MaxDimensions; n++)
        {
            var row = CeltBands.CodebookRows[n];
            for (int k = 0; k < row.Length; k++)
            {
                Assert.Equal(v[(n * w) + k], row[k]);
            }

            if (row.Length <= CeltBands.MaxPulses)
            {
                Assert.True(v[(n * w) + row.Length] > uint.MaxValue, $"V({n},{row.Length}) fits 32 bits but isn't in its row.");
            }
        }
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(4, 4)]
    [InlineData(5, 3)]
    public void EveryIndexGivesADistinctVectorOfKPulses(int n, int k)
    {
        ulong count = CeltBands.CodebookRows[n][k];
        var seen = new HashSet<string>();
        var y = new int[n];
        for (ulong i = 0; i < count; i++)
        {
            CeltBands.IndexToPulses(i, y, n, k, CeltBands.CodebookRows);
            Assert.Equal(k, y.Sum(Math.Abs));
            Assert.True(seen.Add(string.Join(",", y)), $"Index {i} repeats a vector.");
        }
    }

    [Theory]
    [InlineData(16, 80)]
    [InlineData(10, 40)]
    [InlineData(16, 1)]
    public void SilkSynthesisMatchesTheReference(int order, int length)
    {
        // Typical speech values, then the whole range (sums that wrap, outputs that saturate): the same bits either way.
        var random = new Random((order * 1000) + length);
        for (int trial = 0; trial < 400; trial++)
        {
            bool wide = trial >= 200;
            var aQ12 = new short[SilkLpc.SilkMaxOrder];
            for (int j = 0; j < order; j++)
            {
                aQ12[j] = wide ? (short)random.Next(short.MinValue, short.MaxValue + 1) : (short)random.Next(-6000, 6000);
            }

            var history = new int[SilkLpc.SilkMaxOrder + length];
            var residual = new int[length];
            for (int i = 0; i < SilkLpc.SilkMaxOrder; i++)
            {
                history[i] = wide ? random.Next(int.MinValue, int.MaxValue) : random.Next(-1 << 22, 1 << 22);
            }

            for (int i = 0; i < length; i++)
            {
                residual[i] = wide ? random.Next(int.MinValue, int.MaxValue) : random.Next(-1 << 20, 1 << 20);
            }

            int gainQ10 = wide ? random.Next(int.MinValue, int.MaxValue) : random.Next(1 << 10, 1 << 20);
            var fastState = (int[])history.Clone();
            var fast = new short[length];
            SilkLpc.Synthesis(fastState, aQ12, order, residual, fast, gainQ10, length);
            var referenceState = (int[])history.Clone();
            var reference = new short[length];
            SilkLpc.SynthesisReference(referenceState, aQ12, order, residual, reference, gainQ10, length);
            Assert.Equal(referenceState, fastState);
            Assert.Equal(reference, fast);
        }
    }

    [Theory]
    [InlineData(480)]
    [InlineData(240)]
    [InlineData(120)]
    [InlineData(60)]
    public void FftMatchesItsDefinition(int size)
    {
        var random = new Random(size);
        var input = new float[2 * size];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (float)((random.NextDouble() * 2) - 1);
        }

        var fast = new float[2 * size];
        var reference = new float[2 * size];
        CeltFft.Of(size).Inverse(input, fast);
        CeltFft.Reference(input, reference, size);
        for (int i = 0; i < fast.Length; i++)
        {
            Assert.True(Math.Abs(fast[i] - reference[i]) < 1e-4, $"Bin {i / 2}: {fast[i]} against {reference[i]}.");
        }
    }

    [Theory]
    [InlineData(480)]
    [InlineData(240)]
    [InlineData(120)]
    [InlineData(60)]
    public void FftVectorButterfliesGiveTheScalarOnesBits(int size)
    {
        var random = new Random(size + 1);
        var fft = CeltFft.Of(size);
        for (int trial = 0; trial < 20; trial++)
        {
            var vector = new float[2 * size];
            for (int i = 0; i < vector.Length; i++)
            {
                // Wide values too, where a fused multiply-add or another order of the sums would show.
                vector[i] = (float)(((random.NextDouble() * 2) - 1) * Math.Pow(10, random.Next(-3, 4)));
            }

            var scalar = (float[])vector.Clone();
            fft.Transform(vector, vector: true);
            fft.Transform(scalar, vector: false);
            Assert.Equal(scalar, vector);
        }
    }

    [Theory]
    [InlineData(1920)]
    [InlineData(960)]
    [InlineData(480)]
    [InlineData(240)]
    public void MdctVectorPathGivesTheScalarOnesBits(int n)
    {
        var random = new Random(n);
        var mdct = CeltMdct.Of(n);
        const int Stride = 2;
        for (int trial = 0; trial < 20; trial++)
        {
            var input = new float[n / 2 * Stride];
            for (int i = 0; i < input.Length; i++)
            {
                input[i] = (float)(((random.NextDouble() * 2) - 1) * Math.Pow(10, random.Next(-3, 4)));
            }

            // What the overlap adds to: the previous block's tail.
            var vector = new float[n + CeltTables.Overlap];
            for (int i = 0; i < vector.Length; i++)
            {
                vector[i] = (float)((random.NextDouble() * 2) - 1);
            }

            var scalar = (float[])vector.Clone();
            int at = ((n / 2) - CeltTables.Overlap) / 2;
            mdct.Backward(input, Stride, vector, at, vector: true);
            mdct.Backward(input, Stride, scalar, at, vector: false);
            Assert.Equal(scalar, vector);
        }
    }

    [Fact]
    public void Exp2AndCosMatchTheRuntimes()
    {
        for (float x = -40; x < 40; x += 0.0137f)
        {
            float expected = (float)Math.Pow(2, x);
            Assert.True(Math.Abs(OpusMath.Exp2(x) - expected) <= Math.Abs(expected) * 2e-7, $"2^{x}");
        }

        for (float x = 0; x <= 1; x += 0.001f)
        {
            double expected = Math.Cos(0.5 * Math.PI * x);
            Assert.True(Math.Abs(OpusMath.CosHalfPi(x) - expected) < 1e-6, $"cos(pi/2 {x})");
        }
    }

    [Fact]
    public void ALostPacketGivesAFrameOfTheLastFramesSize()
    {
        var decoder = new OpusDecoder(2);
        Assert.Equal(960, decoder.Decode(ReadOnlySpan<byte>.Empty).SampleCount);
    }

    [Fact]
    public void DecodesASilkPacketOfEachFrameSize()
    {
        // Configurations 8 to 11: wideband SILK of 10, 20, 40 and 60 ms (a frame of zero bytes past the TOC decodes too).
        var decoder = new OpusDecoder(2);
        int[] samples = [480, 960, 1920, 2880];
        for (int config = 8; config < 12; config++)
        {
            Assert.Equal(samples[config - 8], decoder.Decode([(byte)(config << 3), 0, 0]).SampleCount);
        }
    }

    [Fact]
    public void AppliesTheOpusHeadsOutputGain()
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("opus-celt-stereo.webm")))
        {
            return;
        }

        using var demuxer = Demuxer.Open(TestSamples.PathOf("opus-celt-stereo.webm"));
        var audio = demuxer.Audio!;
        var head = audio.CodecPrivate.ToArray();
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), 6 * 256); // +6 dB, Q7.8
        var plain = new OpusDecoder(audio);
        var louder = new OpusDecoder(audio with { CodecPrivate = head });
        var packet = demuxer.ReadPackets().First(p => p.StreamIndex == audio.StreamIndex);
        var a = plain.Decode(packet.Data.Span);
        var b = louder.Decode(packet.Data.Span);
        double factor = Math.Pow(10, 6.0 / 20);
        for (int i = 0; i < a.SampleCount; i++)
        {
            Assert.Equal(a.Samples[0][i] * factor, b.Samples[0][i], 1e-5);
        }
    }

    [Fact]
    public void Mp4sDopsBecomesAnOpusHead()
    {
        // dOps: version 0, 2 channels, pre-skip 312, 48000 Hz, gain -256, family 0 (big-endian).
        byte[] dOps = [0, 2, 0x01, 0x38, 0, 0, 0xBB, 0x80, 0xFF, 0x00, 0];
        var head = OpusSpecificBox.ToOpusHead(dOps);
        Assert.Equal("OpusHead"u8.ToArray(), head[..8]);
        Assert.Equal((1, 2, 312, 48000u, (short)-256, 0), (head[8], head[9], BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10)), BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12)), BinaryPrimitives.ReadInt16LittleEndian(head.AsSpan(16)), head[18]));
    }

    /// <summary>Random and cut-short packets: only InvalidDataException comes out.</summary>
    [Fact]
    public void MalformedInputThrowsOnlyInvalidData()
    {
        var random = new Random(7);
        var decoder = new OpusDecoder(2);
        for (int i = 0; i < 20000; i++)
        {
            var packet = new byte[random.Next(1, 300)];
            random.NextBytes(packet);
            try
            {
                decoder.Decode(packet);
            }
            catch (InvalidDataException)
            {
            }
        }

        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("opus-celt-transient.webm")))
        {
            return;
        }

        using var demuxer = Demuxer.Open(TestSamples.PathOf("opus-celt-transient.webm"));
        var audio = demuxer.Audio!;
        var cut = new OpusDecoder(audio);
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex).Take(10))
        {
            for (int length = 1; length <= packet.Data.Length; length++)
            {
                try
                {
                    cut.Decode(packet.Data.Span[..length]);
                }
                catch (InvalidDataException)
                {
                }
            }
        }
    }

    private static OpusStatistics DecodeSample(string sampleName)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var audio = demuxer.Audio!;
        var decoder = new OpusDecoder(audio);
        foreach (var packet in demuxer.ReadPackets().Where(p => p.StreamIndex == audio.StreamIndex))
        {
            decoder.Decode(packet.Data.Span);
        }

        return decoder.Statistics;
    }

    /// <summary>
    /// A multistream packet (RFC 7845 5.1.1) of two mono streams, the first self-delimited (RFC 6716 Appendix B) in each
    /// framing that has its own rule: code 0 (one size more), code 1 (one size for both frames), code 2 (the second
    /// frame's size after the first's). Each output channel is what its stream's packets decode to alone; a channel
    /// mapped to 255 is silent.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void DecodesSelfDelimitedStreams(int code)
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("opus-ogg-mono.opus")))
        {
            return;
        }

        using var demuxer = Demuxer.Open(TestSamples.PathOf("opus-ogg-mono.opus"));
        var packets = demuxer.ReadPackets().Select(p => p.Data.ToArray()).Where(p => (p[0] & 3) == 0).Take(12).ToList();
        Assert.Equal(12, packets.Count);

        // Three channels in Vorbis's order (left, centre, right): left and right from two uncoupled streams, the centre
        // mapped to 255. In WAVE's order (left, right, centre) they come as streams 0 and 1, then the silent one.
        byte[] head = [.. "OpusHead"u8.ToArray(), 1, 3, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 1, 2, 0, 0, 255, 1];
        var multi = new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, 3, 0, new Rational(1, 48000), head, 0));
        var first = new OpusDecoder(1);
        var second = new OpusDecoder(1);
        for (int i = 0; i + 2 < packets.Count; i += 3)
        {
            byte[] a = packets[i];
            byte[] b = packets[i + 1];
            byte[] c = packets[i + 2];
            byte toc = (byte)(a[0] & ~3);
            byte[] stream0;
            var want0 = new List<float>();
            if (code == 0)
            {
                // The first stream: a's frame with its size; the second: b as it is.
                stream0 = [toc, .. Size(a.Length - 1), .. a[1..]];
                want0.AddRange(first.Decode(a).Samples[0]);
            }
            else if (code == 1)
            {
                // Two frames of one size, a's twice: the size once.
                stream0 = [(byte)(toc | 1), .. Size(a.Length - 1), .. a[1..], .. a[1..]];
                want0.AddRange(first.Decode(a).Samples[0]);
                want0.AddRange(first.Decode(a).Samples[0]);
            }
            else
            {
                // Two frames of their own sizes (a's frame, then c's under a's TOC): the first's size, then the last's.
                byte[] other = [toc, .. c[1..]];
                stream0 = [(byte)(toc | 2), .. Size(a.Length - 1), .. Size(other.Length - 1), .. a[1..], .. other[1..]];
                want0.AddRange(first.Decode(a).Samples[0]);
                want0.AddRange(first.Decode(other).Samples[0]);
            }

            // The second stream, not self-delimited: b, or b's frame twice (code 1).
            byte[] stream1 = code == 0 ? b : [(byte)((b[0] & ~3) | 1), .. b[1..], .. b[1..]];
            var want1 = new List<float>(second.Decode(b).Samples[0]);
            if (code != 0)
            {
                want1.AddRange(second.Decode(b).Samples[0]);
            }

            var frame = multi.Decode([.. stream0, .. stream1]);
            Assert.Equal(3, frame.Channels);
            Assert.Equal(want0, frame.Samples[0]);
            Assert.Equal(want1, frame.Samples[1]);
            Assert.All(frame.Samples[2], sample => Assert.Equal(0f, sample));
        }
    }

    [Theory]
    [InlineData(255, 2, 1, 1, new byte[] { 0, 1 })] // undefined channels
    [InlineData(1, 9, 9, 0, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 })] // more than eight
    public void RefusesOtherMappingsByName(int family, int channels, int streams, int coupled, byte[] mapping)
    {
        byte[] head = [.. "OpusHead"u8.ToArray(), 1, (byte)channels, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, (byte)family, (byte)streams, (byte)coupled, .. mapping];
        Assert.Throws<NotSupportedException>(() => new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, channels, 0, new Rational(1, 48000), head, 0)));
    }

    [Theory]
    [InlineData(2, 1, 2, new byte[] { 0, 1 })] // more coupled streams than streams
    [InlineData(2, 1, 0, new byte[] { 0, 1 })] // a channel mapped past the streams
    [InlineData(3, 2, 1, new byte[] { 0, 1 })] // the table cut short
    public void RefusesAMalformedMapping(int channels, int streams, int coupled, byte[] mapping)
    {
        byte[] head = [.. "OpusHead"u8.ToArray(), 1, (byte)channels, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 1, (byte)streams, (byte)coupled, .. mapping];
        Assert.Throws<InvalidDataException>(() => new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, channels, 0, new Rational(1, 48000), head, 0)));
    }

    [Theory]
    [InlineData(2, 2, 2, 0, new byte[] { 0, 1 })] // 2: not (n + 1)² or 2 more (RFC 8486 3.1)
    [InlineData(2, 5, 5, 0, new byte[] { 0, 1, 2, 3, 4 })]
    [InlineData(2, 4, 4, 0, new byte[] { 0, 1, 2 })] // the table cut short
    [InlineData(3, 4, 2, 2, new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })] // the matrix one byte short
    [InlineData(3, 7, 7, 0, new byte[] { })]
    public void RefusesMalformedAmbisonics(int family, int channels, int streams, int coupled, byte[] rest)
    {
        byte[] head = [.. "OpusHead"u8.ToArray(), 1, (byte)channels, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, (byte)family, (byte)streams, (byte)coupled, .. rest];
        Assert.Throws<InvalidDataException>(() => new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, channels, 0, new Rational(1, 48000), head, 0)));
    }

    /// <summary>
    /// Family 3's demixing matrix (RFC 8486 3.2), on hand-made weights: each output channel a mix of the stream channels
    /// (the coupled streams' two, then the uncoupled ones), the matrix stored a column (a stream channel) at a time, each
    /// weight a 16-bit fraction of 32768; family 2's channels as they are mapped, in ACN order, not reordered.
    /// </summary>
    [Fact]
    public void MixesTheStreamsByTheDemixingMatrix()
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("opus-ogg-stereo.opus")))
        {
            return;
        }

        // A stereo packet as one coupled stream, and a mono one as an uncoupled one: three stream channels, L, R, M.
        using var stereoFile = Demuxer.Open(TestSamples.PathOf("opus-ogg-stereo.opus"));
        using var monoFile = Demuxer.Open(TestSamples.PathOf("opus-ogg-mono.opus"));
        var stereo = stereoFile.ReadPackets().Skip(3).First().Data.ToArray();
        var mono = monoFile.ReadPackets().Skip(3).First().Data.ToArray();
        var pairs = new OpusDecoder(2).Decode(stereo);
        var single = new OpusDecoder(1).Decode(mono);
        byte[] packet = [stereo[0], .. Size(stereo.Length - 1), .. stereo[1..], .. mono];
        Assert.Equal(pairs.SampleCount, single.SampleCount);

        // Four output channels (first order) from the three: the columns L, R, M.
        short[,] weights = { { 16384, 0, -8192 }, { 0, 32767, 0 }, { -32768, 0, 4096 }, { 1000, -2000, 3000 } };
        var matrix = new List<byte>();
        for (int column = 0; column < 3; column++)
        {
            for (int row = 0; row < 4; row++)
            {
                matrix.AddRange(BitConverter.GetBytes(weights[row, column]));
            }
        }

        byte[] head = [.. "OpusHead"u8.ToArray(), 1, 4, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 3, 2, 1, .. matrix];
        var frame = new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, 4, 0, new Rational(1, 48000), head, 0)).Decode(packet);
        Assert.Equal(4, frame.Channels);
        for (int row = 0; row < 4; row++)
        {
            for (int i = 0; i < frame.SampleCount; i++)
            {
                float want = 0;
                want += 1f / 32768f * weights[row, 0] * pairs.Samples[0][i];
                want += 1f / 32768f * weights[row, 1] * pairs.Samples[1][i];
                want += 1f / 32768f * weights[row, 2] * single.Samples[0][i];
                Assert.Equal(want, frame.Samples[row][i]);
            }
        }

        // Family 2, the same streams mapped M, L, R, and silence: as mapped, ACN order kept.
        byte[] mapped = [.. "OpusHead"u8.ToArray(), 1, 4, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 2, 2, 1, 2, 0, 1, 255];
        var ambisonic = new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, 4, 0, new Rational(1, 48000), mapped, 0)).Decode(packet);
        Assert.Equal(single.Samples[0], ambisonic.Samples[0]);
        Assert.Equal(pairs.Samples[0], ambisonic.Samples[1]);
        Assert.Equal(pairs.Samples[1], ambisonic.Samples[2]);
        Assert.All(ambisonic.Samples[3], sample => Assert.Equal(0f, sample));
        Assert.True(ambisonic.Ambisonic && frame.Ambisonic);
        Assert.Equal(0UL, ambisonic.ChannelMask);
    }

    [Fact]
    public void RefusesAMultistreamPacketCutShortOrOfUnequalStreams()
    {
        if (TestSamples.Directory is null || !File.Exists(TestSamples.PathOf("opus-ogg-mono.opus")))
        {
            return;
        }

        using var demuxer = Demuxer.Open(TestSamples.PathOf("opus-ogg-mono.opus"));
        var a = demuxer.ReadPackets().Select(p => p.Data.ToArray()).First(p => (p[0] & 3) == 0);
        byte[] head = [.. "OpusHead"u8.ToArray(), 1, 2, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 1, 2, 0, 0, 1];
        var multi = new OpusDecoder(new AudioStreamInfo(CodecIds.Opus, 48000, 2, 0, new Rational(1, 48000), head, 0));
        byte[] selfDelimited = [a[0], .. Size(a.Length - 1), .. a[1..]];

        // Only the first stream: the second never comes.
        Assert.Throws<InvalidDataException>(() => multi.Decode(selfDelimited));

        // The second stream twice as long (two frames).
        Assert.Throws<InvalidDataException>(() => multi.Decode([.. selfDelimited, (byte)((a[0] & ~3) | 1), .. a[1..], .. a[1..]]));
    }

    // A frame size as RFC 6716 3.2.1 codes it: one byte below 252, else two.
    private static byte[] Size(int size) => size < 252 ? [(byte)size] : [(byte)(252 + ((size - 252) & 3)), (byte)((size - 252) >> 2)];

    private static int Count(OpusStatistics s, string tool) => tool switch
    {
        "Silence" => s.SilenceFrames,
        "Padding" => s.PaddedPackets,
        "Transient" => s.TransientFrames,
        "AntiCollapse" => s.AntiCollapseFrames,
        "Intensity" => s.IntensityFrames,
        "DualStereo" => s.DualStereoFrames,
        "PostFilter" => s.PostFilterFrames,
        "Boost" => s.BoostedBands,
        "Mono" => s.MonoFrames,
        "Stereo" => s.StereoFrames,
        "SilkNb" => s.SilkBandwidths[0],
        "SilkMb" => s.SilkBandwidths[1],
        "SilkWb" => s.SilkBandwidths[2],
        "Inactive" => s.SilkSignalTypes[0],
        "Unvoiced" => s.SilkSignalTypes[1],
        "Voiced" => s.SilkSignalTypes[2],
        "MidOnly" => s.MidOnlyFrames,
        "Lbrr" => s.LbrrFrames,
        "Redundant" => s.RedundantFrames,
        "Hybrid" => s.HybridFrames,
        _ => throw new ArgumentOutOfRangeException(nameof(tool)),
    };
}
