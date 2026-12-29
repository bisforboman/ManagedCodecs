using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ManagedCodecs.Tests.Playback;

/// <summary>How a simulated ONVIF device authenticates its media service's calls.</summary>
public enum OnvifAuth
{
    /// <summary>None asked for.</summary>
    None,

    /// <summary>HTTP Digest (RFC 2617, qop=auth), as ONVIF Core 5.9.1 makes the rule.</summary>
    Digest,

    /// <summary>The WS-Security UsernameToken only: 400 and a NotAuthorized fault without a valid one (legacy devices).</summary>
    UsernameToken,
}

/// <summary>How a simulated ONVIF device moves.</summary>
public enum OnvifMoves
{
    /// <summary>It doesn't: no PTZ service.</summary>
    None,

    /// <summary>It pans, tilts and zooms.</summary>
    PanTiltZoom,

    /// <summary>It only zooms, and saves no presets.</summary>
    Zoom,

    /// <summary>A PTZ node with no way to move.</summary>
    Nothing,
}

/// <summary>The media services a simulated ONVIF device lists in GetServices.</summary>
public enum OnvifMedia
{
    /// <summary>Media (ver10) alone.</summary>
    Media,

    /// <summary>Media2 (ver20) alone.</summary>
    Media2,

    /// <summary>Media2, then Media.</summary>
    Both,
}

/// <summary>
/// A simulated ONVIF camera, written from the specifications independently of the library's code: a WS-Discovery
/// responder (on a port of its own, or joined to the multicast group) and an HTTP server answering GetServices,
/// GetCapabilities, GetSystemDateAndTime, GetProfiles and GetStreamUri. Its XML uses other prefixes than the library's
/// (as devices' do), and its clock can be set off.
/// </summary>
public sealed class OnvifTestDevice : IDisposable
{
    public const string User = "admin";
    public const string Password = "Secret 42";

    private static readonly Regex DigestParameter = new(@"([a-z]+)=(""[^""]*""|[^,\s]*)", RegexOptions.CultureInvariant);

