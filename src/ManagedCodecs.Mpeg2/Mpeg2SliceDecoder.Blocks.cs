using System.Runtime.CompilerServices;

namespace ManagedCodecs.Mpeg2;

/// <summary>The blocks of a macroblock: coefficients (ITU-T H.262, 7.2 to 7.4), the transform and where each block's samples go.</summary>
internal sealed partial class Mpeg2SliceDecoder
{
    private readonly short[] _block = new short[64];
    private readonly int[] _dc = new int[3];
    private byte[] _scan = Mpeg2Tables.Zigzag;
    private int _scale;

    private void StartCoefficients() => _scan = _picture.AlternateScan ? Mpeg2Tables.Alternate : Mpeg2Tables.Zigzag;

    // quantiser_scale (Table 7-6).
    private void SetScale(int code)
    {
        if (code == 0)
        {
            throw new InvalidDataException("MPEG-2: a quantiser_scale_code is 0.");
        }

        _scale = _picture.NonLinearScale ? Mpeg2Tables.NonLinearScale[code] : code * 2;
    }

    private void ResetDc() => _dc[0] = _dc[1] = _dc[2] = 128 << _picture.IntraDcPrecision;

    private void DecodeIntraBlocks(ref Mpeg2BitReader reader, int address, bool fieldDct)
    {
        int count = BlockCount;
        for (int i = 0; i < count; i++)
        {
            ReadIntraBlock(ref reader, i);
            var output = BlockAt(address, i, fieldDct, out int stride);
            SimpleIdct.Put(_block, output, stride);
        }
    }

    private void DecodeNonIntraBlocks(ref Mpeg2BitReader reader, int address, bool fieldDct)
    {
        // coded_block_pattern (6.3.17.4), the first block in the highest bit.
        int pattern = Mpeg2Vlc.CodedBlockPattern.Read(ref reader);
        int count = BlockCount;
        if (count > 6)
        {
            pattern = (pattern << (count - 6)) | reader.Read(count - 6);
        }
        else if (pattern == 0)
        {
            throw new InvalidDataException("MPEG-2: a macroblock says it has coded blocks and has none.");
        }

        for (int i = 0; i < count; i++)
        {
            if ((pattern & (1 << (count - 1 - i))) != 0)
            {
                ReadNonIntraBlock(ref reader, i);
                var output = BlockAt(address, i, fieldDct, out int stride);
                SimpleIdct.Add(_block, output, stride);
            }
        }
    }

    // block_count (Table 6-20).
    private int BlockCount => _sequence.ChromaFormat switch
    {
        1 => 6,
        2 => 8,
        _ => 12,
    };

    /// <summary>
    /// Where block <paramref name="i"/> of a macroblock goes (Figures 6-8 to 6-12): four of luma, then Cb and Cr by turns,
    /// down and then right. With <paramref name="fieldDct"/> the upper blocks have the top field's lines and the lower the
    /// bottom's, but for 4:2:0's chroma, whose one block is a frame's.
    /// </summary>
    private Span<byte> BlockAt(int address, int i, bool fieldDct, out int stride)
    {
        int plane = i < 4 ? 0 : 1 + (i & 1);
        int across = i < 4 ? i & 1 : (i - 4) >> 2;
        int down = i < 4 ? i >> 1 : ((i - 4) >> 1) & 1;
        int planeStride = _frame.Strides[plane];
        int width = plane == 0 ? 16 : 16 >> _frame.ChromaShiftX;
        int height = plane == 0 ? 16 : 16 >> _frame.ChromaShiftY;
        int x = ((address % _columns) * width) + (across * 8);
        int y = address / _columns * height;
        int start;
        if (!_picture.IsFrame)
        {
            stride = planeStride * 2;
            start = (((y + (down * 8)) * 2) + _picture.Parity) * planeStride;
        }
        else if (fieldDct && height == 16)
        {
            stride = planeStride * 2;
            start = (y + down) * planeStride;
        }
        else
        {
            stride = planeStride;
            start = (y + (down * 8)) * planeStride;
        }

        return _frame.Planes[plane].AsSpan(start + x);
    }

