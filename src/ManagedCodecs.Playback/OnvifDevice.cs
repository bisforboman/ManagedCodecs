using System.Globalization;
using System.Net;
using System.Xml.Linq;
using ManagedCodecs.Playback.Onvif;
using ManagedCodecs.Playback.Rtsp;

namespace ManagedCodecs.Playback;

/// <summary>
/// An ONVIF camera (or video encoder or recorder): what it said when <see cref="OnvifDiscovery.FindAsync"/> found it,
/// or one at a known address. <see cref="GetStreamsAsync"/> asks it for its streams' RTSP URLs, and
/// <see cref="GetPtzAsync"/> for the control of one that moves.
/// docs/decisions/2026-11-27-live-onvif.md.
/// </summary>
public sealed class OnvifDevice
{
    private const string NameScope = "onvif://www.onvif.org/name/";
    private const string HardwareScope = "onvif://www.onvif.org/hardware/";

    /// <summary>A camera at a known address, where discovery can't reach it (another subnet, a VPN, a NAT).</summary>
    /// <param name="address">
    /// Its ONVIF device service, an absolute http or https URL; most cameras serve it at
    /// <c>http://&lt;host&gt;/onvif/device_service</c>.
    /// </param>
    /// <exception cref="ArgumentException">Not an absolute http or https URL.</exception>
    public OnvifDevice(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsHttp(address))
        {
            throw new ArgumentException("Not an absolute http or https URL.", nameof(address));
        }