    private readonly string _host = "127.0.0.1";
    private readonly Socket _udp;
    private readonly TcpListener _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _udpLoop;
    private readonly Task _httpLoop;
    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <param name="multicast">Joins 239.255.255.250:3702 on loopback (shared, with address reuse) instead of a port of its own.</param>
    /// <param name="ipv6">
    /// An IPv6 address of this machine to be reached at instead of 127.0.0.1, a link-local one with its zone; multicast
    /// then joins [FF02::C]:3702 on that zone's interface.
    /// </param>
    public OnvifTestDevice(bool multicast = false, IPAddress? ipv6 = null)
    {
        _http = new TcpListener(ipv6 ?? IPAddress.Loopback, 0);
        _http.Start();
        if (ipv6 is not null)
        {
            // Its URLs name the address as a camera does: without the zone, which only this machine knows.
            _host = $"[{new IPAddress(ipv6.GetAddressBytes())}]";
            _udp = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            if (multicast)
            {
                _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.Bind(new IPEndPoint(IPAddress.IPv6Any, 3702));
                _udp.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership, new IPv6MulticastOption(IPAddress.Parse("FF02::C"), ipv6.ScopeId));
            }
            else
            {
                _udp.Bind(new IPEndPoint(ipv6, 0));
            }

            _udpLoop = Task.Run(UdpLoopAsync);
            _httpLoop = Task.Run(HttpLoopAsync);
            return;
        }

        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (multicast)
        {
            _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Bind(new IPEndPoint(IPAddress.Any, 3702));
            _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("239.255.255.250"), IPAddress.Loopback));
        }
        else
        {
            _udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        }

        _udpLoop = Task.Run(UdpLoopAsync);
        _httpLoop = Task.Run(HttpLoopAsync);
    }

    /// <summary>The discovery responder's address (for a unicast probe).</summary>
    public IPEndPoint DiscoveryEndPoint => (IPEndPoint)_udp.LocalEndPoint!;

    /// <summary>The device service's URL.</summary>
    public Uri DeviceService => new(Address("/onvif/device_service"));

    public string Endpoint { get; init; } = "urn:uuid:" + Guid.NewGuid();

    public string[] Types { get; init; } = ["dn:NetworkVideoTransmitter", "tds:Device"];

    public string[] Scopes { get; init; } =
    [
        "onvif://www.onvif.org/type/video_encoder",
        "onvif://www.onvif.org/Profile/Streaming",
        "onvif://www.onvif.org/name/Front%20door",
        "onvif://www.onvif.org/hardware/IPC-1234",
        "onvif://www.onvif.org/location/country/sweden",
    ];

    /// <summary>Extra addresses listed after the device service's own in XAddrs.</summary>
    public string[] ExtraAddresses { get; init; } = [];

    /// <summary>Answers every probe, whatever types it names (as some printers and PCs do, against WS-Discovery 5.1).</summary>
    public bool AnswersAnyProbe { get; init; }

    /// <summary>Lists the device service's own address after <see cref="ExtraAddresses"/> in XAddrs.</summary>
    public bool OwnAddressLast { get; init; }

    /// <summary>Answers a probe with this message ID in RelatesTo instead of the probe's.</summary>
    public string? WrongRelatesTo { get; init; }

    /// <summary>Also sends a datagram that isn't XML before each answer.</summary>
    public bool SendsGarbage { get; init; }

    public OnvifAuth Auth { get; init; } = OnvifAuth.Digest;

    /// <summary>The device's clock minus the real one.</summary>
    public TimeSpan ClockOffset { get; init; }

    /// <summary>GetServices answers with a fault (an older device): the media service is found by GetCapabilities.</summary>
    public bool NoGetServices { get; init; }

    /// <summary>The media service's path (on the device service's host and port).</summary>
    public string MediaPath { get; init; } = "/onvif/media_service";

    /// <summary>The media services it has. Media2's is at <see cref="Media2Path"/>.</summary>
    public OnvifMedia Services { get; init; } = OnvifMedia.Media;

    /// <summary>Its last profile is one a client made and hasn't filled: GetStreamUri answers IncompleteConfiguration.</summary>
    public bool IncompleteProfile { get; init; }

    /// <summary>GetStreamUri for the second profile answers with a fault that says nothing of the profile's configuration.</summary>
    public bool StreamConflict { get; init; }

    /// <summary>Serves HTTPS with this certificate (and its private key), on the same port.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Names its media services' addresses over plain HTTP, whatever it was asked over (against ONVIF Core 8.1.2.1).</summary>
    public bool NamesMediaOverHttp { get; init; }

    /// <summary>How it moves: the first profile's PTZ configuration, at <see cref="PtzPath"/>.</summary>
    public OnvifMoves Moves { get; init; }

    /// <summary>Its presets' names by token.</summary>
    public SortedDictionary<string, string?> Presets { get; } = new(StringComparer.Ordinal) { ["1"] = "Gate & road", ["2"] = null };

    /// <summary>SetPreset's answer leaves out the token.</summary>
    public bool NoPresetToken { get; init; }

    /// <summary>GotoHomePosition answers NoHomePosition.</summary>
    public bool NoHome { get; init; }

    /// <summary>How long it takes over a ContinuousMove before answering, and before <see cref="Movements"/> has it.</summary>
    public TimeSpan MoveDelay { get; init; }

    /// <summary>The PTZ requests it carried out, in order.</summary>
    public List<string> Movements { get; } = [];

    /// <summary>The probes received, by message ID.</summary>
    public List<string> ProbeIds { get; } = [];

    /// <summary>The SOAP actions received over HTTP, in order.</summary>
    public List<string> Calls { get; } = [];

    private const string PtzPath = "/onvif/ptz_service";
    private const string GenericPanTilt = "http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocityGenericSpace";
    private const string GenericZoom = "http://www.onvif.org/ver10/tptz/ZoomSpaces/VelocityGenericSpace";

    private const string Media2Path = "/onvif/media2_service";

    public void Dispose()
    {
        _stop.Cancel();
        _udp.Dispose();
        _http.Stop();
        try
        {
            Task.WaitAll([_udpLoop, _httpLoop], TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The loops end on the closed sockets.
        }

        _stop.Dispose();
    }

    private async Task UdpLoopAsync()
    {
        var buffer = new byte[65536];
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(_udp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0), _stop.Token);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            XDocument probe;
            try
            {
                probe = XDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.ReceivedBytes));
            }
            catch (System.Xml.XmlException)
            {
                continue;
            }

            XNamespace a = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
            XNamespace d = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
            string id = probe.Descendants(a + "MessageID").Single().Value;
            var types = probe.Descendants(d + "Types").SingleOrDefault();
            lock (ProbeIds)
            {
                ProbeIds.Add(id);
            }

            // WS-Discovery 5.1: a target matches only if it has every type the probe names.
            if (types is not null && !AnswersAnyProbe && !Matches(types))
            {
                continue;
            }

            if (SendsGarbage)
            {
                await _udp.SendToAsync(Encoding.UTF8.GetBytes("<not xml"), SocketFlags.None, result.RemoteEndPoint);
            }

            var answer = Encoding.UTF8.GetBytes(ProbeMatches(WrongRelatesTo ?? id));
            await _udp.SendToAsync(answer, SocketFlags.None, result.RemoteEndPoint);
        }
    }

    private bool Matches(XElement types)
    {
        foreach (var item in types.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = item.IndexOf(':', StringComparison.Ordinal);
            var ns = types.GetNamespaceOfPrefix(item[..colon])!.NamespaceName;
            string local = item[(colon + 1)..];
            bool has = (ns == "http://www.onvif.org/ver10/device/wsdl" && local == "Device" && Types.Contains("tds:Device"))
                || (ns == "http://www.onvif.org/ver10/network/wsdl" && local == "NetworkVideoTransmitter" && Types.Contains("dn:NetworkVideoTransmitter"))
                || (ns == "http://printer.example.org/2003/imaging" && Types.Contains("i:PrintBasic"));
            if (!has)
            {
                return false;
            }
        }

        return true;
    }

    private string ProbeMatches(string relatesTo)
    {
        string xaddrs = string.Join(' ', OwnAddressLast ? ExtraAddresses.Append(DeviceService.AbsoluteUri) : ExtraAddresses.Prepend(DeviceService.AbsoluteUri));
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://www.w3.org/2003/05/soap-envelope" xmlns:wsa="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:wsdd="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:dn="http://www.onvif.org/ver10/network/wsdl" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:i="http://printer.example.org/2003/imaging">
              <SOAP-ENV:Header>
                <wsa:MessageID>urn:uuid:{Guid.NewGuid()}</wsa:MessageID>
                <wsa:RelatesTo>{relatesTo}</wsa:RelatesTo>
                <wsa:To SOAP-ENV:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>
                <wsa:Action SOAP-ENV:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2005/04/discovery/ProbeMatches</wsa:Action>
                <wsdd:AppSequence InstanceId="1" MessageNumber="1"/>
              </SOAP-ENV:Header>
              <SOAP-ENV:Body>
                <wsdd:ProbeMatches>
                  <wsdd:ProbeMatch>
                    <wsa:EndpointReference><wsa:Address>{Endpoint}</wsa:Address></wsa:EndpointReference>
                    <wsdd:Types>{string.Join(' ', Types)}</wsdd:Types>
                    <wsdd:Scopes>{string.Join(' ', Scopes)}</wsdd:Scopes>
                    <wsdd:XAddrs>{xaddrs}</wsdd:XAddrs>
                    <wsdd:MetadataVersion>1</wsdd:MetadataVersion>
                  </wsdd:ProbeMatch>
                </wsdd:ProbeMatches>
              </SOAP-ENV:Body>
            </SOAP-ENV:Envelope>
            """;
    }

    private async Task HttpLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _http.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            Stream stream = client.GetStream();
            if (Certificate is not null)
            {
                var tls = new SslStream(stream);
                try
                {
                    await tls.AuthenticateAsServerAsync(Certificate);
                }
                catch (Exception e) when (e is AuthenticationException or IOException)
                {
                    return; // the client refused the certificate
                }

                stream = tls;
            }

            try
            {
                while (true)
                {
                    var (method, path, headers, body) = await ReadRequestAsync(stream);
                    if (method is null)
                    {
                        return;
                    }

                    if (body.Contains("ContinuousMove", StringComparison.Ordinal))
                    {
                        await Task.Delay(MoveDelay);
                    }

                    var (status, extra, content) = Answer(method, path!, headers, body);
                    var bytes = Encoding.UTF8.GetBytes(content);
                    var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/soap+xml; charset=utf-8\r\nContent-Length: {bytes.Length}\r\n{extra}\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(bytes);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                // The client closed the connection.
            }
        }
    }

    private static async Task<(string? Method, string? Path, Dictionary<string, string> Headers, string Body)> ReadRequestAsync(Stream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return (null, null, [], "");
            }

            head.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        int length = headers.TryGetValue("Content-Length", out var l) ? int.Parse(l, CultureInfo.InvariantCulture) : 0;
        var body = new byte[length];
        await stream.ReadExactlyAsync(body);
        return (parts[0], parts[1], headers, Encoding.UTF8.GetString(body));
    }

    private (int Status, string Headers, string Body) Answer(string method, string path, Dictionary<string, string> headers, string body)
    {
        var request = XDocument.Parse(body);
        XNamespace s = "http://www.w3.org/2003/05/soap-envelope";
        var call = request.Root!.Element(s + "Body")!.Elements().Single();
        string action = call.Name.LocalName;
        lock (Calls)
        {
            Calls.Add(action);
        }

        // SOAP 1.2's action, a parameter of the media type (RFC 3902), must name the body's operation: devices route by either.
        var type = headers.GetValueOrDefault("Content-Type") ?? "";
        var named = Regex.Match(type, "action=\"([^\"]*)\"", RegexOptions.CultureInvariant).Groups[1].Value;
        if (named != call.Name.NamespaceName + "/" + action)
        {
            return (400, "", Fault("ter:ActionNotSupported", $"The action {named} is not the body's {action}"));
        }

        bool deviceService = path == DeviceService.AbsolutePath;
        bool preAuth = deviceService && action is "GetServices" or "GetCapabilities" or "GetSystemDateAndTime";
        if (!preAuth && Auth == OnvifAuth.Digest && !DigestValid(method, path, headers))
        {
            return (401, $"WWW-Authenticate: Digest realm=\"onvif\", qop=\"auth\", nonce=\"{_nonce}\", algorithm=MD5\r\n", "");
        }

        if (!preAuth && Auth == OnvifAuth.UsernameToken && !TokenValid(request))
        {
            return (400, "", Fault("ter:NotAuthorized", "Sender not authorized"));
        }

        return action switch
        {
            "GetServices" when deviceService && NoGetServices => (400, "", Fault("ter:ActionNotSupported", "Optional Action Not Implemented")),
            "GetServices" when deviceService => (200, "", Envelope($"""
                <tds:GetServicesResponse>
                  <tds:Service><tds:Namespace>http://www.onvif.org/ver10/device/wsdl</tds:Namespace><tds:XAddr>{DeviceService.AbsoluteUri}</tds:XAddr><tds:Version><tt:Major>2</tt:Major><tt:Minor>60</tt:Minor></tds:Version></tds:Service>
                  {(Services == OnvifMedia.Media ? "" : Service("http://www.onvif.org/ver20/media/wsdl", Media2Path))}
                  {(Services == OnvifMedia.Media2 ? "" : Service("http://www.onvif.org/ver10/media/wsdl", MediaPath))}
                  {(Moves == OnvifMoves.None ? "" : Service("http://www.onvif.org/ver20/ptz/wsdl", PtzPath))}
                </tds:GetServicesResponse>
                """)),
            "GetCapabilities" when deviceService && Value(call, "Category") == "PTZ" => Moves == OnvifMoves.None
                ? (500, "", Fault("ter:ActionNotSupported", "No such service", "ter:NoSuchService"))
                : (200, "", Envelope($"<tds:GetCapabilitiesResponse><tds:Capabilities><tt:PTZ><tt:XAddr>{MediaAddress(PtzPath)}</tt:XAddr></tt:PTZ></tds:Capabilities></tds:GetCapabilitiesResponse>")),
            "GetCapabilities" when deviceService && Services == OnvifMedia.Media2 => (200, "", Envelope("<tds:GetCapabilitiesResponse><tds:Capabilities/></tds:GetCapabilitiesResponse>")),
            "GetCapabilities" when deviceService => (200, "", Envelope($"""
                <tds:GetCapabilitiesResponse><tds:Capabilities><tt:Media><tt:XAddr>{Media}</tt:XAddr></tt:Media></tds:Capabilities></tds:GetCapabilitiesResponse>
                """)),
            "GetSystemDateAndTime" when deviceService => (200, "", Envelope(DateAndTime())),
            _ when path == PtzPath && Moves != OnvifMoves.None && call.Name.Namespace == Tptz => Ptz(call),
            "GetProfile" when path == MediaPath && Services != OnvifMedia.Media2 && call.Name.Namespace != Tr2 => Value(call, "ProfileToken") is "Profile_1" or "Profile_2"
                ? (200, "", Envelope($"<trt:GetProfileResponse><trt:Profile token=\"{Value(call, "ProfileToken")}\" fixed=\"true\"><tt:Name>p</tt:Name>{(Value(call, "ProfileToken") == "Profile_1" ? PtzConfiguration("tt:PTZConfiguration") : "")}</trt:Profile></trt:GetProfileResponse>"))
                : (400, "", Fault("ter:InvalidArgVal", "No such profile", "ter:NoProfile")),
            "GetProfiles" when path == Media2Path && Services != OnvifMedia.Media && call.Name.Namespace == Tr2 => (200, "", Envelope(Media2Profiles(call))),
            "GetStreamUri" when path == Media2Path && Services != OnvifMedia.Media && call.Name.Namespace == Tr2 => Media2StreamUri(call),
            "GetProfiles" when path == MediaPath && Services != OnvifMedia.Media2 && call.Name.Namespace != Tr2 => (200, "", Envelope("""
                <trt:GetProfilesResponse>
                  <trt:Profiles token="Profile_1" fixed="true"><tt:Name>mainStream</tt:Name>
                    <tt:VideoEncoderConfiguration token="VE1"><tt:Name>VE1</tt:Name><tt:Encoding>H264</tt:Encoding><tt:Resolution><tt:Width>1920</tt:Width><tt:Height>1080</tt:Height></tt:Resolution></tt:VideoEncoderConfiguration>
                  </trt:Profiles>
                  <trt:Profiles token="Profile_2" fixed="true"><tt:Name>subStream</tt:Name>
                    <tt:VideoEncoderConfiguration token="VE2"><tt:Name>VE2</tt:Name><tt:Encoding>JPEG</tt:Encoding><tt:Resolution><tt:Width>640</tt:Width><tt:Height>360</tt:Height></tt:Resolution></tt:VideoEncoderConfiguration>
                  </trt:Profiles>
                  <trt:Profiles token="Profile_3" fixed="false"><tt:Name>metadata</tt:Name></trt:Profiles>
                </trt:GetProfilesResponse>
                """)),
            "GetStreamUri" when path == MediaPath && Services != OnvifMedia.Media2 && call.Name.Namespace != Tr2 => StreamUri(call),
            _ => (400, "", Fault("ter:ActionNotSupported", "Unknown action " + action)),
        };
    }

    private static readonly XNamespace Tr2 = "http://www.onvif.org/ver20/media/wsdl";

    private string Media => MediaAddress(MediaPath);

    private string MediaAddress(string path) => NamesMediaOverHttp ? Address(path).Replace("https://", "http://", StringComparison.Ordinal) : Address(path);

    private string Address(string path) => $"{(Certificate is null ? "http" : "https")}://{_host}:{((IPEndPoint)_http.LocalEndpoint).Port}{path}";

    private string Service(string ns, string path) =>
        $"<tds:Service><tds:Namespace>{ns}</tds:Namespace><tds:XAddr>{MediaAddress(path)}</tds:XAddr><tds:Version><tt:Major>2</tt:Major><tt:Minor>60</tt:Minor></tds:Version></tds:Service>";

    private static readonly XNamespace Tptz = "http://www.onvif.org/ver20/ptz/wsdl";

    private static string? Value(XElement call, string name) => call.Element(call.Name.Namespace + name)?.Value;

    // The default space is degrees a second, as a camera may choose: a request that names no space means that.
    private string PtzConfiguration(string element) => Moves == OnvifMoves.None ? "" : $"""
        <{element} token="PTZ1"><tt:Name>PTZ</tt:Name><tt:UseCount>1</tt:UseCount><tt:NodeToken>Node_1</tt:NodeToken>
        <tt:DefaultContinuousPanTiltVelocitySpace>http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocitySpaceDegrees</tt:DefaultContinuousPanTiltVelocitySpace>
        <tt:DefaultPTZTimeout>PT10S</tt:DefaultPTZTimeout></{element}>
        """;

    /// <summary>The PTZ service (PTZ 5.1.3, 5.3.3, 5.3.5, 5.4, 5.5), strict about what a request may say.</summary>
    private (int, string, string) Ptz(XElement call)
    {
        XNamespace tt = "http://www.onvif.org/ver10/schema";
        string operation = call.Name.LocalName;
        string Done(string content = "") => Envelope($"<tptz:{operation}Response>{content}</tptz:{operation}Response>");
        (int, string, string) Bad(string code) => (400, "", Fault("ter:InvalidArgVal", "Can't do that", "ter:" + code)); // the words say nothing
        if (operation == "GetNode")
        {
            string panTilt = Moves == OnvifMoves.PanTiltZoom ? $"<tt:ContinuousPanTiltVelocitySpace><tt:URI>{GenericPanTilt}</tt:URI></tt:ContinuousPanTiltVelocitySpace>" : "";
            string zoom = Moves != OnvifMoves.Nothing ? $"<tt:ContinuousZoomVelocitySpace><tt:URI>{GenericZoom}</tt:URI></tt:ContinuousZoomVelocitySpace>" : "";
            return Value(call, "NodeToken") != "Node_1" ? Bad("NoEntity") : (200, "", Done($"""
                <tptz:PTZNode token="Node_1"><tt:Name>n</tt:Name><tt:SupportedPTZSpaces>{panTilt}{zoom}</tt:SupportedPTZSpaces>
                <tt:MaximumNumberOfPresets>{(Moves == OnvifMoves.PanTiltZoom ? 16 : 0)}</tt:MaximumNumberOfPresets><tt:HomeSupported>true</tt:HomeSupported></tptz:PTZNode>
                """));
        }

        if (Value(call, "ProfileToken") != "Profile_1")
        {
            return Bad("NoPTZProfile");
        }

        string movement = operation;
        switch (operation)
        {
            case "ContinuousMove":
                foreach (var part in call.Element(Tptz + "Velocity")!.Elements())
                {
                    bool panTilt = part.Name == tt + "PanTilt";
                    if ((string?)part.Attribute("space") != (panTilt ? GenericPanTilt : GenericZoom) || (panTilt && Moves != OnvifMoves.PanTiltZoom))
                    {
                        return Bad("SpaceNotSupported");
                    }

                    movement += $" {part.Name.LocalName} {part.Attribute("x")!.Value}{(panTilt ? " " + part.Attribute("y")!.Value : "")}";
                }

                movement += Value(call, "Timeout") is { } timeout ? " " + timeout : "";
                break;
            case "Stop":
                movement += $" {Value(call, "PanTilt")} {Value(call, "Zoom")}";
                break;
            case "GetPresets" when Moves == OnvifMoves.PanTiltZoom:
                return (200, "", Done(string.Concat(Presets.Select(p => new XElement(Tptz + "Preset", new XAttribute("token", p.Key), p.Value is null ? null : new XElement(tt + "Name", p.Value)).ToString()))));
            case "GotoPreset" or "RemovePreset" or "SetPreset" when Moves == OnvifMoves.PanTiltZoom:
                string? preset = Value(call, "PresetToken");
                string? name = Value(call, "PresetName");
                if (operation == "SetPreset" ? preset is not null && !Presets.ContainsKey(preset) : preset is null || !Presets.ContainsKey(preset))
                {
                    return Bad("NoToken");
                }

                if (operation == "SetPreset")
                {
                    // Refused while it moves, and for a name another preset has (PTZ 5.4.1).
                    if (Movements.LastOrDefault()?.StartsWith("ContinuousMove", StringComparison.Ordinal) == true)
                    {
                        return (500, "", Fault("ter:Action", "Moving", "ter:MovingPTZ"));
                    }

                    if (name is not null && Presets.Any(p => p.Key != preset && p.Value == name))
                    {
                        return Bad("PresetExist");
                    }

                    preset ??= "new" + Presets.Count;
                    Presets[preset] = name ?? Presets.GetValueOrDefault(preset);
                    Movements.Add($"SetPreset {preset}");
                    return (200, "", Done(NoPresetToken ? "" : $"<tptz:PresetToken>{preset}</tptz:PresetToken>"));
                }

                if (operation == "RemovePreset")
                {
                    Presets.Remove(preset!);
                }

                movement += " " + preset;
                break;
            case "GotoHomePosition":
                if (NoHome)
                {
                    return Bad("NoHomePosition");
                }

                break;
            default:
                return (400, "", Fault("ter:ActionNotSupported", "Unknown action " + operation));
        }

        lock (Movements)
        {
            Movements.Add(movement);
        }

        return (200, "", Done());
    }

    /// <summary>Media2 5.1.2: a profile's configurations are only those of the types the request names, none without any.</summary>
    private string Media2Profiles(XElement call)
    {
        if (Value(call, "Token") is { } one)
        {
            string ptz = one == "Profile_1" && call.Elements(Tr2 + "Type").Any(t => t.Value is "PTZ" or "All") ? PtzConfiguration("tr2:PTZ") : "";
            return $"<tr2:GetProfilesResponse><tr2:Profiles token=\"{one}\" fixed=\"true\"><tr2:Name>p</tr2:Name><tr2:Configurations>{ptz}</tr2:Configurations></tr2:Profiles></tr2:GetProfilesResponse>";
        }

        var types = call.Elements(Tr2 + "Type").Select(t => t.Value).ToArray();
        string Profile(string token, string name, string? encoding, int width, int height)
        {
            string source = types.Contains("All") || types.Contains("VideoSource")
                ? "<tr2:VideoSource token=\"VS1\"><tt:Name>VS1</tt:Name><tt:UseCount>1</tt:UseCount><tt:SourceToken>S1</tt:SourceToken><tt:Bounds x=\"0\" y=\"0\" width=\"3840\" height=\"2160\"/></tr2:VideoSource>"
                : "";
            string encoder = encoding is not null && (types.Contains("All") || types.Contains("VideoEncoder"))
                ? $"<tr2:VideoEncoder token=\"VE_{token}\" GovLength=\"50\" Profile=\"Main\"><tt:Name>VE</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>{encoding}</tt:Encoding><tt:Resolution><tt:Width>{width}</tt:Width><tt:Height>{height}</tt:Height></tt:Resolution><tt:Quality>4</tt:Quality></tr2:VideoEncoder>"
                : "";
            string configurations = types.Length == 0 ? "" : $"<tr2:Configurations>{source}{encoder}</tr2:Configurations>";
            return $"<tr2:Profiles token=\"{token}\" fixed=\"true\"><tr2:Name>{name}</tr2:Name>{configurations}</tr2:Profiles>";
        }

        return $"<tr2:GetProfilesResponse>{Profile("Profile_1", "mainStream", "H265", 3840, 2160)}{Profile("Profile_2", "subStream", "H264", 1280, 720)}{Profile("Profile_3", "metadata", null, 0, 0)}</tr2:GetProfilesResponse>";
    }

    /// <summary>Media2 5.4.1: one name for the stream and its transport, and the URI straight in the response.</summary>
    private (int, string, string) Media2StreamUri(XElement call)
    {
        string token = call.Element(Tr2 + "ProfileToken")!.Value;
        if (call.Element(Tr2 + "Protocol")?.Value != "RTSP")
        {
            return (400, "", Fault("ter:InvalidStreamSetup", "Unsupported protocol"));
        }

        return StreamFault(token)
            ?? (200, "", Envelope($"<tr2:GetStreamUriResponse><tr2:Uri>rtsp://{_host}:554/media2/{token}</tr2:Uri></tr2:GetStreamUriResponse>"));
    }

    private (int, string, string)? StreamFault(string token) => token switch
    {
        "Profile_3" when IncompleteProfile => (500, "", Fault("ter:Action", "The profile has no source configuration", "ter:IncompleteConfiguration")),
        "Profile_2" when StreamConflict => (400, "", Fault("ter:OperationProhibited", "Another stream conflicts", "ter:StreamConflict")),
        _ => null,
    };

    private (int, string, string) StreamUri(XElement call)
    {
        XNamespace trt = "http://www.onvif.org/ver10/media/wsdl";
        XNamespace tt = "http://www.onvif.org/ver10/schema";
        string token = call.Element(trt + "ProfileToken")!.Value;
        var setup = call.Element(trt + "StreamSetup")!;
        if (setup.Element(tt + "Stream")?.Value != "RTP-Unicast" || setup.Element(tt + "Transport")?.Element(tt + "Protocol")?.Value != "RTSP")
        {
            return (400, "", Fault("ter:InvalidStreamSetup", "Unsupported stream setup"));
        }

        if (StreamFault(token) is { } fault)
        {
            return fault;
        }

        string channel = token switch { "Profile_1" => "101", "Profile_2" => "102", _ => "103" };
        return (200, "", Envelope($"""
            <trt:GetStreamUriResponse><trt:MediaUri><tt:Uri>rtsp://{_host}:554/Streaming/Channels/{channel}?transportmode=unicast&amp;profile={token}</tt:Uri><tt:InvalidAfterConnect>false</tt:InvalidAfterConnect><tt:InvalidAfterReboot>false</tt:InvalidAfterReboot><tt:Timeout>PT0S</tt:Timeout></trt:MediaUri></trt:GetStreamUriResponse>
            """));
    }

    private string DateAndTime()
    {
        var now = DateTime.UtcNow + ClockOffset;
        return $"""
            <tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:DateTimeType>Manual</tt:DateTimeType><tt:DaylightSavings>false</tt:DaylightSavings>
            <tt:UTCDateTime><tt:Time><tt:Hour>{now.Hour}</tt:Hour><tt:Minute>{now.Minute}</tt:Minute><tt:Second>{now.Second}</tt:Second></tt:Time><tt:Date><tt:Year>{now.Year}</tt:Year><tt:Month>{now.Month}</tt:Month><tt:Day>{now.Day}</tt:Day></tt:Date></tt:UTCDateTime>
            </tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>
            """;
    }

    /// <summary>RFC 2617's check of the client's response, with qop=auth.</summary>
    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "The simulated device checks RFC 2617's Digest, which is defined over MD5.")]
    private bool DigestValid(string method, string path, Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out var authorization) || !authorization.StartsWith("Digest ", StringComparison.Ordinal))
        {
            return false;
        }

        var p = DigestParameter.Matches(authorization[7..]).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('"'));
        if (p.GetValueOrDefault("username") != User || p.GetValueOrDefault("nonce") != _nonce || p.GetValueOrDefault("uri") != path)
        {
            return false;
        }

        static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
        string ha1 = Md5($"{User}:onvif:{Password}");
        string ha2 = Md5($"{method}:{path}");
        string expected = Md5($"{ha1}:{_nonce}:{p.GetValueOrDefault("nc")}:{p.GetValueOrDefault("cnonce")}:auth:{ha2}");
        return p.GetValueOrDefault("response") == expected;
    }

    /// <summary>
    /// The UsernameToken Profile's check: PasswordDigest = Base64(SHA-1(nonce + created + password)), and Created within
    /// five minutes of the device's own clock (which is what rejects a client that ignores the device's time).
    /// </summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "The simulated device checks the UsernameToken Profile's PasswordDigest, which is defined over SHA-1.")]
    private bool TokenValid(XDocument request)
    {
        XNamespace wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
        XNamespace wsu = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
        var token = request.Descendants(wsse + "UsernameToken").SingleOrDefault();
        if (token is null || token.Element(wsse + "Username")?.Value != User)
        {
            return false;
        }

        string created = token.Element(wsu + "Created")!.Value;
        byte[] nonce = Convert.FromBase64String(token.Element(wsse + "Nonce")!.Value);
        byte[] input = [.. nonce, .. Encoding.UTF8.GetBytes(created), .. Encoding.UTF8.GetBytes(Password)];
        string digest = Convert.ToBase64String(SHA1.HashData(input));
        var when = DateTime.Parse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        return token.Element(wsse + "Password")?.Value == digest && Math.Abs((when - (DateTime.UtcNow + ClockOffset)).TotalMinutes) < 5;
    }

    private static string Envelope(string body) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <env:Envelope xmlns:env="http://www.w3.org/2003/05/soap-envelope" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:trt="http://www.onvif.org/ver10/media/wsdl" xmlns:tr2="http://www.onvif.org/ver20/media/wsdl" xmlns:tptz="http://www.onvif.org/ver20/ptz/wsdl" xmlns:tt="http://www.onvif.org/ver10/schema"><env:Body>{body}</env:Body></env:Envelope>
        """;

    private static string Fault(string subcode, string reason, string? detail = null) => Envelope($"""
        <env:Fault xmlns:ter="http://www.onvif.org/ver10/error"><env:Code><env:Value>env:Sender</env:Value><env:Subcode><env:Value>{subcode}</env:Value>{(detail is null ? "" : $"<env:Subcode><env:Value>{detail}</env:Value></env:Subcode>")}</env:Subcode></env:Code><env:Reason><env:Text xml:lang="en">{reason}</env:Text></env:Reason></env:Fault>
        """);
}
