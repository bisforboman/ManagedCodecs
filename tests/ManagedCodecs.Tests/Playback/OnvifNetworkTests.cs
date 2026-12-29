using System.Net;
using System.Security.Cryptography;
using ManagedCodecs.Playback;
using ManagedCodecs.Playback.Rtsp;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// ONVIF over HTTPS, with the camera's certificate pinned, and over IPv6, link-local addresses and their zones among it
/// (issue #527; docs/decisions/2026-11-27-live-onvif.md), against <see cref="OnvifTestDevice"/>. The zone's rules are
/// tested without a network too, as some machines have no IPv6 (<see cref="IPv6Here"/>).
/// </summary>
public class OnvifNetworkTests
{
    private const string Slices = "h264-main-slices";

    private static readonly NetworkCredential Credential = new(OnvifTestDevice.User, OnvifTestDevice.Password);

    [Theory]
    [InlineData(OnvifAuth.Digest)]
    [InlineData(OnvifAuth.UsernameToken)]
    public async Task AsksOverHttpsWithThePinnedCertificate(OnvifAuth auth)
    {
        using var certificate = LiveRtspsTests.SelfSigned("camera");
        using var device = new OnvifTestDevice { Certificate = certificate, Auth = auth };
        Assert.Equal("https", device.DeviceService.Scheme);
        var camera = new OnvifDevice(device.DeviceService) { CertificateHash = LiveRtspsTests.Hash(certificate) };
        Assert.Equal(3, (await camera.GetStreamsAsync(Credential)).Count);
    }

    [Theory]
    [InlineData(false)] // no pin: the system refuses a self-signed certificate
    [InlineData(true)] // a pin of another certificate
    public async Task RefusesACertificateItWasNotGiven(bool otherPin)
    {
        using var certificate = LiveRtspsTests.SelfSigned("camera");
        using var other = LiveRtspsTests.SelfSigned("camera");
        using var device = new OnvifTestDevice { Certificate = certificate };
        var camera = new OnvifDevice(device.DeviceService) { CertificateHash = otherPin ? LiveRtspsTests.Hash(other) : null };
        await Assert.ThrowsAsync<HttpRequestException>(() => camera.GetStreamsAsync(Credential));
        lock (device.Calls)
        {
            Assert.Empty(device.Calls); // nothing sent, the credentials least of all
        }
    }

    [Fact]
    public async Task AsksNoPlainHttpAddressWithAPinnedCertificate()
    {
        using var device = new OnvifTestDevice();
        var camera = new OnvifDevice(device.DeviceService) { CertificateHash = new string('a', 64) };
        await Assert.ThrowsAsync<HttpRequestException>(() => camera.GetStreamsAsync(Credential));
        lock (device.Calls)
        {
            Assert.Empty(device.Calls);
        }
    }

