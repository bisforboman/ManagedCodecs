using System.Numerics;

namespace ManagedCodecs.Opus;

/// <summary>
/// Opus's range decoder (RFC 6716 4.1): symbols from the front of a frame's data, 8 bits at a time into a 32-bit range,
/// and raw bits from its end (4.1.4); what CELT and SILK both read. Past the data's end it reads zeros, as the reference
/// does, so a frame cut short decodes on (its error shows in the final range, not here).
/// </summary>
internal ref struct RangeDecoder
{
    // RFC 6716 4.1: EC_SYM_BITS 8, EC_CODE_BITS 32; EC_CODE_TOP 2^31, EC_CODE_BOT 2^23, EC_CODE_EXTRA 7 (the bits of the
    // first byte the range holds below the top bit).
    private const int SymBits = 8;
    private const int CodeBits = 32;
    private const uint CodeTop = 1u << (CodeBits - 1);
    private const uint CodeBot = CodeTop >> SymBits;
    private const int CodeExtra = ((CodeBits - 2) % SymBits) + 1;
    private const int UintBits = 8;
    private const int WindowSize = 32;

    /// <summary>Fractional bits of <see cref="TellFrac"/> (RFC 6716 4.1.6: 1/8 bit).</summary>
    public const int BitRes = 3;

    private ReadOnlySpan<byte> _data;
    private int _offset;
    private int _endOffset;
    private uint _endWindow;
    private int _endBits;
    private int _totalBits;
    private uint _range;
    private uint _value;
    private uint _ext;
    private int _remainder;

    /// <summary>Starts decoding <paramref name="data"/> (4.1.1).</summary>
    public RangeDecoder(ReadOnlySpan<byte> data)
    {
        _data = data;
        _offset = 0;
        _endOffset = 0;
        _endWindow = 0;
        _endBits = 0;
        _ext = 0;

        // 4.1.1: rng = 128, val = 127 - (b0 >> 1); the total starts at 9 bits (CodeBits + 1 less the whole bytes the
        // first normalization adds), so that a fresh decoder tells 1 bit used.
        _totalBits = CodeBits + 1 - ((CodeBits - CodeExtra) / SymBits * SymBits);
        _range = 1u << CodeExtra;
        _remainder = ReadByte();
        _value = _range - 1 - (uint)(_remainder >> (SymBits - CodeExtra));
        Normalize();
    }

    /// <summary>The data's length in bytes.</summary>
    public readonly int Length => _data.Length;

    /// <summary>The range's final state (4.1.7, the encoder's final range check).</summary>
    public readonly uint Range => _range;

    /// <summary>The bits read so far, rounded up (ec_tell, 4.1.6.1).</summary>
    public readonly int Tell => _totalBits - Ilog(_range);

    /// <summary>The bits read so far in 1/8 bits, rounded up (ec_tell_frac, 4.1.6.2).</summary>
    public readonly int TellFrac
    {
        get
        {
            // The range's log2 to 3 fractional bits by squaring (4.1.6.2).
            int bits = _totalBits << BitRes;
            int l = Ilog(_range);
            uint r = _range >> (l - 16);
            for (int i = BitRes; i-- > 0;)
            {
                r = (r * r) >> 15;
                int b = (int)(r >> 16);
                l = (l << 1) | b;
                r >>= b;
            }

            return bits - l;
        }
    }

    /// <summary>ec_decode (4.1.2): the cumulative frequency of the next symbol of a distribution summing to <paramref name="ft"/>.</summary>
    public uint Decode(uint ft)
    {
        _ext = _range / ft;
        uint s = _value / _ext;
        return ft - Math.Min(s + 1, ft);
    }

    /// <summary>ec_decode_bin: <see cref="Decode"/> for a total of 2^<paramref name="bits"/>.</summary>
    public uint DecodeBin(int bits)
    {
        _ext = _range >> bits;
        uint s = _value / _ext;
        return (1u << bits) - Math.Min(s + 1, 1u << bits);
    }

    /// <summary>ec_dec_update (4.1.2): takes the symbol of cumulative frequencies [<paramref name="fl"/>, <paramref name="fh"/>) of <paramref name="ft"/>.</summary>
    public void Update(uint fl, uint fh, uint ft)
    {
        uint s = _ext * (ft - fh);
        _value -= s;
        _range = fl > 0 ? _ext * (fh - fl) : _range - s;
        Normalize();
    }

    /// <summary>ec_dec_bit_logp (4.1.3.1): a bit whose probability of being 1 is 2^-<paramref name="logp"/>.</summary>
    public bool BitLogp(int logp)
    {
        uint r = _range;
        uint d = _value;
        uint s = r >> logp;
        bool bit = d < s;
        if (!bit)
        {
            _value = d - s;
        }

        _range = bit ? s : r - s;
        Normalize();
        return bit;
    }

    /// <summary>ec_dec_icdf (4.1.3.3): a symbol from an inverse cumulative table, its total 2^<paramref name="ftb"/>.</summary>
    public int Icdf(scoped ReadOnlySpan<byte> icdf, int ftb)
    {
        uint s = _range;
        uint d = _value;
        uint r = s >> ftb;
        int symbol = -1;
        uint t;
        do
        {
            t = s;
            s = r * icdf[++symbol];
        }
        while (d < s);

        _value = d - s;
        _range = t - s;
        Normalize();
        return symbol;
    }

    /// <summary>
    /// ec_dec_uint (4.1.5): a uniform integer in [0, <paramref name="ft"/>); above 8 bits its top 8 from the range and
    /// the rest raw. A value past the range (a damaged frame) gives <paramref name="ft"/> - 1, as the reference does.
    /// </summary>
    public uint DecodeUint(uint ft)
    {
        ft--;
        int ftb = Ilog(ft);
        if (ftb > UintBits)
        {
            ftb -= UintBits;
            uint top = (ft >> ftb) + 1;
            uint s = Decode(top);
            Update(s, s + 1, top);
            uint t = (s << ftb) | Bits(ftb);
            return t <= ft ? t : ft;
        }

        ft++;
        uint symbol = Decode(ft);
        Update(symbol, symbol + 1, ft);
        return symbol;
    }

    /// <summary>ec_dec_bits (4.1.4): <paramref name="bits"/> raw bits (up to 25), from the data's end backwards.</summary>
    public uint Bits(int bits)
    {
        uint window = _endWindow;
        int available = _endBits;
        if (available < bits)
        {
            do
            {
                window |= (uint)ReadByteFromEnd() << available;
                available += SymBits;
            }
            while (available <= WindowSize - SymBits);
        }

        uint value = window & ((1u << bits) - 1);
        window >>= bits;
        available -= bits;
        _endWindow = window;
        _endBits = available;
        _totalBits += bits;
        return value;
    }

    /// <summary>
    /// ec_laplace_decode (RFC 6716 4.3.2.1): a Laplace-distributed integer, its probability of 0 being
    /// <paramref name="fs"/>/32768 and each further magnitude's falling by <paramref name="decay"/>/16384.
    /// </summary>
    public int Laplace(uint fs, int decay)
    {
        const uint MinP = 1;
        const int NMin = 16;
        int value = 0;
        uint fm = DecodeBin(15);
        uint fl = 0;
        if (fm >= fs)
        {
            value++;
            fl = fs;

            // The first magnitude's frequency (ec_laplace_get_freq1), then each next one by the decay.
            fs = (((32768 - (MinP * 2 * NMin) - fs) * (uint)(16384 - decay)) >> 15) + MinP;
            while (fs > MinP && fm >= fl + (2 * fs))
            {
                fs *= 2;
                fl += fs;
                fs = (uint)(((fs - (2 * MinP)) * decay) >> 15);
                fs += MinP;
                value++;
            }

            // Beyond that every magnitude has the least probability.
            if (fs <= MinP)
            {
                uint di = (fm - fl) >> 1;
                value += (int)di;
                fl += 2 * di * MinP;
            }

            if (fm < fl + fs)
            {
                value = -value;
            }
            else
            {
                fl += fs;
            }
        }

        Update(fl, Math.Min(fl + fs, 32768), 32768);
        return value;
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> off the data's end (a redundant CELT frame's, RFC 6716 4.5.1): raw bits come from
    /// before them, and reads past the rest give zeros.
    /// </summary>
    public void Shrink(int bytes) => _data = _data[..^bytes];

    /// <summary>Counts every bit of the data as read (a silent CELT frame, 4.3.1): what follows decodes to its defaults.</summary>
    public void SkipToEnd() => _totalBits += (_data.Length * 8) - Tell;

    /// <summary>EC_ILOG: the bits needed for <paramref name="x"/> (0 for 0).</summary>
    public static int Ilog(uint x) => 32 - BitOperations.LeadingZeroCount(x);

    private int ReadByte() => _offset < _data.Length ? _data[_offset++] : 0;

    private int ReadByteFromEnd() => _endOffset < _data.Length ? _data[_data.Length - ++_endOffset] : 0;

    /// <summary>ec_dec_normalize (4.1.2.1): shifts in bytes while the range is at most 2^23.</summary>
    private void Normalize()
    {
        while (_range <= CodeBot)
        {
            _totalBits += SymBits;
            _range <<= SymBits;
            int symbol = _remainder;
            _remainder = ReadByte();
            symbol = ((symbol << SymBits) | _remainder) >> (SymBits - CodeExtra);
            _value = ((_value << SymBits) + (uint)(0xFF & ~symbol)) & (CodeTop - 1);
        }
    }
}
