using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BrowseDesk.Audio.Cast;
using BrowseDesk.Audio.Sonos;

namespace BrowseDesk.Audio;

/// <summary>
/// BrowseDesk's audio engine, inside BrowseDesk itself: it finds the Google and Sonos speakers, plays streams on them, turns a tab's
/// or an app's sound into a stream, and plays on the outputs of this PC. BrowseDesk talks to it over 127.0.0.1 with a key
/// made for this run; the network only sees the port the speakers fetch their stream from.
/// </summary>
public sealed class AudioEngine
{
    /// <summary>Tried first, so the port is usually the same one; any free port does.</summary>
    private const int PreferredStreamPort = 47813;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly AudioEngineOptions options;
    private readonly Func<ISpeakers> createSpeakers;
    private readonly HttpClient sonosHttp = SonosClient.CreateHttp();
    private WebApplication? app;

    /// <param name="folder">Where it keeps the speakers it found and the stations they play by themselves.</param>
    /// <param name="onlyThisPc">Test runs: nothing listens on the network and no speaker is searched for.</param>
    public AudioEngine(string folder, bool onlyThisPc = false)
    {
        options = new AudioEngineOptions
        {
            ControlPort = FreePort(IPAddress.Loopback),
            Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            StreamHost = onlyThisPc ? "127.0.0.1" : "0.0.0.0",
            LanAddress = onlyThisPc ? "127.0.0.1" : null,
            DirectStreamsPath = Path.Combine(folder, "stations.json"),
        };
        createSpeakers = () => new SpeakerSystems(
            new SpeakerService(new TlsCastConnector(), Path.Combine(folder, "speakers.json"),
                onlyThisPc ? (_, _) => Task.FromResult<IReadOnlyList<Speaker>>([]) : SpeakerDiscovery.DiscoverAsync),
            new SonosSpeakers(new SonosClient(sonosHttp), Path.Combine(folder, "sonos.json"),
                onlyThisPc ? (_, _) => Task.FromResult<IReadOnlyList<string>>([]) : SonosDiscovery.SearchAsync));
    }

    public string Address => $"http://127.0.0.1:{options.ControlPort}";

    public string Key => options.Key;

    /// <summary>Starts it when it isn't running. Never on the caller's thread: that is the window's.</summary>
    public Task StartAsync() => Task.Run(async () =>
    {
        await gate.WaitAsync();
        try
        {
            if (app is not null)
            {
                return;
            }

            var host = IPAddress.Parse(options.StreamHost);
            var starting = AudioApi.Build(options with { StreamPort = FreePort(host, IPAddress.IsLoopback(host) ? 0 : PreferredStreamPort) }, new WindowsAudioSystem(), createSpeakers());
            try
            {
                await starting.StartAsync();
            }
            catch
            {
                await starting.DisposeAsync();
                throw;
            }

            app = starting;
            _ = starting.Services.GetRequiredService<DirectStreamStore>().RestoreAsync();
        }
        finally
        {
            gate.Release();
        }
    });

    /// <summary>Ends the streams it makes itself. A station the speakers play by themselves goes on.</summary>
    public Task StopAsync() => Task.Run(async () =>
    {
        await gate.WaitAsync();
        try
        {
            if (app is { } running)
            {
                app = null;
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await running.StopAsync(limit.Token);
                await running.DisposeAsync();
            }
        }
        finally
        {
            gate.Release();
        }
    });

    private static int FreePort(IPAddress address, int preferred = 0)
    {
        try
        {
            return Probe(preferred);
        }
        catch (SocketException) when (preferred != 0)
        {
            return Probe(0);
        }

        int Probe(int port)
        {
            using var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
            listener.Start();

            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
