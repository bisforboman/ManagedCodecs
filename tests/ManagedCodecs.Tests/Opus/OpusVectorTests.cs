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
    /// <summary>The vectors this decoder takes so far: those of CELT packets only.</summary>
    public static TheoryData<string> CeltVectors() => new(Available("01", "07", "11"));

    [Theory]
    [MemberData(nameof(CeltVectors))]
    public void FinalRangesMatchTheEncoders(string vector)
    {
        var decoder = new OpusDecoder(2);
        int packet = 0;
        foreach (var (data, finalRange) in Packets(vector))
        {
            decoder.Decode(data);
            Assert.True(finalRange == decoder.FinalRange, $"Packet {packet}: final range {decoder.FinalRange:x8}, the encoder's {finalRange:x8}.");
            packet++;
        }
    }

    [Theory]
    [MemberData(nameof(CeltVectors))]
    public void PassesOpusCompare(string vector)
    {
        var decoder = new OpusDecoder(2);
        var output = new List<byte>();
        foreach (var (data, _) in Packets(vector))
        {
            var frame = decoder.Decode(data);
            for (int i = 0; i < frame.SampleCount; i++)
            {
                for (int c = 0; c < 2; c++)
                {
                    // opus_demo's output: FLOAT2INT16, the sample times 32768 rounded and clipped.
                    int s = (int)Math.Clamp(Math.Round(frame.Samples[c][i] * 32768.0, MidpointRounding.ToEven), -32768, 32767);
                    output.Add((byte)s);
                    output.Add((byte)(s >> 8));
                }
            }
        }

        string decoded = Path.Combine(Path.GetTempPath(), $"opus-vector-{vector}-{Environment.ProcessId}.pcm");
        File.WriteAllBytes(decoded, [.. output]);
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

    private static string? VectorDirectory =>
        TestSamples.Directory is { } samples && File.Exists(Path.Combine(samples, "opus", "opus_compare")) ? Path.Combine(samples, "opus") : null;

    private static IEnumerable<string> Available(params string[] vectors) =>
        VectorDirectory is null ? [] : vectors.Where(v => File.Exists(Path.Combine(VectorDirectory, $"testvector{v}.bit")));

    /// <summary>opus_demo's framing: a packet's length and the encoder's final range (32 bits each, big-endian), then the packet.</summary>
    private static IEnumerable<(byte[] Data, uint FinalRange)> Packets(string vector)
    {
        var bytes = File.ReadAllBytes(Path.Combine(VectorDirectory!, $"testvector{vector}.bit"));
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