    [Fact]
    public async Task RefusesAMediaServiceOverPlainHttpWithAPinnedCertificate()
    {
        using var certificate = LiveRtspsTests.SelfSigned("camera");
        using var device = new OnvifTestDevice { Certificate = certificate, NamesMediaOverHttp = true };
        var camera = new OnvifDevice(device.DeviceService) { CertificateHash = LiveRtspsTests.Hash(certificate) };
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => camera.GetStreamsAsync(Credential));
        Assert.Contains("plain HTTP", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TakesACertificateHashAsToolsShowIt()
    {
        string hex = Convert.ToHexString(SHA256.HashData([1, 2, 3]));
        string colons = string.Join(':', hex.Chunk(2).Select(c => new string(c)));
        var camera = new OnvifDevice(new Uri("https://camera/onvif/device_service")) { CertificateHash = colons };
        Assert.Equal(colons, camera.CertificateHash);
        Assert.Throws<ArgumentException>(() => camera.CertificateHash = hex[..62]);
        Assert.Equal(colons, camera.CertificateHash); // as it was
        camera.CertificateHash = null;
        Assert.Null(camera.CertificateHash);
    }

    [Theory]
    [InlineData("http://[fe80::1]:8080/onvif/device?a=%20b", "http://[fe80::1%3]:8080/onvif/device?a=%20b")]
    [InlineData("rtsp://user:p%40ss@[fe80::1]/stream", "rtsp://user:p%40ss@[fe80::1%3]/stream")]
    [InlineData("http://[fe80::1%7]/onvif", "http://[fe80::1%7]/onvif")] // has one
    [InlineData("http://[2001:db8::1]/onvif", "http://[2001:db8::1]/onvif")] // needs none
    [InlineData("http://192.0.2.1/onvif", "http://192.0.2.1/onvif")]
    [InlineData("http://camera.local/onvif", "http://camera.local/onvif")]
    public void GivesALinkLocalAddressItsZone(string uri, string expected)
    {
        var zoned = IPv6Zone.Add(new Uri(uri), 3);
        Assert.Equal(expected, zoned.OriginalString);
        Assert.Equal(uri.Replace("%7", "", StringComparison.Ordinal), zoned.AbsoluteUri.TrimEnd('/')); // never sent
        Assert.Equal(uri, IPv6Zone.Add(new Uri(uri), 0).OriginalString);
    }

    [Theory]
    [InlineData("rtsp://[fe80::1%3]:554/stream", "fe80::1%3", "[fe80::1]")]
    [InlineData("rtsp://[2001:db8::1]/stream", "2001:db8::1", "[2001:db8::1]")]
    [InlineData("rtsp://192.0.2.1/stream", "192.0.2.1", "192.0.2.1")]
    [InlineData("rtsp://camera/stream", "camera", "camera")]
    public void ConnectsWithTheZoneAndSendsItNowhere(string uri, string connect, string header)
    {
        var source = new RtspSource(new Uri(uri));
        Assert.Equal(connect, source.ConnectHost);
        Assert.Equal(header, RtspConnection.HeaderHost(source.ConnectHost));
        Assert.DoesNotContain("%", source.RequestUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbesFromOneIPv6AddressOfAnInterface()
    {
        IPAddress[] addresses = [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("2001:db8::5"), IPAddress.Parse("fe80::5"), IPAddress.Parse("fe80::6"), IPAddress.Parse("192.0.2.2")];
        Assert.Equal(["192.0.2.1", "192.0.2.2", "fe80::5%4"], OnvifDiscovery.ProbeFrom([.. addresses], () => 4).Select(a => a.ToString()));
        Assert.Equal(["192.0.2.1", "192.0.2.2"], OnvifDiscovery.ProbeFrom([.. addresses], () => 0).Select(a => a.ToString())); // no index
        Assert.Equal(["fe80::5%9"], OnvifDiscovery.ProbeFrom([IPAddress.Parse("fe80::5%9")], () => 4).Select(a => a.ToString()));
        Assert.Equal(["::1%1"], OnvifDiscovery.ProbeFrom([IPAddress.IPv6Loopback], () => 1).Select(a => a.ToString()));
        Assert.Empty(OnvifDiscovery.ProbeFrom([IPAddress.Parse("2001:db8::5")], () => 4));
    }

    [Fact]
    public void KeepsTheLinkLocalAddressThatHasItsZone()
    {
        // An answer over IPv4, which has no zone to give, then one over IPv6, then the first again.
        List<Uri> known = [new("http://192.0.2.1/onvif"), new("http://[fe80::1]/onvif")];
        OnvifDiscovery.AddAddresses(known, [new("http://192.0.2.1/onvif"), new("http://[fe80::1%3]/onvif"), new("http://[2001:db8::1]/onvif")]);
        OnvifDiscovery.AddAddresses(known, [new("http://[fe80::1]/onvif")]);
        Assert.Equal(["http://192.0.2.1/onvif", "http://[fe80::1%3]/onvif", "http://[2001:db8::1]/onvif"], known.Select(a => a.OriginalString));
    }

    [Fact]
    public async Task FindsAndAsksADeviceOverIPv6()
    {
        if (IPv6Here.Loopback() is not { } loopback)
        {
            return;
        }

        using var device = new OnvifTestDevice(ipv6: loopback);
        var camera = Assert.Single(await OnvifDiscovery.ProbeAsync(TimeSpan.FromSeconds(1.5), device.DiscoveryEndPoint, [loopback], CancellationToken.None));
        Assert.Equal(device.DeviceService, camera.Addresses[0]);
        Assert.Equal(3, (await camera.GetStreamsAsync(Credential)).Count);
    }

    [Fact]
    public async Task FindsAndAsksADeviceAtALinkLocalAddressThroughTheMulticastGroup()
    {
        if (IPv6Here.LinkLocal() is not { } address)
        {
            return;
        }

        // The public method: the probe to [FF02::C]:3702 from every interface. The device's own URLs have no zone.
        using var device = new OnvifTestDevice(multicast: true, ipv6: address);
        var camera = Assert.Single(await OnvifDiscovery.FindAsync(TimeSpan.FromSeconds(2)), d => d.Endpoint == device.Endpoint);
        Assert.Equal(address.ToString(), camera.Addresses[0].DnsSafeHost);
        var streams = await camera.GetStreamsAsync(Credential);
        Assert.Equal(3, streams.Count);
        Assert.Equal(address.ToString(), streams[0].Uri.DnsSafeHost);
    }

    [Fact]
    public async Task PlaysFromALinkLocalAddress()
    {
        if (IPv6Here.LinkLocal() is not { } address)
        {
            return;
        }

        var packets = RtpH264DepacketizerTests.Recording(Slices);
        using var server = new RtspTestServer(
            RtspTestServer.SdpOf(Slices),
            async play =>
            {
                foreach (var packet in packets)
                {
                    await play.SendAsync(packet);
                }

                await Task.Delay(Timeout.Infinite, play.Token);
            },
            address);
        using var player = new LivePlayer(server.Unstalled());
        player.Start();
        for (int i = 0; i < 3000 && player.Statistics.DecodedFrames < 20; i++)
        {
            await Task.Delay(10);
        }

        Assert.Null(player.Error);
        Assert.True(player.Statistics.DecodedFrames >= 20);
        Assert.All(server.Requests, r => Assert.DoesNotContain("%", r.Url, StringComparison.Ordinal));
    }
}
