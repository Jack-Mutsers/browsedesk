using System.Net;
using System.Xml.Linq;
using BrowseDesk.Audio.Sonos;

namespace BrowseDesk.Audio.Tests;

/// <summary>
/// A simulated Sonos household, answering the real client's HTTP requests: every speaker follows a coordinator (itself when
/// it is on its own), a coordinator that leaves hands its music to the next one, and bare https addresses are refused.
/// </summary>
public sealed class FakeSonos : HttpMessageHandler
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";

    public sealed class Device(string id, string name, string host)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Host { get; set; } = host;
        public string Coordinator { get; set; } = id;
        public string State { get; set; } = "STOPPED";
        public string Uri { get; set; } = "";
        public string SourceMetadata { get; set; } = "";
        public string TrackMetadata { get; set; } = "NOT_IMPLEMENTED";
        public int Volume { get; set; } = 30;
        public bool Muted { get; set; }
        public bool Hidden { get; set; }
        public bool Off { get; set; }
    }

    private readonly Lock gate = new();

    public List<Device> Devices { get; } = [];

    /// <summary>The commands that change something, as "action speaker".</summary>
    public List<string> Commands { get; } = [];

    /// <summary>The speakers can't fetch any stream (a firewall on this PC): a real Move refuses to play then, with error 701.</summary>
    public bool CannotFetch { get; set; }

    /// <summary>The speakers accept a stream and stop right after.</summary>
    public bool StopsAtOnce { get; set; }

    public Device Add(string id, string name, string host, string? follows = null)
    {
        var device = new Device(id, name, host) { Coordinator = follows ?? id };
        Devices.Add(device);

        return device;
    }

    /// <summary>The web address a speaker sounds now, by itself or in its group; null when it is silent.</summary>
    public string? Hears(string id)
    {
        var leader = Leader(Devices.Single(device => device.Id == id));

        return leader.State == "PLAYING" ? SonosUri.ToWeb(leader.Uri) : null;
    }

    public SonosSpeakers Speakers(string store, params string[] hosts) =>
        new(new SonosClient(new HttpClient(this)), store, (_, _) => Task.FromResult<IReadOnlyList<string>>(hosts));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (gate)
        {
            var device = Devices.FirstOrDefault(each => each.Host == request.RequestUri!.Host && !each.Off && request.RequestUri.Port == 1400)
                ?? throw new HttpRequestException("No route to host");
            if (body is null)
            {
                return Ok($"<root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device><modelName>Sonos {device.Name}</modelName></device></root>");
            }

            var command = XElement.Parse(body).Element(Soap + "Body")!.Elements().Single();
            var action = command.Name.LocalName;
            var service = command.Name.NamespaceName.Split(':')[3];
            Assert.Equal($"\"{command.Name.NamespaceName}#{action}\"", request.Headers.GetValues("SOAPACTION").Single());
            Assert.Equal(service == "ZoneGroupTopology" ? "/ZoneGroupTopology/Control" : $"/MediaRenderer/{service}/Control", request.RequestUri!.AbsolutePath);
            if (!action.StartsWith("Get", StringComparison.Ordinal))
            {
                Commands.Add($"{action} {device.Id}");
            }

            var answer = Handle(device, action, name => command.Element(name)?.Value ?? "");

            return answer is int error
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent($"<s:Envelope xmlns:s=\"{Soap}\"><s:Body><s:Fault><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>{error}</errorCode></UPnPError></detail></s:Fault></s:Body></s:Envelope>"),
                }
                : Ok(new XElement(Soap + "Envelope", new XElement(Soap + "Body", new XElement(command.Name + "Response", answer))).ToString());
        }
    }

    private object? Handle(Device device, string action, Func<string, string> argument)
    {
        switch (action)
        {
            case "GetZoneGroupState":
                return new XElement("ZoneGroupState", Topology());
            case "GetVolume":
                return new XElement("CurrentVolume", device.Volume);
            case "SetVolume":
                device.Volume = int.Parse(argument("DesiredVolume"));
                return null;
            case "GetMute":
                return new XElement("CurrentMute", device.Muted ? 1 : 0);
            case "SetMute":
                device.Muted = argument("DesiredMute") == "1";
                return null;
            case "GetTransportInfo":
                return new XElement("CurrentTransportState", device.State);
            case "GetMediaInfo":
                return new object[] { new XElement("CurrentURI", device.Uri), new XElement("CurrentURIMetaData", device.SourceMetadata) };
            case "GetPositionInfo":
                return new object[] { new XElement("TrackURI", device.Uri), new XElement("TrackMetaData", device.TrackMetadata) };
            case "SetAVTransportURI" when argument("CurrentURI") is var uri:
                if (uri.StartsWith("https:", StringComparison.Ordinal))
                {
                    return 714;
                }

                if (uri.StartsWith("x-rincon:", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain(Devices, other => other != device && other.Coordinator == device.Id);
                    (device.Coordinator, device.Uri, device.State) = (uri["x-rincon:".Length..], uri, "STOPPED");
                    return null;
                }

                Assert.Equal(device.Id, device.Coordinator);
                (device.Uri, device.SourceMetadata, device.State) = (uri, argument("CurrentURIMetaData"), "STOPPED");
                return null;
            case "Play":
                Assert.Equal(device.Id, device.Coordinator);
                if (CannotFetch)
                {
                    return 701;
                }

                device.State = StopsAtOnce ? "STOPPED" : "PLAYING";
                return null;
            case "Stop":
                if (device.State == "STOPPED")
                {
                    return 701;
                }

                device.State = "STOPPED";
                return null;
            case "BecomeCoordinatorOfStandaloneGroup":
                var followers = Devices.Where(other => other != device && other.Coordinator == device.Id).ToList();
                if (followers.Count > 0)
                {
                    (followers[0].Uri, followers[0].State, followers[0].SourceMetadata) = (device.Uri, device.State, device.SourceMetadata);
                    followers.ForEach(follower => follower.Coordinator = followers[0].Id);
                }

                (device.Coordinator, device.Uri, device.State) = (device.Id, "", "STOPPED");
                return null;
            default:
                return 401;
        }
    }

    private Device Leader(Device device) => Devices.Single(each => each.Id == device.Coordinator);

    private string Topology() => new XElement("ZoneGroupState", new XElement("ZoneGroups", Devices.Where(device => !device.Off).GroupBy(device => device.Coordinator).Select(group =>
        new XElement("ZoneGroup", new XAttribute("Coordinator", group.Key), new XAttribute("ID", group.Key + ":7"), group.Select(device =>
            new XElement("ZoneGroupMember", new XAttribute("UUID", device.Id), new XAttribute("Location", $"http://{device.Host}:1400/xml/device_description.xml"),
                new XAttribute("ZoneName", device.Name), device.Hidden ? new XAttribute("Invisible", "1") : null)))))).ToString();

    private static HttpResponseMessage Ok(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml) };
}
