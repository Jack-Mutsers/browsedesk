using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BrowseDesk.Audio.Sonos;

/// <summary>Finds the addresses of Sonos speakers with an SSDP search on every IPv4 network of this PC.</summary>
public static class SonosDiscovery
{
    private const string Target = "urn:schemas-upnp-org:device:ZonePlayer:1";

    private static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);

    private static readonly byte[] Question = Encoding.ASCII.GetBytes(
        $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: {Target}\r\n\r\n");

    public static async Task<IReadOnlyList<string>> SearchAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        var found = await Task.WhenAll(LocalNetwork.Addresses().Select(address => SearchFromAsync(address, duration, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();

        return [.. found.SelectMany(hosts => hosts).Distinct()];
    }

    /// <summary>Everything that does UPnP may answer a search; only a speaker names itself a ZonePlayer.</summary>
    public static bool IsSpeaker(ReadOnlySpan<byte> answer) => Encoding.ASCII.GetString(answer).Contains("ZonePlayer", StringComparison.OrdinalIgnoreCase);

    private static async Task<IReadOnlyCollection<string>> SearchFromAsync(IPAddress address, TimeSpan duration, CancellationToken cancellationToken)
    {
        var hosts = new HashSet<string>();
        try
        {
            using var client = new UdpClient(new IPEndPoint(address, 0));
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(duration);
            await Task.WhenAll(AskAsync(client, window.Token), ListenAsync(client, hosts, window.Token));
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            // This network can't be searched (a virtual one), or the time is up.
        }

        return hosts;
    }

    /// <summary>Asks three times: Wi-Fi loses multicast easily.</summary>
    private static async Task AskAsync(UdpClient client, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await client.SendAsync(Question, Multicast, cancellationToken);
            await Task.Delay(500, cancellationToken);
        }
    }

    private static async Task ListenAsync(UdpClient client, HashSet<string> hosts, CancellationToken cancellationToken)
    {
        while (true)
        {
            var answer = await client.ReceiveAsync(cancellationToken);
            if (IsSpeaker(answer.Buffer))
            {
                hosts.Add(answer.RemoteEndPoint.Address.ToString());
            }
        }
    }
}
