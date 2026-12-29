using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// This machine's IPv6 addresses, for tests that need real IPv6 traffic. Where it has none (the cloud sandbox) those
/// tests check nothing; CI's runners must have it, so that they can't all stop checking unnoticed.
/// </summary>
internal static class IPv6Here
{
    /// <summary>::1, or null without IPv6.</summary>
    public static IPAddress? Loopback()
    {
        bool has = Socket.OSSupportsIPv6 && NetworkInterface.GetAllNetworkInterfaces()
            .Any(n => n.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(IPAddress.IPv6Loopback)));
        return Required(has ? IPAddress.IPv6Loopback : null, "::1");
    }

    /// <summary>A link-local address (fe80::/10) of an interface that is up, with its zone; null without one.</summary>
    public static IPAddress? LinkLocal()
    {
        var address = Socket.OSSupportsIPv6
            ? NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address)
                .FirstOrDefault(a => a.IsIPv6LinkLocal && a.ScopeId != 0)
            : null;
        return Required(address, "a link-local address");
    }

    private static IPAddress? Required(IPAddress? address, string what)
    {
        Assert.False(address is null && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", $"CI's runner has no IPv6 ({what}): the IPv6 tests check nothing.");
        return address;
    }
}
