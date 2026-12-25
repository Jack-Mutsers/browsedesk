using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BrowseDesk.Audio;

/// <summary>Where the audio engine listens. <see cref="AudioEngine"/> picks the ports; tests set their own.</summary>
public sealed record AudioEngineOptions
{
    /// <summary>The control API, on 127.0.0.1 only.</summary>
    public int ControlPort { get; init; }

    /// <summary>The streams the speakers fetch.</summary>
    public int StreamPort { get; init; }

    /// <summary>Every control request carries this value; only this BrowseDesk knows it.</summary>
    public string Key { get; init; } = "1";

    /// <summary>Address the stream port listens on: all interfaces by default, so speakers on the LAN can fetch it.</summary>
    public string StreamHost { get; init; } = "0.0.0.0";

    /// <summary>Address put in stream URLs; detected from the network interface with the default gateway.</summary>
    public string? LanAddress { get; init; }

    /// <summary>File with the stations speakers play by themselves (see <see cref="DirectStreamStore"/>); null: not kept.</summary>
    public string? DirectStreamsPath { get; init; }

    /// <summary>After this many bytes of sound a WAV stream (<see cref="WavStream"/>) ends and is started again.</summary>
    public uint WavLength { get; init; } = WavStream.LongestLength;

    public string StreamBaseUrl() => $"http://{LanAddress ?? DetectLanAddress()}:{StreamPort}";

    private static string DetectLanAddress()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(nic => nic.GetIPProperties())
            .Where(ip => ip.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any)))
            .SelectMany(ip => ip.UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip));

        return address?.ToString() ?? "127.0.0.1";
    }
}
