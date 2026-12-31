#if !UNITY_BUILD
using System.Runtime.Intrinsics;
using ManagedCodecs.Mpeg2;

namespace ManagedCodecs.Tests.Mpeg2;

/// <summary>The vector predictions against the scalar one, on random samples and on extremes, for every size and position a picture has.</summary>
public class Mpeg2PredictionTests
{
    [Fact]
    public void VectorsMatchTheScalarPredictions()
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            return;
        }

        var random = new Random(262);
        for (int round = 0; round < 200; round++)
        {
            foreach (int width in new[] { 8, 16 })
            {
                foreach (int height in new[] { 4, 8, 16 })
                {
                    for (int mode = 0; mode < 8; mode++)
                    {
                        bool halfX = (mode & 1) != 0;
                        bool halfY = (mode & 2) != 0;
                        int stride = random.Next(17, 40);
                        int outputStride = random.Next(16, 40);

                        // Just the samples needed, so that reading or writing one more throws or shows.
                        var source = new byte[((height - (halfY ? 0 : 1)) * stride) + width + (halfX ? 1 : 0)];
                        var expected = new byte[((height - 1) * outputStride) + width];
                        random.NextBytes(source);
                        random.NextBytes(expected);
                        if (round % 2 == 1)
                        {
                            // Near each other, or at the ends, where the roundings meet every case.
                            byte low = (byte)random.Next(0, 253);
                            for (int i = 0; i < source.Length; i++)
                            {
                                source[i] = (byte)(round % 4 == 1 ? low + (source[i] & 3) : (source[i] & 1) * 255);
                            }
                        }

                        var actual = expected.ToArray();
                        Mpeg2Prediction.PredictScalar(source, stride, expected, outputStride, width, height, halfX, halfY, (mode & 4) != 0);
                        Mpeg2Prediction.PredictVector128(source, stride, actual, outputStride, width, height, halfX, halfY, (mode & 4) != 0);
                        Assert.Equal(expected, actual);
                        Assert.Throws<IndexOutOfRangeException>(() => Mpeg2Prediction.PredictVector128(source.AsSpan(1), stride, actual, outputStride, width, height, halfX, halfY, false));
                        Assert.Throws<IndexOutOfRangeException>(() => Mpeg2Prediction.PredictVector128(source, stride, actual.AsSpan(1), outputStride, width, height, halfX, halfY, false));
                    }
                }
            }
        }
    }
}
#endif