        Addresses = [address];
        Scopes = [];
    }

    internal OnvifDevice(string? endpoint, IReadOnlyList<Uri> addresses, IReadOnlyList<string> scopes)
    {
        Endpoint = endpoint;
        Addresses = addresses;
        Scopes = scopes;
    }

    /// <summary>
    /// The camera's endpoint reference, stable across its addresses and restarts (most often <c>urn:uuid:...</c>); null
    /// for one made from an address.
    /// </summary>
    public string? Endpoint { get; }

    /// <summary>The addresses of its ONVIF device service, the one it answered from first.</summary>
    public IReadOnlyList<Uri> Addresses { get; }

    /// <summary>
    /// Its scopes (ONVIF Core 7.3.2.2): URIs such as <c>onvif://www.onvif.org/name/Front_door</c>,
    /// <c>onvif://www.onvif.org/hardware/DS-2CD2043G2</c>, <c>onvif://www.onvif.org/location/...</c>; empty for one made
    /// from an address.
    /// </summary>
    public IReadOnlyList<string> Scopes { get; }

    /// <summary>The name its first <c>name</c> scope gives, unescaped; null without one.</summary>
    public string? Name => Scope(NameScope);

    /// <summary>The hardware its first <c>hardware</c> scope gives (most often the model), unescaped; null without one.</summary>
    public string? Hardware => Scope(HardwareScope);

    /// <summary>
    /// The SHA-256 of the certificate the camera presents over HTTPS, in hex, as <see cref="RtspSource.CertificateHash"/>
    /// takes it: that certificate is accepted whatever its chain, name or dates, and no other. With it,
    /// <see cref="GetStreamsAsync"/> and <see cref="GetPtzAsync"/> ask only the camera's <c>https://</c> addresses, never one
    /// over plain HTTP. Null (the default) leaves the check to the system, which refuses most cameras' self-signed
    /// certificates. Set it before calling them. The streams are most often <c>rtsp://</c>, which it says nothing about.
    /// </summary>
    /// <exception cref="ArgumentException">Not 32 bytes of hex.</exception>
    public string? CertificateHash
    {
        get => _certificateHash;
        set
        {
            _pinned = value is null ? null : CertificatePin.Parse(value, nameof(CertificateHash));
            _certificateHash = value;
        }
    }

    private string? _certificateHash;
    private byte[]? _pinned;

    /// <summary>
    /// Its media profiles and each one's RTSP URL (GetProfiles, then GetStreamUri for RTP over RTSP, from ONVIF's Media
    /// service, or Media2 on a camera without it), from the first of its <see cref="Addresses"/> that answers. A profile
    /// the camera says is not set up for streaming is left out.
    /// </summary>
    /// <param name="credential">
    /// A user of the camera's, or null for one that asks for none: HTTP Digest, else (a camera that refuses it) the
    /// WS-Security UsernameToken. The streams most often take the same credentials (<see cref="RtspSource"/>).
    /// </param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials, or asked for some and none were given.</exception>
    /// <exception cref="HttpRequestException">
    /// No address answered, or one answered with an error; its certificate was refused; or <see cref="CertificateHash"/> is
    /// set and the camera has no <c>https://</c> address.
    /// </exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task<IReadOnlyList<OnvifStream>> GetStreamsAsync(NetworkCredential? credential, CancellationToken cancellationToken = default) =>
        FromAnAddressAsync((address, pinned) => GetStreamsFromAsync(address, credential, pinned, null, cancellationToken));

    /// <summary>
    /// The control of a camera that pans, tilts or zooms, for the profile of one of its streams; null when the camera, or
    /// that profile, has none.
    /// </summary>
    /// <param name="stream">One of this camera's streams (<see cref="GetStreamsAsync"/>).</param>
    /// <param name="credential">
    /// A user of the camera's, as for <see cref="GetStreamsAsync"/>. Moving it often takes more rights than watching.
    /// </param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials, or asked for some and none were given.</exception>
    /// <exception cref="HttpRequestException">
    /// No address answered, or one answered with an error; its certificate was refused; or <see cref="CertificateHash"/> is
    /// set and the camera has no <c>https://</c> address.
    /// </exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task<OnvifPtz?> GetPtzAsync(OnvifStream stream, NetworkCredential? credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return FromAnAddressAsync((address, pinned) => GetPtzFromAsync(address, stream.Profile, credential, pinned, cancellationToken));
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Name ?? Endpoint ?? "ONVIF device"} ({string.Join(", ", Addresses.Select(a => a.OriginalString))})";

    /// <summary>The streams from one device service address; <paramref name="handler"/> for tests.</summary>
    internal static async Task<IReadOnlyList<OnvifStream>> GetStreamsFromAsync(Uri address, NetworkCredential? credential, byte[]? pinned, HttpMessageHandler? handler, CancellationToken cancellationToken)
    {
        using var client = new OnvifClient(address, credential, pinned, handler);
        var (media, isMedia2) = await MediaServiceAsync(client, address, cancellationToken).ConfigureAwait(false);
        media = Reachable(media, address, pinned);
        var ns = isMedia2 ? OnvifSoap.Media2 : OnvifSoap.Media;

        // Media2 leaves a profile's configurations out unless the request names their types (Media2 5.1.2).
        var getProfiles = isMedia2
            ? new XElement(ns + "GetProfiles", new XElement(ns + "Type", "VideoEncoder"))
            : new XElement(ns + "GetProfiles");
        var profiles = await client.CallAsync(media, ns.NamespaceName + "/GetProfiles", getProfiles, cancellationToken).ConfigureAwait(false);
        var streams = new List<OnvifStream>();
        foreach (var profile in OnvifSoap.Children(profiles, "Profiles"))
        {
            string? token = profile.Attribute("token")?.Value;
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            XElement answer;
            try
            {
                answer = await client.CallAsync(media, ns.NamespaceName + "/GetStreamUri", GetStreamUri(token!, isMedia2), cancellationToken).ConfigureAwait(false);
            }
            catch (OnvifFaultException e)
            {
                // A profile without what a stream needs (one a client made and hasn't filled): it has no stream, the others do.
                if (OnvifSoap.HasFaultCode(e.Fault, "IncompleteConfiguration"))
                {
                    continue;
                }

                throw;
            }

            if (!Uri.TryCreate(OnvifSoap.Find(answer, "Uri")?.Value.Trim(), UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException($"The camera's stream URI for profile {token} is not an absolute URI.");
            }

            var encoder = isMedia2
                ? OnvifSoap.Children(OnvifSoap.Children(profile, "Configurations").FirstOrDefault(), "VideoEncoder").FirstOrDefault()
                : OnvifSoap.Children(profile, "VideoEncoderConfiguration").FirstOrDefault();
            var resolution = OnvifSoap.Children(encoder, "Resolution").FirstOrDefault();
            string name = OnvifSoap.Children(profile, "Name").FirstOrDefault()?.Value.Trim() is { Length: > 0 } n ? n : token!;
            string? encoding = OnvifSoap.Children(encoder, "Encoding").FirstOrDefault()?.Value.Trim();
            streams.Add(new OnvifStream(token!, name, IPv6Zone.Add(uri, IPv6Zone.Of(address)), string.IsNullOrEmpty(encoding) ? null : encoding, Number(resolution, "Width"), Number(resolution, "Height")));
        }

        return streams;
    }

    private static async Task<OnvifPtz?> GetPtzFromAsync(Uri address, string profile, NetworkCredential? credential, byte[]? pinned, CancellationToken cancellationToken)
    {
        var client = new OnvifClient(address, credential, pinned);
        OnvifPtz? ptz = null;
        try
        {
            var (media, isMedia2) = await MediaServiceAsync(client, address, cancellationToken).ConfigureAwait(false);
            media = Reachable(media, address, pinned);

            // The profile's PTZ configuration, which names the PTZ node that moves the camera.
            var ns = isMedia2 ? OnvifSoap.Media2 : OnvifSoap.Media;
            var request = isMedia2
                ? new XElement(ns + "GetProfiles", new XElement(ns + "Token", profile), new XElement(ns + "Type", "PTZ"))
                : new XElement(ns + "GetProfile", new XElement(ns + "ProfileToken", profile));
            var answer = await client.CallAsync(media, ns.NamespaceName + "/" + request.Name.LocalName, request, cancellationToken).ConfigureAwait(false);
            var configuration = isMedia2
                ? OnvifSoap.Children(OnvifSoap.Children(OnvifSoap.Children(answer, "Profiles").FirstOrDefault(), "Configurations").FirstOrDefault(), "PTZ").FirstOrDefault()
                : OnvifSoap.Children(OnvifSoap.Children(answer, "Profile").FirstOrDefault(), "PTZConfiguration").FirstOrDefault();
            if (configuration is null || await PtzServiceAsync(client, address, cancellationToken).ConfigureAwait(false) is not { } service)
            {
                return null;
            }

            service = Reachable(service, address, pinned);
            string node = OnvifSoap.Children(configuration, "NodeToken").FirstOrDefault()?.Value.Trim()
                ?? throw new InvalidDataException($"The PTZ configuration of the camera's profile {profile} names no node.");
            var nodeAnswer = await client.CallAsync(
                service,
                OnvifSoap.Ptz.NamespaceName + "/GetNode",
                new XElement(OnvifSoap.Ptz + "GetNode", new XElement(OnvifSoap.Ptz + "NodeToken", node)),
                cancellationToken).ConfigureAwait(false);
            var description = OnvifSoap.Children(nodeAnswer, "PTZNode").FirstOrDefault();
            var spaces = OnvifSoap.Children(description, "SupportedPTZSpaces").FirstOrDefault();
            bool canPanTilt = OnvifSoap.Children(spaces, "ContinuousPanTiltVelocitySpace").Any();
            bool canZoom = OnvifSoap.Children(spaces, "ContinuousZoomVelocitySpace").Any();
            if (canPanTilt || canZoom)
            {
                ptz = new OnvifPtz(client, service, profile, canPanTilt, canZoom, Number(description, "MaximumNumberOfPresets") > 0);
            }

            return ptz;
        }
        finally
        {
            if (ptz is null)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>A service's address as the device at <paramref name="device"/> named it, ready to be asked.</summary>
    /// <exception cref="HttpRequestException">It is over plain HTTP, and a certificate is pinned.</exception>
    private static Uri Reachable(Uri service, Uri device, byte[]? pinned)
    {
        if (pinned is not null && service.Scheme != Uri.UriSchemeHttps)
        {
            // ONVIF Core 8.1.2.1: the address a device gives has the request's scheme.
            throw new HttpRequestException($"The camera, asked over HTTPS, names a service over plain HTTP ({service}), which the pinned certificate can't protect.");
        }

        // A link-local address (IPv6) the camera gives needs the zone this one is reached through.
        return IPv6Zone.Add(service, IPv6Zone.Of(device));
    }

    /// <summary>What <paramref name="ask"/> gets from the first of the <see cref="Addresses"/> that answers.</summary>
    private async Task<T> FromAnAddressAsync<T>(Func<Uri, byte[]?, Task<T>> ask)
    {
        var pinned = _pinned;
        HttpRequestException? failure = null;
        foreach (var address in Addresses)
        {
            if (pinned is not null && address.Scheme != Uri.UriSchemeHttps)
            {
                continue; // plain HTTP: any device could answer there
            }

            try
            {
                return await ask(address, pinned).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                failure = e; // the next address, if there is one
            }
        }

        throw failure ?? new HttpRequestException(pinned is null
            ? "The camera has no device service address."
            : "The camera has no https:// device service address, which CertificateHash is for.");
    }

    internal static bool IsHttp(Uri uri) => uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// The request for a profile's RTSP URL. Media names the stream and its transport apart; Media2 has one name for
    /// both, whose <c>RTSP</c> is RTP over the RTSP connection, as <see cref="RtspSource"/> asks for first (Media2 5.4.1).
    /// </summary>
    private static XElement GetStreamUri(string token, bool isMedia2) => isMedia2
        ? new XElement(
            OnvifSoap.Media2 + "GetStreamUri",
            new XElement(OnvifSoap.Media2 + "Protocol", "RTSP"),
            new XElement(OnvifSoap.Media2 + "ProfileToken", token))
        : new XElement(
            OnvifSoap.Media + "GetStreamUri",
            new XElement(
                OnvifSoap.Media + "StreamSetup",
                new XElement(OnvifSoap.Schema + "Stream", "RTP-Unicast"),
                new XElement(OnvifSoap.Schema + "Transport", new XElement(OnvifSoap.Schema + "Protocol", "RTSP"))),
            new XElement(OnvifSoap.Media + "ProfileToken", token));

    /// <summary>
    /// The media service's address, and whether it is Media2: GetServices' service in Media's namespace, else in
    /// Media2's (a device without Media), else (older devices) GetCapabilities' Media, which can't name Media2, else the
    /// device service itself (ONVIF Core 8.1.2).
    /// </summary>
    private static async Task<(Uri Address, bool IsMedia2)> MediaServiceAsync(OnvifClient client, Uri device, CancellationToken cancellationToken)
    {
        try
        {
            var services = await GetServicesAsync(client, device, cancellationToken).ConfigureAwait(false);
            if (Service(services, OnvifSoap.Media) is { } media)
            {
                return (media, false);
            }

            if (Service(services, OnvifSoap.Media2) is { } media2)
            {
                return (media2, true);
            }
        }
        catch (HttpRequestException)
        {
            // No GetServices (a fault): GetCapabilities below.
        }

        try
        {
            var capabilities = await GetCapabilitiesAsync(client, device, "Media", cancellationToken).ConfigureAwait(false);
            if (Address(OnvifSoap.Children(OnvifSoap.Find(capabilities, "Media"), "XAddr").FirstOrDefault()) is { } media)
            {
                return (media, false);
            }
        }
        catch (HttpRequestException)
        {
            // Neither: the device service itself, which some devices serve every service at.
        }

        return (device, false);
    }

    /// <summary>
    /// The PTZ service's address, or null for a device without one: from GetServices, or (older devices, where that is a
    /// fault) GetCapabilities. Unlike the media service every device has, no answer isn't taken for "none".
    /// </summary>
    private static async Task<Uri?> PtzServiceAsync(OnvifClient client, Uri device, CancellationToken cancellationToken)
    {
        try
        {
            return Service(await GetServicesAsync(client, device, cancellationToken).ConfigureAwait(false), OnvifSoap.Ptz);
        }
        catch (OnvifFaultException)
        {
            // No GetServices: GetCapabilities below.
        }

        try
        {
            var capabilities = await GetCapabilitiesAsync(client, device, "PTZ", cancellationToken).ConfigureAwait(false);
            return Address(OnvifSoap.Children(OnvifSoap.Find(capabilities, "PTZ"), "XAddr").FirstOrDefault());
        }
        catch (OnvifFaultException)
        {
            return null; // no such service (NoSuchService)
        }
    }

    private static Task<XElement> GetServicesAsync(OnvifClient client, Uri device, CancellationToken cancellationToken) =>
        client.CallAsync(device, "http://www.onvif.org/ver10/device/wsdl/GetServices", new XElement(OnvifSoap.Device + "GetServices", new XElement(OnvifSoap.Device + "IncludeCapability", "false")), cancellationToken);

    private static Task<XElement> GetCapabilitiesAsync(OnvifClient client, Uri device, string category, CancellationToken cancellationToken) =>
        client.CallAsync(device, "http://www.onvif.org/ver10/device/wsdl/GetCapabilities", new XElement(OnvifSoap.Device + "GetCapabilities", new XElement(OnvifSoap.Device + "Category", category)), cancellationToken);

    /// <summary>The address GetServices' answer gives for the service in <paramref name="ns"/>, or null.</summary>
    private static Uri? Service(XElement services, XNamespace ns)
    {
        foreach (var service in OnvifSoap.Children(services, "Service"))
        {
            if (OnvifSoap.Children(service, "Namespace").FirstOrDefault()?.Value.Trim() == ns.NamespaceName
                && Address(OnvifSoap.Children(service, "XAddr").FirstOrDefault()) is { } address)
            {
                return address;
            }
        }

        return null;
    }

    private static Uri? Address(XElement? element) =>
        Uri.TryCreate(element?.Value.Trim(), UriKind.Absolute, out var uri) && IsHttp(uri) ? uri : null;

    private static int Number(XElement? parent, string name) =>
        int.TryParse(OnvifSoap.Children(parent, name).FirstOrDefault()?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : 0;

    private string? Scope(string prefix)
    {
        foreach (var scope in Scopes)
        {
            if (scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && scope.Length > prefix.Length)
            {
                return Uri.UnescapeDataString(scope.Substring(prefix.Length));
            }
        }

        return null;
    }
}
