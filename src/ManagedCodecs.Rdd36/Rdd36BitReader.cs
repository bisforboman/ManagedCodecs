using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ManagedCodecs.Rdd36;

/// <summary>
/// Reads the variable-length codes of one component's scanned coefficients (RDD 36, 5.3.2 and 7.1.1) or alpha values (7.1.2): bits
/// most significant first, Golomb-Rice/exponential-Golomb combination codes, and the end of the data as the syntax
/// function endOfData() defines it.
/// </summary>
internal ref struct Rdd36BitReader
{
    // The longest suffix a codeword may have. A coefficient is 16 bits after inverse quantization, so a symbol of
    // more bits than this comes from damaged data, not an encoder.
    private const int MaxSuffixBits = 30;

    private readonly ReadOnlySpan<byte> _data;
    private readonly long _lengthInBits;

    // The data's last 64 bits, or all of it if it has fewer, the last in the lowest bit.
    private readonly ulong _last;
    private long _position;

    public Rdd36BitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _lengthInBits = (long)data.Length * 8;
        _position = 0;
        if (data.Length >= 8)
        {
            _last = BinaryPrimitives.ReadUInt64BigEndian(data[^8..]);
        }
        else
        {
            foreach (byte value in data)
            {
                _last = (_last << 8) | value;
            }
        }
    }

    /// <summary>The next bit's place in the data, within it or at its end.</summary>
    public long Position
    {
        readonly get => _position;
        set => _position = value;
    }

    /// <summary>
    /// endOfData(): true when 31 bits or fewer remain and all of them are 0 (5: "Bitstream Syntax"), which is how the
    /// coefficients of a component end.
    /// </summary>
    public readonly bool EndOfData => _lengthInBits - _position <= 31 && (uint)(Peek64() >> 32) == 0;

    /// <summary>
    /// Decodes one codeword of <paramref name="codebook"/> (7.1.1.1): the code level q is the count of zero bits before
    /// the first one bit; up to lastRiceQ the symbol is q * 2^kRice plus a kRice-bit remainder, beyond it an
    /// exponential-Golomb codeword of order kExp follows the first lastRiceQ + 1 zero bits, and
    /// (lastRiceQ + 1) * 2^kRice is added to its symbol.
    /// </summary>
    /// <exception cref="InvalidDataException">The codeword runs past the data's end, or is longer than any coefficient's.</exception>
    public int ReadCode(Rdd36Codebook codebook)
    {
        ulong window = Peek64();
        int level = BitOperations.LeadingZeroCount(window);
        if (level <= codebook.LastRiceQ)
        {
            int rice = codebook.RiceOrder;
            int remainder = rice == 0 ? 0 : (int)((window << (level + 1)) >> (64 - rice));
            Skip(level + 1 + rice);
            return (level << rice) | remainder;
        }

        // The exponential-Golomb codeword: its own level, the one bit, and level + kExp suffix bits; as a number, the
        // one bit and the suffix are the symbol plus 2^kExp.
        int expLevel = level - (codebook.LastRiceQ + 1);
        int suffixBits = expLevel + codebook.ExpOrder;
        if (suffixBits > MaxSuffixBits)
        {
            throw new InvalidDataException("A coefficient's codeword is longer than any coefficient's.");
        }

        Skip(level);
        int value = (int)(Peek64() >> (64 - (suffixBits + 1)));
        Skip(suffixBits + 1);
        return value - (1 << codebook.ExpOrder) + ((codebook.LastRiceQ + 1) << codebook.RiceOrder);
    }

    /// <summary>
    /// One alpha_difference (7.1.2, Tables 13 and 14): a 0 bit, <paramref name="magnitudeBits"/> bits of the absolute value
    /// less one, and the sign; or a 1 bit and the difference modulo 2^<paramref name="alphaBits"/>. The caller takes the
    /// alpha value modulo that either way, which the document says has no effect on the first kind.
    /// </summary>
    /// <exception cref="InvalidDataException">The codeword runs past the data's end.</exception>
    public int ReadAlphaDifference(int alphaBits, int magnitudeBits)
    {
        ulong window = Peek64();
        if (window >> 63 != 0)
        {
            Skip(1 + alphaBits);
            return (int)((window << 1) >> (64 - alphaBits));
        }

        Skip(magnitudeBits + 2);
        int magnitude = (int)((window << 1) >> (64 - magnitudeBits)) + 1;
        return ((window >> (62 - magnitudeBits)) & 1) == 0 ? magnitude : -magnitude;
    }

    /// <summary>One run of alpha values (Table 12): 1 for a 1 bit, 2 to 16 in five bits, or five 0 bits and eleven for up to 2048.</summary>
    /// <exception cref="InvalidDataException">The codeword runs past the data's end.</exception>
    public int ReadAlphaRun()
    {
        ulong window = Peek64();
        if (window >> 63 != 0)
        {
            Skip(1);
            return 1;
        }

        int run = (int)(window >> 59);
        if (run != 0)
        {
            Skip(5);
            return run + 1;
        }

        Skip(16);
        return (int)(window >> 48) + 1;
    }

    /// <summary><see cref="ReadAlphaDifference"/> and the <see cref="ReadAlphaRun"/> after it from one window: 33 bits together at most.</summary>
    /// <exception cref="InvalidDataException">The codewords run past the data's end.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadAlpha(int alphaBits, int magnitudeBits, out int run)
    {
        ulong window = Peek64();
        int length;
        int difference;
        if ((long)window < 0)
        {
            length = 1 + alphaBits;
            difference = (int)((window << 1) >> (64 - alphaBits));
        }
        else
        {
            // The sign, the last bit, as 0 or -1.
            length = magnitudeBits + 2;
            int sign = -(int)((window >> (62 - magnitudeBits)) & 1);
            difference = (((int)(window >> (63 - magnitudeBits)) + 1) ^ sign) - sign;
        }

        window <<= length;
        int first = (int)(window >> 59);
        if (first >= 16)
        {
            run = 1;
            length++;
        }
        else if (first != 0)
        {
            run = first + 1;
            length += 5;
        }
        else
        {
            run = (int)(window >> 48) + 1;
            length += 16;
        }

        Skip(length);
        return difference;
    }

    /// <summary>Whether nothing but the padding to a whole byte is left: fewer than eight bits, all 0.</summary>
    public readonly bool OnlyPaddingLeft => _lengthInBits - _position < 8 && Peek64() == 0;

    /// <summary>Reads one bit.</summary>
    /// <exception cref="InvalidDataException">No bit is left.</exception>
    public int ReadBit()
    {
        int bit = (int)(Peek64() >> 63);
        Skip(1);
        return bit;
    }

    /// <summary>
    /// The inverse of the signed integer-to-symbol mapping S(n) (7.1.1.2): even symbols are the non-negative integers,
    /// odd ones the negative.
    /// </summary>
    public static int ToSigned(int symbol) => (symbol & 1) == 0 ? symbol >> 1 : -((symbol + 1) >> 1);

    /// <summary>The next 64 bits, most significant first, zeros after the data's end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ulong Peek64()
    {
        long left = _lengthInBits - _position;
        if (left > 64)
        {
            // Nine bytes, which more than 64 bits always reach into.
            int at = (int)(_position >> 3);
            int shift = (int)(_position & 7);
            return (BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(at)) << shift) | ((uint)_data[at + 8] >> (8 - shift));
        }

        return left == 0 ? 0 : _last << (int)(64 - left);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Skip(int bits)
    {
        _position += bits;
        if (_position > _lengthInBits)
        {
            ThrowPastEnd();
        }
    }

    private static void ThrowPastEnd() => throw new InvalidDataException("A codeword runs past the end of its component's data.");
}
