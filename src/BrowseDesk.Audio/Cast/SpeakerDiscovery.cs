using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace BrowseDesk.Audio.Cast;

/// <summary>A Cast speaker or speaker group on the local network.</summary>
public sealed record Speaker(string Id, string Name, string Model, string Host, int Port)
{
    /// <summary>A group made in the Google Home app: it plays on its members, in sync.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGroup => Model == "Google Cast Group";
}

/// <summary>
/// Finds Cast speakers with an mDNS query for _googlecast._tcp.local, sent from a random port on every IPv4
/// interface, so the speakers answer straight back to that port.
/// </summary>
public static class SpeakerDiscovery
{
    public const string Service = "_googlecast._tcp.local";

    public static async Task<IReadOnlyList<Speaker>> DiscoverAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        var clients = new List<UdpClient>();
        foreach (var address in InterfaceAddresses())
        {
            try
            {
                var client = new UdpClient(new IPEndPoint(address, 0));
                client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                clients.Add(client);
            }
            catch (SocketException)
            {
            }
        }

        if (clients.Count == 0)
        {
            throw new CastException("No network connection is available to search for speakers.");
        }

        var query = Query();
        var speakers = new Dictionary<string, Speaker>();
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(duration);

        try
        {
            await Task.WhenAll(clients.Select(async client =>
            {
                await client.SendAsync(query, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), window.Token);
                while (!window.IsCancellationRequested)
                {
                    var result = await client.ReceiveAsync(window.Token);
                    foreach (var speaker in ParseResponse(result.Buffer, result.RemoteEndPoint.Address.ToString()))
                    {
                        lock (speakers)
                        {
                            speakers[speaker.Id] = speaker;
                        }
                    }
                }
            }));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            clients.ForEach(client => client.Dispose());
        }

        return [.. speakers.Values.OrderBy(speaker => speaker.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static byte[] Query()
    {
        using var packet = new MemoryStream();
        packet.Write([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (var label in Service.Split('.'))
        {
            packet.WriteByte((byte)label.Length);
            packet.Write(Encoding.ASCII.GetBytes(label));
        }

        packet.Write([0, 0, 12, 0, 1]);

        return packet.ToArray();
    }

    /// <summary>Reads the Cast speakers from one mDNS response.</summary>
    public static IReadOnlyList<Speaker> ParseResponse(byte[] packet, string sender)
    {
        if (packet.Length < 12)
        {
            return [];
        }

        var questions = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4));
        var records = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6)) + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(8)) + BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(10));
        var offset = 12;
        var instances = new Dictionary<string, (Dictionary<string, string>? Txt, int? Port, string? Target)>();
        var addresses = new Dictionary<string, string>();

        try
        {
            for (var i = 0; i < questions; i++)
            {
                ReadName(packet, ref offset);
                offset += 4;
            }

            for (var i = 0; i < records; i++)
            {
                var name = ReadName(packet, ref offset).ToLowerInvariant();
                if (offset + 10 > packet.Length)
                {
                    break;
                }

                var type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
                var length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 8));
                var data = offset + 10;
                offset = data + length;
                if (offset > packet.Length)
                {
                    break;
                }

                switch (type)
                {
                    case 12:
                        var instance = ReadName(packet, ref data).ToLowerInvariant();
                        instances.TryAdd(instance, (null, null, null));
                        break;
                    case 33:
                        var port = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(data + 4));
                        data += 6;
                        var target = ReadName(packet, ref data).ToLowerInvariant();
                        instances[name] = (instances.GetValueOrDefault(name).Txt, port, target);
                        break;
                    case 16:
                        instances[name] = (ReadTxt(packet.AsSpan(data, length)), instances.GetValueOrDefault(name).Port, instances.GetValueOrDefault(name).Target);
                        break;
                    case 1 when length == 4:
                        addresses[name] = new IPAddress(packet.AsSpan(data, 4)).ToString();
                        break;
                }
            }
        }
        catch (CastException)
        {
            return [];
        }

        return [.. instances
            .Where(instance => instance.Key.EndsWith("." + Service, StringComparison.Ordinal) && instance.Value.Txt?.ContainsKey("id") == true)
            .Select(instance => new Speaker(
                instance.Value.Txt!["id"],
                instance.Value.Txt.GetValueOrDefault("fn") ?? instance.Key.Split('.')[0],
                instance.Value.Txt.GetValueOrDefault("md") ?? string.Empty,
                addresses.GetValueOrDefault(instance.Value.Target ?? string.Empty) ?? sender,
                instance.Value.Port ?? 8009))];
    }

    private static IEnumerable<IPAddress> InterfaceAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
        .Select(unicast => unicast.Address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
        .Distinct();

    private static string ReadName(byte[] packet, ref int offset)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;

        for (var hops = 0; hops < 64; hops++)
        {
            if (position >= packet.Length)
            {
                throw new CastException("Malformed mDNS response.");
            }

            int length = packet[position];
            if (length == 0)
            {
                if (!jumped)
                {
                    offset = position + 1;
                }

                return string.Join('.', labels);
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length)
                {
                    throw new CastException("Malformed mDNS response.");
                }

                if (!jumped)
                {
                    offset = position + 2;
                }

                position = ((length & 0x3F) << 8) | packet[position + 1];
                jumped = true;
                continue;
            }

            if (position + 1 + length > packet.Length)
            {
                throw new CastException("Malformed mDNS response.");
            }

            labels.Add(Encoding.UTF8.GetString(packet, position + 1, length));
            position += 1 + length;
        }

        throw new CastException("Malformed mDNS response.");
    }

    private static Dictionary<string, string> ReadTxt(ReadOnlySpan<byte> data)
    {
        var values = new Dictionary<string, string>();
        var offset = 0;
        while (offset < data.Length)
        {
            int length = data[offset];
            if (offset + 1 + length > data.Length)
            {
                break;
            }

            var entry = Encoding.UTF8.GetString(data.Slice(offset + 1, length));
            offset += 1 + length;
            var split = entry.IndexOf('=');
            if (split > 0)
            {
                values[entry[..split].ToLowerInvariant()] = entry[(split + 1)..];
            }
        }

        return values;
    }
}
