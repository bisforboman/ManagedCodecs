using System.Runtime.InteropServices;
using ManagedCodecs.Playback;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// mcplay's RGBA conversion: the 8-bit paths (tables, a pixel a word, two pixels a chroma sample; vectors for chroma at
/// half the width) give what the formula sample by sample gives, byte for byte, on random samples of every 8-bit layout,
/// odd sizes included, and a frame large enough to be shared out over threads. So does the path for 9 to 12 bits; 14 bits,
/// which its 32-bit sums don't hold, is left to the formula.
/// </summary>
public class YuvToRgbaTests
{
    public static TheoryData<PixelFormat, int, int> Layouts()
    {
        var data = new TheoryData<PixelFormat, int, int>();
        foreach (var format in new[] { PixelFormat.Gray8, PixelFormat.Yuv420P, PixelFormat.Yuv422P, PixelFormat.Yuv444P, PixelFormat.Yuv411P, PixelFormat.Yuv440P })
        {
            data.Add(format, 64, 32);
            data.Add(format, 37, 19);
            data.Add(format, 641, 479); // shared out over threads (above YuvToRgba.ParallelPixels), an odd width's tail
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void EightBitPath_MatchesTheReference(PixelFormat format, int width, int height)
    {
        var random = new Random(((int)format * 1000) + width);
        using var frame = new VideoFrame(width, height, format);
        for (int plane = 0; plane < format.PlaneCount(); plane++)
        {
            var (_, rows) = plane == 0 ? (width, height) : format.PlaneSize(plane, width, height);
            for (int y = 0; y < rows; y++)
            {
                random.NextBytes(frame.GetRow(plane, y));
            }
        }

        MatchesTheReference(frame);
    }

    public static TheoryData<PixelFormat, int, int> DeepLayouts()
    {
        var data = new TheoryData<PixelFormat, int, int>();
        foreach (var format in Enum.GetValues<PixelFormat>().Where(f => f.BytesPerSample() == 2))
        {
            data.Add(format, 64, 32);
            data.Add(format, 37, 19);
            data.Add(format, 641, 479);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DeepLayouts))]
    public void DeepPath_MatchesTheReference(PixelFormat format, int width, int height)
    {
        var random = new Random(((int)format * 1000) + width);
        int max = (1 << format.BitDepth()) - 1;
        using var frame = new VideoFrame(width, height, format);
        for (int plane = 0; plane < format.PlaneCount(); plane++)
        {
            var (_, rows) = plane == 0 ? (width, height) : format.PlaneSize(plane, width, height);
            for (int y = 0; y < rows; y++)
            {
                // Half of them the least and the most a sample can be, where the sums are largest.
                foreach (ref ushort sample in MemoryMarshal.Cast<byte, ushort>(frame.GetRow(plane, y)))
                {
                    sample = (ushort)(random.Next(4) switch { 0 => 0, 1 => max, _ => random.Next(max + 1) });
                }
            }
        }

        MatchesTheReference(frame);
    }

    private static void MatchesTheReference(VideoFrame frame)
    {
        // BT.709 and BT.601, limited and full range, and BT.2020's, whose Cb term in blue is the largest.
        foreach (var (kr, kb, full) in new[] { (0.2126, 0.0722, false), (0.299, 0.114, true), (0.2627, 0.0593, true), (0.2627, 0.0593, false), (0.299, 0.114, false) })
        {
            var converter = new YuvToRgba(kr, kb, full);
            var fast = new byte[frame.Width * frame.Height * 4];
            var reference = new byte[fast.Length];
            converter.Convert(frame, fast);
            converter.ConvertReference(frame, reference);
            Assert.Equal(reference, fast);
        }
    }
}
