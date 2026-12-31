using System.Runtime.CompilerServices;

namespace ManagedCodecs.Mpeg2;

/// <summary>Forms predictions (ITU-T H.262, 7.6.4): a block of a reference's samples, at whole or half positions.</summary>
internal static class Mpeg2Prediction
{
    /// <summary>
    /// Writes the <paramref name="width"/> x <paramref name="height"/> samples from <paramref name="source"/> on (whose rows
    /// have one more sample with <paramref name="halfX"/>, and one more row follows with <paramref name="halfY"/>) to
    /// <paramref name="dest"/>, between two or four samples each at half positions; or with <paramref name="average"/> their
    /// mean with what is there, a second prediction (7.6.7). Every division rounds halves up.
    /// </summary>
    public static void Predict(ReadOnlySpan<byte> source, int sourceStride, Span<byte> dest, int destStride, int width, int height, bool halfX, bool halfY, bool average)
    {
        for (int y = 0; y < height; y++)
        {
            var row = source.Slice(y * sourceStride, width + (halfX ? 1 : 0));
            var output = dest.Slice(y * destStride, width);
            if (halfY)
            {
                var below = source.Slice((y + 1) * sourceStride, row.Length);
                if (halfX)
                {
                    for (int x = 0; x < output.Length; x++)
                    {
                        Store(ref output[x], (row[x] + row[x + 1] + below[x] + below[x + 1] + 2) >> 2, average);
                    }
                }
                else
                {
                    for (int x = 0; x < output.Length; x++)
                    {
                        Store(ref output[x], (row[x] + below[x] + 1) >> 1, average);
                    }
                }
            }
            else if (halfX)
            {
                for (int x = 0; x < output.Length; x++)
                {
                    Store(ref output[x], (row[x] + row[x + 1] + 1) >> 1, average);
                }
            }
            else if (average)
            {
                for (int x = 0; x < output.Length; x++)
                {
                    Store(ref output[x], row[x], average: true);
                }
            }
            else
            {
                row.CopyTo(output);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref byte sample, int value, bool average) => sample = (byte)(average ? (sample + value + 1) >> 1 : value);
}
