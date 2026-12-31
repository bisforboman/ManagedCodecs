using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace ManagedCodecs.Mpeg2;

/// <summary>
/// Reads bits, most significant first, of the data between two start codes. Past the end it reads zeros, so a code can
/// be looked up without a check; <see cref="PastEnd"/> tells whether what was read was there.
/// </summary>
internal ref struct Mpeg2BitReader
{
    private readonly ReadOnlySpan<byte> _data;

    // The next bits, from the top; at least 32 of them after Fill.
    private ulong _window;
    private int _bits;
    private int _next;

    public Mpeg2BitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _window = 0;
        _bits = 0;
        _next = 0;
    }

    /// <summary>Whether more bits have been read than the data has.</summary>
    public readonly bool PastEnd => ((long)_next * 8) - _bits > (long)_data.Length * 8;

    /// <summary>The next <paramref name="count"/> bits (1 to 32), left where they are.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Peek(int count)
    {
        if (_bits < 32)
        {
            Fill();
        }

        return (uint)(_window >> (64 - count));
    }

    /// <summary>The next bits, from the top of <paramref name="window"/>, and how many: for a loop that reads them itself.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Save(out ulong window, out int count)
    {
        window = _window;
        count = _bits;
    }

    /// <summary>Goes on from where such a loop has come to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Restore(ulong window, int count)
    {
        _window = window;
        _bits = count;
    }

    /// <summary>Fills such a loop's window, to 32 bits at least.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill(ref ulong window, ref int count)
    {
        Restore(window, count);
        Fill();
        Save(out window, out count);
    }

    /// <summary>Passes over <paramref name="count"/> bits, no more than were last peeked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int count)
    {
        _window <<= count;
        _bits -= count;
    }

    /// <summary>Reads <paramref name="count"/> bits, 1 to 32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Read(int count)
    {
        uint value = Peek(count);
        Skip(count);
        return (int)value;
    }

    /// <summary>Reads one bit.</summary>
    public bool ReadFlag() => Read(1) != 0;

    private void Fill()
    {
        if (_next + 8 <= _data.Length)
        {
            // The bits below the count are overwritten with the same bits by the next load.
            _window |= BinaryPrimitives.ReadUInt64BigEndian(_data.Slice(_next)) >> _bits;
            int bytes = (63 - _bits) >> 3;
            _next += bytes;
            _bits += bytes * 8;
            return;
        }

        while (_bits <= 56)
        {
            // Zeros after the end, and the count of bytes goes on.
            ulong value = _next < _data.Length ? _data[_next] : 0u;
            _window |= value << (56 - _bits);
            _next++;
            _bits += 8;
        }
    }
}