    private void ReadIntraBlock(ref Mpeg2BitReader reader, int i)
    {
        var block = _block.AsSpan();
        block.Clear();

        // The DC coefficient (7.2.1 and 7.4.1), as its difference from the same component's last.
        int component = i < 4 ? 0 : 1 + (i & 1);
        int size = (component == 0 ? Mpeg2Vlc.DcSizeLuma : Mpeg2Vlc.DcSizeChroma).Read(ref reader);
        if (size != 0)
        {
            int bits = reader.Read(size);
            _dc[component] += bits >= 1 << (size - 1) ? bits : bits + 1 - (1 << size);
        }

        block[0] = (short)(_dc[component] << (3 - _picture.IntraDcPrecision));
        var matrix = component == 0 ? _matrices.Intra : _matrices.ChromaIntra;
        var codes = _picture.IntraVlcFormat ? Mpeg2CoefficientCodes.One : Mpeg2CoefficientCodes.Zero;
        ReadCoefficients(ref reader, codes, matrix, 1, intra: true, sum: block[0]);
    }

    private void ReadNonIntraBlock(ref Mpeg2BitReader reader, int i)
    {
        _block.AsSpan().Clear();
        var matrix = i < 4 ? _matrices.NonIntra : _matrices.ChromaNonIntra;
        int n = 0;
        int sum = 0;

        // The first coefficient has "1s" for run 0 and level 1, where the end of the block can't be (7.2.2.2).
        uint bits = reader.Peek(2);
        if (bits >= 2)
        {
            reader.Skip(2);
            sum = Dequantise(3, matrix[0], _scale, (int)bits & 1);
            _block[0] = (short)sum;
            n = 1;
        }

        ReadCoefficients(ref reader, Mpeg2CoefficientCodes.Zero, matrix, n, intra: false, sum);
    }

    /// <summary>
    /// Reads the coefficients from <paramref name="n"/> on up to the end of the block, dequantised (7.4.2), and evens out the
    /// block (7.4.4): where the coefficients' sum, <paramref name="sum"/> being that of those before, is even, the last one's
    /// lowest bit changes.
    /// </summary>
    private void ReadCoefficients(ref Mpeg2BitReader reader, Mpeg2CoefficientCodes codes, byte[] matrix, int n, bool intra, int sum)
    {
        var block = _block;
        var scan = _scan;
        int scale = _scale;
        int half = intra ? 0 : 1;

        // The reader's window in locals, which the JIT keeps in registers where a ref struct's fields stay in memory.
        reader.Save(out ulong window, out int count);
        while (true)
        {
            // A code of up to 16 bits and its sign, or an escape code's 24.
            if (count < 32)
            {
                reader.Refill(ref window, ref count);
            }

            uint entry = codes.Find((uint)(window >> 48));
            int length = (int)entry & 0xFF;
            int level = (int)(entry >> 16);
            int run = (int)(entry >> 8) & 0xFF;
            int sign;
            if (level < Mpeg2CoefficientCodes.EndOfBlock)
            {
                if (entry == 0)
                {
                    throw new InvalidDataException("MPEG-2: a block has a code that is no coefficient's.");
                }

                window <<= length;
                sign = (int)(window >> 63);
                window <<= 1;
                count -= length + 1;
            }
            else
            {
                window <<= length;
                count -= length;
                if (level == Mpeg2CoefficientCodes.EndOfBlock)
                {
                    break;
                }

                // Six bits of run and twelve of a signed level (Table B.16), which is never 0.
                int fixedLength = (int)(window >> 46);
                window <<= 18;
                count -= 18;
                run = fixedLength >> 12;
                level = (fixedLength << 20) >> 20;
                sign = level < 0 ? 1 : 0;
                level = Math.Abs(level);
                if (level == 0)
                {
                    throw new InvalidDataException("MPEG-2: a coefficient's level is the forbidden 0.");
                }
            }

            n += run;
            if (n > 63)
            {
                throw new InvalidDataException("MPEG-2: a block has more than 64 coefficients.");
            }

            int at = scan[n];
            int value = Dequantise((2 * level) + half, matrix[at], scale, sign);
            block[at] = (short)value;
            sum += value;
            n++;
        }

        reader.Restore(window, count);
        if ((sum & 1) == 0)
        {
            block[63] ^= 1;
        }
    }

    // 7.4.2.3 and 7.4.3, of twice the level, one more in a non-intra block: the division is towards zero, so the sign (1 for
    // negative) goes on last, without a branch, which half the coefficients would mispredict. The range is -2048 to 2047.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dequantise(int twice, int weight, int scale, int sign)
    {
        int value = Math.Min((twice * weight * scale) >> 5, 2047 + sign);
        return (value ^ -sign) + sign;
    }
}
