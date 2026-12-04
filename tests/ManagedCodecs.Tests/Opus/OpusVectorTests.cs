using System.Buffers.Binary;
using System.Diagnostics;
using ManagedCodecs.Opus;

namespace ManagedCodecs.Tests.Opus;

/// <summary>
/// RFC 8251's test vectors (samples/opus/, tools/opus-vectors.sh), the RFC's own conformance test (RFC 6716 6): each
/// bitstream decoded at 48 kHz in stereo, every packet's final range equal to the encoder's (every symbol read as the
/// encoder wrote it), and the output within <c>opus_compare</c>'s thresholds of the reference decoder's (the .dec
/// file, or the .m one, which leaves out intensity stereo's phase shift; RFC 8251 11 accepts either).
/// </summary>
public class OpusVectorTests
{
    /// <summary>The vectors this decoder takes so far: those of CELT packets only, and of SILK only.</summary>
    public static TheoryData<string> CeltVectors() => new(Available(Decodable));

    /// <summary>The vectors of CELT packets alone (01, 07, 11) or SILK alone (02 to 04: narrowband, mediumband, wideband).</summary>
    private static readonly string[] Decodable = ["01", "02", "03", "04", "05", "06", "07", "08", "09", "10", "11", "12"];

    /// <summary>
    /// The bitstreams with final ranges: those vectors, and RFC 6716's encoder's own of what they lack
    /// (samples/opus-rfc/, tools/make-opus-rfc-samples.sh: silent frames, a low rate).
    /// </summary>
    public static TheoryData<string> Bitstreams()
    {
        // Names relative to samples/ (test names cut long paths short, and filters go by them).
        var data = new TheoryData<string>();
        foreach (var vector in Available(Decodable))
        {
            data.Add($"opus/testvector{vector}");
        }

        string? rfc = TestSamples.Directory is { } samples ? Path.Combine(samples, "opus-rfc") : null;
        foreach (var file in rfc is not null && Directory.Exists(rfc) ? Directory.GetFiles(rfc, "*.bit").Order().ToArray() : [])
        {
            data.Add($"opus-rfc/{Path.GetFileNameWithoutExtension(file)}");
        }

        return data;
    }

    /// <summary>
    /// The bitstreams with the reference decoder's output beside them: the vectors, the RFC encoder's CELT splice and its
    /// hybrid stream with lost packets.
    /// </summary>
    public static TheoryData<string> WithOutput()
    {
        var data = new TheoryData<string>();
        foreach (var vector in Available(Decodable))
        {
            data.Add($"opus/testvector{vector}");
        }

        // hybrid-loss: a hybrid frame's CELT part is concealed with noise, from the range decoder's state as the
        // reference's is.
        foreach (var name in new[] { "celt-switch", "hybrid-loss" })
        {
            if (TestSamples.Directory is { } samples && File.Exists(Path.Combine(samples, "opus-rfc", name + ".dec")))
            {
                data.Add($"opus-rfc/{name}");
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Bitstreams))]
    public void FinalRangesMatchTheEncoders(string name)
    {
        var decoder = new OpusDecoder(2);
        int packet = 0;
        foreach (var (data, finalRange) in PacketsOf(TestSamples.PathOf(name + ".bit")))
        {
            decoder.Decode(data);

            // A packet from another encoder has none recorded (0), and a lost one none at all: opus_demo checks neither.
            Assert.True(finalRange == 0 || finalRange == decoder.FinalRange, $"Packet {packet}: final range {decoder.FinalRange:x8}, the encoder's {finalRange:x8}.");
            packet++;
        }
    }

