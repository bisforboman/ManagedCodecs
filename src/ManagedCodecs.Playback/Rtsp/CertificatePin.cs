using System.Globalization;
using System.Text;

namespace ManagedCodecs.Playback.Rtsp;

/// <summary>
/// A camera's certificate pinned by its SHA-256 (docs/decisions/2026-11-15-live-rtsps.md), for RTSPS and for ONVIF over
/// HTTPS; <see cref="RtspConnection.Accepts"/> compares it with the one presented.
/// </summary>
internal static class CertificatePin
{
    /// <summary>The 32 bytes of a SHA-256 in hex, with the colons, spaces or hyphens between them that tools show ignored.</summary>
    /// <exception cref="ArgumentException">Not 32 bytes of hex.</exception>
    public static byte[] Parse(string hex, string parameter)
    {
        var digits = new StringBuilder(64);
        foreach (char c in hex)
        {
            if (c is ':' or ' ' or '-')
            {
                continue;
            }

            digits.Append(c);
        }

        if (digits.Length != 64)
        {
            throw new ArgumentException("A certificate's SHA-256 is 64 hex digits.", parameter);
        }

        var bytes = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            if (!byte.TryParse(digits.ToString(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                throw new ArgumentException("A certificate's SHA-256 is 64 hex digits.", parameter);
            }
        }

        return bytes;
    }
}
