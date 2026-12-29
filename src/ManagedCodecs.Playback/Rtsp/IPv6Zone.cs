using System.Net;

namespace ManagedCodecs.Playback.Rtsp;

/// <summary>
/// The zone (RFC 4007: the interface's index here) that a link-local IPv6 address (fe80::/10) needs before anything can
/// be sent to it. It means something on this machine only, so a camera's own URLs never carry one: it is taken from the
/// connection or datagram that brought them. <see cref="Uri"/> keeps a zone for connecting
/// (<see cref="Uri.DnsSafeHost"/>) and leaves it out of what is sent and of <see cref="Uri.AbsoluteUri"/>.
/// </summary>
internal static class IPv6Zone
{
    /// <summary>The zone in <paramref name="uri"/>'s host; 0 without one.</summary>
    public static long Of(Uri uri) => Host(uri) is { } address ? address.ScopeId : 0;

    /// <summary><paramref name="uri"/> with <paramref name="zone"/>, when its host is a link-local address without one; else as it is.</summary>
    public static Uri Add(Uri uri, long zone)
    {
        if (zone == 0 || Host(uri) is not { IsIPv6LinkLocal: true, ScopeId: 0 } address)
        {
            return uri;
        }

        string user = uri.UserInfo.Length > 0 ? uri.UserInfo + "@" : "";
        string port = uri.Port > 0 ? $":{uri.Port}" : "";
        string rest = uri.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);
        return new Uri($"{uri.Scheme}://{user}[{Add(address, zone)}]{port}{rest}");
    }

    /// <summary><paramref name="address"/> with <paramref name="zone"/>, when it is a link-local address without one; else as it is.</summary>
    public static IPAddress Add(IPAddress address, long zone) =>
        zone != 0 && address is { IsIPv6LinkLocal: true, ScopeId: 0 } ? new IPAddress(address.GetAddressBytes(), zone) : address;

    private static IPAddress? Host(Uri uri) =>
        uri.HostNameType == UriHostNameType.IPv6 && IPAddress.TryParse(uri.DnsSafeHost, out var address) ? address : null;
}
