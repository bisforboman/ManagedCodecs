using System.Buffers.Binary;

namespace ManagedCodecs.Containers;

/// <summary>Opus in MP4: its OpusSpecificBox ('dOps'), as the stream's codec private data.</summary>
internal static class OpusSpecificBox
{
    /// <summary>
    /// The OpusHead (RFC 7845 5.1) a 'dOps' box (Encapsulation of Opus in ISO Base Media File Format, 4.3.2) holds:
    /// the same fields, big-endian there and little-endian in OpusHead, behind its magic and version 1.
    /// </summary>
    public static byte[] ToOpusHead(ReadOnlySpan<byte> dOps)
    {
        if (dOps.Length < 11 || dOps[0] != 0)
        {
            throw new InvalidDataException("An Opus 'dOps' box is too short or of an unknown version.");
        }

        var head = new byte[19 + (dOps.Length - 11)];
        "OpusHead"u8.CopyTo(head);
        head[8] = 1;
        head[9] = dOps[1]; // OutputChannelCount
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), BinaryPrimitives.ReadUInt16BigEndian(dOps[2..])); // PreSkip
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(12), BinaryPrimitives.ReadUInt32BigEndian(dOps[4..])); // InputSampleRate
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), BinaryPrimitives.ReadInt16BigEndian(dOps[8..])); // OutputGain
        head[18] = dOps[10]; // ChannelMappingFamily, then its table as it is
        dOps[11..].CopyTo(head.AsSpan(19));
        return head;
    }
}
