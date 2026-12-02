namespace ManagedCodecs.Opus;

/// <summary>The three modes of an Opus frame (RFC 6716 3.1).</summary>
internal enum OpusMode
{
    Silk,
    Hybrid,
    Celt,
}

/// <summary>
/// An Opus packet's framing (RFC 6716 3.1 and 3.2): the TOC byte's configuration, stereo flag and frame count code, and
/// where each frame's data lies. Packets the RFC calls malformed (3.4's requirements R1 to R7) throw
/// <see cref="InvalidDataException"/>.
/// </summary>
internal readonly ref struct OpusPacket
{
    /// <summary>A frame's most bytes (3.2.1, R2).</summary>
    public const int MaxFrameBytes = 1275;

    /// <summary>A packet's most samples at 48 kHz: 120 ms (3.2.5, R5).</summary>
    public const int MaxSamples = 5760;

    private readonly ReadOnlySpan<byte> _packet;
    private readonly Span<(int Offset, int Length)> _frames;

    private OpusPacket(ReadOnlySpan<byte> packet, int config, bool stereo, Span<(int Offset, int Length)> frames)
    {
        _packet = packet;
        Config = config;
        IsStereo = stereo;
        _frames = frames;
    }

    /// <summary>The TOC's configuration number, 0 to 31 (3.1, Table 2).</summary>
    public int Config { get; }

    /// <summary>Whether the frames are coded in stereo (the TOC's s bit).</summary>
    public bool IsStereo { get; }

    /// <summary>The frames in the packet, 1 to 48.</summary>
    public int FrameCount => _frames.Length;

    /// <summary>The mode of every frame of the packet (Table 2: 0 to 11 SILK, 12 to 15 hybrid, 16 to 31 CELT).</summary>
    public OpusMode Mode => ModeOf(Config);

    /// <summary>Each frame's duration in samples at 48 kHz (Table 2).</summary>
    public int FrameSamples => FrameSamplesOf(Config);

    /// <summary>
    /// The last coded band plus one for the configuration's bandwidth, in CELT's bands (narrowband 13, wideband 17,
    /// super-wideband 19, fullband 21; mediumband, which CELT doesn't code, as wideband).
    /// </summary>
    public int EndBand => Bandwidth(Config) switch { 0 => 13, 1 or 2 => 17, 3 => 19, _ => 21 };

    /// <summary>Frame <paramref name="index"/>'s data.</summary>
    public ReadOnlySpan<byte> Frame(int index) => _packet.Slice(_frames[index].Offset, _frames[index].Length);

    /// <summary>The mode of a TOC configuration.</summary>
    public static OpusMode ModeOf(int config) => config < 12 ? OpusMode.Silk : config < 16 ? OpusMode.Hybrid : OpusMode.Celt;

    /// <summary>A configuration's frame duration in samples at 48 kHz (Table 2).</summary>
    public static int FrameSamplesOf(int config)
    {
        if (config < 12)
        {
            // SILK: 10, 20, 40, 60 ms.
            return (config & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 };
        }

        if (config < 16)
        {
            // Hybrid: 10, 20 ms.
            return (config & 1) == 0 ? 480 : 960;
        }

        // CELT: 2.5, 5, 10, 20 ms.
        return 120 << (config & 3);
    }

    /// <summary>The configuration's audio bandwidth: 0 narrowband, 1 mediumband, 2 wideband, 3 super-wideband, 4 fullband (Table 2).</summary>
    public static int Bandwidth(int config)
    {
        if (config < 12)
        {
            return config >> 2; // NB, MB, WB
        }

        if (config < 16)
        {
            return 3 + ((config - 12) >> 1); // SWB, FB
        }

        return ((config - 16) >> 2) switch { 0 => 0, 1 => 2, 2 => 3, _ => 4 };
    }

    /// <summary>
    /// Parses <paramref name="packet"/> (3.2), the frames' offsets and lengths written to <paramref name="frames"/> (48
    /// at most).
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is empty or malformed (3.4).</exception>
    public static OpusPacket Parse(ReadOnlySpan<byte> packet, Span<(int Offset, int Length)> frames) => Parse(packet, frames, false, out _);

    /// <summary>
    /// Parses a packet at the start of <paramref name="packet"/>; a <paramref name="selfDelimited"/> one (RFC 6716
    /// Appendix B: every stream but the last of a multistream packet, RFC 7845 5.1.1) has one more size, its last
    /// frame's (every frame's in CBR), so that what follows it is another packet. <paramref name="length"/> is the
    /// bytes it takes, its padding included.
    /// </summary>
    /// <exception cref="InvalidDataException">The packet is empty or malformed (3.4).</exception>
    public static OpusPacket Parse(ReadOnlySpan<byte> packet, Span<(int Offset, int Length)> frames, bool selfDelimited, out int length)
    {
        if (packet.Length < 1)
        {
            throw new InvalidDataException("An Opus packet needs its TOC byte (RFC 6716 3.1).");
        }

        int toc = packet[0];
        int config = toc >> 3;
        bool stereo = (toc & 4) != 0;
        int frameSamples = FrameSamplesOf(config);
        int at = 1;
        int len = packet.Length - 1;
        int count;
        int lastSize;
        bool cbr = false;
        int padding = 0;
        switch (toc & 3)
        {
            case 0:
                // One frame (3.2.2).
                count = 1;
                lastSize = len;
                break;

            case 1:
                // Two frames of equal size (3.2.3).
                count = 2;
                cbr = true;
                if (!selfDelimited && (len & 1) != 0)
                {
                    throw new InvalidDataException("An Opus code 1 packet has an odd number of bytes for its two frames (RFC 6716 3.2.3, R3).");
                }

                lastSize = len / 2;
                frames[0] = (at, lastSize);
                break;

            case 2:
                {
                    // Two frames, the first one's size coded (3.2.4).
                    count = 2;
                    int bytes = ParseSize(packet[at..], out int size0);
                    len -= bytes;
                    if (size0 < 0 || size0 > len)
                    {
                        throw new InvalidDataException("An Opus code 2 packet's first frame is longer than the packet (RFC 6716 3.2.4, R4).");
                    }

                    at += bytes;
                    frames[0] = (at, size0);
                    lastSize = len - size0;
                    break;
                }

            default:
                {
                    // Any number of frames (3.2.5): the frame count byte, padding, then sizes for VBR.
                    if (len < 1)
                    {
                        throw new InvalidDataException("An Opus code 3 packet has no frame count byte (RFC 6716 3.2.5, R6).");
                    }

                    int ch = packet[at++];
                    len--;
                    count = ch & 0x3F;
                    if (count <= 0 || frameSamples * count > MaxSamples)
                    {
                        throw new InvalidDataException($"An Opus code 3 packet of {count} frames is empty or over 120 ms (RFC 6716 3.2.5, R5).");
                    }

                    if ((ch & 0x40) != 0)
                    {
                        // Padding: each 255 adds 254 and goes on (RFC 8251 4: len decremented, so a large count can't wrap).
                        int p;
                        do
                        {
                            if (len <= 0)
                            {
                                throw new InvalidDataException("An Opus packet's padding length runs past its end (RFC 6716 3.2.5, R7).");
                            }

                            p = packet[at++];
                            len--;
                            len -= p == 255 ? 254 : p;
                            padding += p == 255 ? 254 : p;
                        }
                        while (p == 255);
                    }

                    if (len < 0)
                    {
                        throw new InvalidDataException("An Opus packet's padding is longer than the packet (RFC 6716 3.2.5, R7).");
                    }

                    if ((ch & 0x80) != 0)
                    {
                        // VBR: the sizes of every frame but the last.
                        lastSize = len;
                        for (int i = 0; i < count - 1; i++)
                        {
                            int bytes = ParseSize(packet[at..], out int size);
                            len -= bytes;
                            if (size < 0 || size > len)
                            {
                                throw new InvalidDataException("An Opus packet's frame is longer than the packet (RFC 6716 3.2.5, R7).");
                            }

                            at += bytes;
                            frames[i] = (0, size);
                            lastSize -= bytes + size;
                        }

                        if (lastSize < 0)
                        {
                            throw new InvalidDataException("An Opus packet's frames are longer than the packet (RFC 6716 3.2.5, R7).");
                        }
                    }
                    else if (selfDelimited)
                    {
                        cbr = true; // the size comes after
                        lastSize = 0;
                    }
                    else
                    {
                        // CBR: equal frames filling what is left.
                        lastSize = len / count;
                        if (lastSize * count != len)
                        {
                            throw new InvalidDataException("An Opus CBR packet's length is not a multiple of its frame count (RFC 6716 3.2.5, R6).");
                        }

                        for (int i = 0; i < count - 1; i++)
                        {
                            frames[i] = (0, lastSize);
                        }
                    }

                    break;
                }
        }

        if (selfDelimited)
        {
            // Appendix B: the last frame's size (every frame's, in CBR), coded as the others are.
            int bytes = ParseSize(packet[at..], out int size);
            len -= bytes;
            if (size < 0 || size > len || (cbr ? size * count > len : size > lastSize))
            {
                throw new InvalidDataException("A self-delimited Opus packet's last frame is longer than its data (RFC 6716 Appendix B).");
            }

            at += bytes;
            lastSize = size;
            if (cbr)
            {
                for (int i = 0; i < count - 1; i++)
                {
                    frames[i] = (0, size);
                }
            }
        }

        if (lastSize > MaxFrameBytes)
        {
            throw new InvalidDataException($"An Opus frame of {lastSize} bytes is over 1275 (RFC 6716 3.2.1, R2).");
        }

        frames[count - 1] = (0, lastSize);
        int offset = at;
        for (int i = 0; i < count; i++)
        {
            frames[i] = (offset, frames[i].Length);
            offset += frames[i].Length;
        }

        length = selfDelimited ? offset + padding : packet.Length;
        return new OpusPacket(packet[..length], config, stereo, frames[..count]);
    }

    /// <summary>A frame length (3.2.1): one byte below 252, else two (b0 + 4 b1); -1 where the data runs out.</summary>
    private static int ParseSize(ReadOnlySpan<byte> data, out int size)
    {
        if (data.Length < 1)
        {
            size = -1;
            return 1;
        }

        if (data[0] < 252)
        {
            size = data[0];
            return 1;
        }

        if (data.Length < 2)
        {
            size = -1;
            return 1;
        }

        size = (4 * data[1]) + data[0];
        return 2;
    }
}