    /// <summary>
    /// Sharper than opus_compare: every 16-bit sample within one step of the reference decoder's .dec (with intensity
    /// stereo's phase shift, as libopus decodes; over 99.9% of them equal, 2026-11-29). Without the shift the
    /// differences reach thousands of steps.
    /// </summary>
    [Theory]
    [MemberData(nameof(WithOutput))]
    public void MatchesTheReferenceDecoderWithinOneStep(string name)
    {
        var decoded = Decode(TestSamples.PathOf(name + ".bit"));
        var reference = File.ReadAllBytes(TestSamples.PathOf(name + ".dec"));
        Assert.Equal(reference.Length, decoded.Length);
        for (int i = 0; i < reference.Length; i += 2)
        {
            int ours = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i));
            int theirs = BinaryPrimitives.ReadInt16LittleEndian(reference.AsSpan(i));
            Assert.True(Math.Abs(ours - theirs) <= 1, $"Sample {i / 4}, channel {(i / 2) % 2}: {ours}, the reference's {theirs}.");
        }
    }

    /// <summary>SILK alone is integer throughout, its resampler the reference's: every sample the reference decoder's.</summary>
    [Theory]
    [MemberData(nameof(SilkVectors))]
    public void SilkMatchesTheReferenceDecoderExactly(string name)
    {
        var decoded = Decode(TestSamples.PathOf(name + ".bit"));
        var reference = File.ReadAllBytes(TestSamples.PathOf(name + ".dec"));
        Assert.Equal(reference.Length, decoded.Length);
        int first = decoded.AsSpan().CommonPrefixLength(reference);
        Assert.True(first == reference.Length, $"Sample {first / 4}, channel {(first / 2) % 2} differs first.");
    }

    /// <summary>
    /// In-band FEC (samples/opus-rfc/silk-fec: libopus's SILK with LBRR frames, packets dropped), decoded as opus_demo's
    /// -inbandfec does, a packet behind: a packet after a lost one recovers it (<see cref="OpusDecoder.Recover"/>),
    /// before it is decoded itself; two lost in a row, the first is concealed. Every sample the reference decoder's.
    /// </summary>
    [Fact]
    public void FecMatchesTheReferenceDecoderExactly()
    {
        if (TestSamples.Directory is not { } samples || !File.Exists(Path.Combine(samples, "opus-rfc", "silk-fec.dec")))
        {
            return;
        }

        var packets = PacketsOf(Path.Combine(samples, "opus-rfc", "silk-fec.bit")).Select(p => p.Data).ToArray();
        var decoder = new OpusDecoder(2);
        var output = new List<byte>();
        for (int i = 1; i < packets.Length; i++)
        {
            var frame = packets[i - 1].Length > 0 ? decoder.Decode(packets[i - 1]) : decoder.Recover(packets[i]);
            AppendPcm(output, frame);
        }

        var reference = File.ReadAllBytes(Path.Combine(samples, "opus-rfc", "silk-fec.dec"));
        Assert.Equal(reference.Length, output.Count);
        int first = output.ToArray().AsSpan().CommonPrefixLength(reference);
        Assert.True(first == reference.Length, $"Sample {first / 4}, channel {(first / 2) % 2} differs first.");
        Assert.True(decoder.Statistics.RecoveredFrames >= 5, $"{decoder.Statistics.RecoveredFrames} frames recovered.");
        Assert.Equal(0, decoder.Statistics.HybridFrames + decoder.Statistics.FramesBySize.Sum());
    }

    /// <summary>
    /// CELT with lost packets (samples/opus-rfc/celt-loss: 20 ms stereo, then 10 ms mono, dropped alone, in pairs and in
    /// runs of eight), against the reference decoder's concealment (RFC 6716 4.4, not normative): the last pitch period
    /// repeated through linear prediction for up to four frames, then noise. The prediction is of order 24 on a tone, so
    /// the history's last-bit differences (float, as every CELT frame is) grow in it: a concealed frame is held to a
    /// signal-to-noise ratio, every other one to a step (2026-12-03: concealed frames 38 dB and up; the fading
    /// concealment before it, 0 to 3).
    /// </summary>
    [Fact]
    public void CeltConcealmentFollowsTheReferenceDecoder()
    {
        if (TestSamples.Directory is not { } samples || !File.Exists(Path.Combine(samples, "opus-rfc", "celt-loss.dec")))
        {
            return;
        }

        var reference = File.ReadAllBytes(Path.Combine(samples, "opus-rfc", "celt-loss.dec"));
        var decoder = new OpusDecoder(2);
        int at = 0;
        int packet = 0;
        int lost = 0;
        bool afterLoss = false;
        foreach (var (data, _) in PacketsOf(Path.Combine(samples, "opus-rfc", "celt-loss.bit")))
        {
            var pcm = new List<byte>();
            AppendPcm(pcm, decoder.Decode(data));
            var output = pcm.ToArray();
            double signal = 0;
            double noise = 0;
            for (int i = 0; i < output.Length; i += 2, at += 2)
            {
                int ours = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(i));
                int theirs = BinaryPrimitives.ReadInt16LittleEndian(reference.AsSpan(at));
                signal += (double)theirs * theirs;
                noise += (double)(ours - theirs) * (ours - theirs);
                if (data.Length > 0 && !afterLoss)
                {
                    Assert.True(Math.Abs(ours - theirs) <= 1, $"Packet {packet}, sample {i / 4}, channel {(i / 2) % 2}: {ours}, the reference's {theirs}.");
                }
            }

            if (data.Length == 0)
            {
                lost++;

                // 30 dB; a frame the reference silences (its synthesis louder than the history), silent here too.
                Assert.True(noise <= signal / 1000, $"Packet {packet} (lost): {10 * Math.Log10(signal / noise):F1} dB from the reference's.");
            }

            afterLoss = data.Length == 0;
            packet++;
        }

        Assert.Equal(reference.Length, at);
        Assert.Equal(26, lost);
        Assert.Equal(26, decoder.Statistics.ConcealedCeltFrames);
    }

    /// <summary>
    /// Mode switches without a redundant frame (samples/opus-rfc/mode-switch: CELT, SILK and hybrid streams spliced, at
    /// 20, 10, 5 and 2.5 ms), against the reference decoder (RFC 6716 4.5.2, not normative): the new frame's first
    /// 2.5 ms are the old mode's concealment, then it fades in over the next 2.5 ms (over the first 2.5 ms in a shorter
    /// frame). Into CELT, SILK's concealment is the reference's: within a step. Out of CELT, CELT's concealment grows the
    /// history's last-bit differences as on a loss: the first 5 ms are held to 40 dB (2026-12-04: 49 dB and up), the rest
    /// to a step.
    /// </summary>
    [Fact]
    public void SwitchesWithoutARedundantFrameFollowTheReferenceDecoder()
    {
        if (TestSamples.Directory is not { } samples || !File.Exists(Path.Combine(samples, "opus-rfc", "mode-switch.dec")))
        {
            return;
        }

        var reference = File.ReadAllBytes(Path.Combine(samples, "opus-rfc", "mode-switch.dec"));
        var decoder = new OpusDecoder(2);
        int at = 0;
        int packet = 0;
        int outOfCelt = 0;
        bool wasCelt = false;
        foreach (var (data, _) in PacketsOf(Path.Combine(samples, "opus-rfc", "mode-switch.bit")))
        {
            bool celt = data[0] >> 3 >= 16;
            bool fromCelt = wasCelt && !celt;
            var pcm = new List<byte>();
            AppendPcm(pcm, decoder.Decode(data));
            var output = pcm.ToArray();
            double signal = 0;
            double noise = 0;
            for (int i = 0; i < output.Length; i += 2, at += 2)
            {
                int ours = BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(i));
                int theirs = BinaryPrimitives.ReadInt16LittleEndian(reference.AsSpan(at));
                if (fromCelt && i < 240 * 4)
                {
                    signal += (double)theirs * theirs;
                    noise += (double)(ours - theirs) * (ours - theirs);
                }
                else
                {
                    Assert.True(Math.Abs(ours - theirs) <= 1, $"Packet {packet}, sample {i / 4}, channel {(i / 2) % 2}: {ours}, the reference's {theirs}.");
                }
            }

            if (fromCelt)
            {
                outOfCelt++;
                Assert.True(noise <= signal / 10000, $"Packet {packet} (out of CELT): {10 * Math.Log10(signal / noise):F1} dB from the reference's.");
            }

            wasCelt = celt;
            packet++;
        }

        Assert.Equal(reference.Length, at);
        Assert.Equal(7, outOfCelt);
        Assert.Equal(13, decoder.Statistics.Transitions);
        Assert.Equal(0, decoder.Statistics.RedundantFrames);
    }

    /// <summary>
    /// Vector 12's SILK packets before its first hybrid one (386, 20 ms each): narrowband, mediumband and wideband in
    /// turn, the internal rate and resampler changing mid-stream. Every final range and sample the reference's.
    /// </summary>
    [Fact]
    public void Vector12sSilkPartMatchesTheReferenceDecoderExactly()
    {
        if (VectorDirectory is null || !File.Exists(Path.Combine(VectorDirectory, "testvector12.bit")))
        {
            return;
        }

        var decoder = new OpusDecoder(2);
        var reference = File.ReadAllBytes(Path.Combine(VectorDirectory, "testvector12.dec"));
        int at = 0;
        int packet = 0;
        var bandwidths = new HashSet<int>();
        foreach (var (data, finalRange) in PacketsOf(Path.Combine(VectorDirectory, "testvector12.bit")))
        {
            int config = data[0] >> 3;
            if (config >= 12)
            {
                break;
            }

            bandwidths.Add(OpusPacket.Bandwidth(config));
            var frame = decoder.Decode(data);
            Assert.True(finalRange == decoder.FinalRange, $"Packet {packet}: final range {decoder.FinalRange:x8}, the encoder's {finalRange:x8}.");
            for (int i = 0; i < frame.SampleCount; i++, at += 4)
            {
                for (int c = 0; c < 2; c++)
                {
                    int ours = (int)Math.Round(frame.Samples[c][i] * 32768.0);
                    int theirs = BinaryPrimitives.ReadInt16LittleEndian(reference.AsSpan(at + (2 * c)));
                    Assert.True(ours == theirs, $"Packet {packet}, sample {i}, channel {c}: {ours}, the reference's {theirs}.");
                }
            }

            packet++;
        }

        Assert.Equal(386, packet);
        Assert.Equal(3, bandwidths.Count);
    }

    /// <summary>
    /// The vectors of SILK packets alone, and the RFC encoder's SILK splice (stereo, mono, stereo) and SILK with lost
    /// packets (its concealment is the reference's too).
    /// </summary>
    public static TheoryData<string> SilkVectors()
    {
        var data = new TheoryData<string>();
        foreach (var vector in Available("02", "03", "04"))
        {
            data.Add($"opus/testvector{vector}");
        }

        foreach (var name in new[] { "silk-switch", "silk-loss" })
        {
            if (TestSamples.Directory is { } samples && File.Exists(Path.Combine(samples, "opus-rfc", name + ".dec")))
            {
                data.Add($"opus-rfc/{name}");
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CeltVectors))]
    public void PassesOpusCompare(string vector)
    {
        string decoded = Path.Combine(Path.GetTempPath(), $"opus-vector-{vector}-{Environment.ProcessId}.pcm");
        File.WriteAllBytes(decoded, Decode(Path.Combine(VectorDirectory!, $"testvector{vector}.bit")));
        try
        {
            var normal = Compare(Path.Combine(VectorDirectory!, $"testvector{vector}.dec"), decoded);
            var mono = Compare(Path.Combine(VectorDirectory!, $"testvector{vector}m.dec"), decoded);
            Assert.True(normal.Passes || mono.Passes, $"opus_compare: {normal.Output} / without the phase shift: {mono.Output}");
        }
        finally
        {
            File.Delete(decoded);
        }
    }

    /// <summary>A bitstream decoded at 48 kHz stereo, as opus_demo writes it: FLOAT2INT16, times 32768 rounded and clipped.</summary>
    private static byte[] Decode(string path)
    {
        var decoder = new OpusDecoder(2);
        var output = new List<byte>();
        foreach (var (data, _) in PacketsOf(path))
        {
            AppendPcm(output, decoder.Decode(data));
        }

        return [.. output];
    }

    private static void AppendPcm(List<byte> output, AudioFrame frame)
    {
        for (int i = 0; i < frame.SampleCount; i++)
        {
            for (int c = 0; c < 2; c++)
            {
                int s = (int)Math.Clamp(Math.Round(frame.Samples[c][i] * 32768.0, MidpointRounding.ToEven), -32768, 32767);
                output.Add((byte)s);
                output.Add((byte)(s >> 8));
            }
        }
    }

    private static string? VectorDirectory =>
        TestSamples.Directory is { } samples && File.Exists(Path.Combine(samples, "opus", "opus_compare")) ? Path.Combine(samples, "opus") : null;

    private static IEnumerable<string> Available(params string[] vectors) =>
        VectorDirectory is null ? [] : vectors.Where(v => File.Exists(Path.Combine(VectorDirectory, $"testvector{v}.bit")));

    /// <summary>opus_demo's framing: a packet's length and the encoder's final range (32 bits each, big-endian), then the packet.</summary>
    private static IEnumerable<(byte[] Data, uint FinalRange)> PacketsOf(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int at = 0;
        while (at + 8 <= bytes.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            uint range = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 4));
            at += 8;
            yield return (bytes.AsSpan(at, length).ToArray(), range);
            at += length;
        }
    }

    /// <summary>RFC 6716's opus_compare on a reference and a decoded file (48 kHz stereo 16-bit).</summary>
    private static (bool Passes, string Output) Compare(string reference, string decoded)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(VectorDirectory!, "opus_compare"))
        {
            ArgumentList = { "-s", "-r", "48000", reference, decoded },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        })!;
        string output = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (output.Contains("PASSES", StringComparison.Ordinal), output.Trim().Replace('\n', ' '));
    }
}
