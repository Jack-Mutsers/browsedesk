using System.Diagnostics;
using System.Runtime.CompilerServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BrowseDesk.Audio;

/// <summary>The real Windows audio stack: audio sessions, playback devices, per-process loopback capture.</summary>
public sealed class WindowsAudioSystem : IAudioSystem
{
    /// <summary>The format the speakers get: CD quality stereo.</summary>
    public static readonly WaveFormat CaptureFormat = new(44100, 16, 2);

    public IReadOnlyList<AudioApp> Apps()
    {
        var processes = ProcessTree.Snapshot();
        var apps = new Dictionary<int, (bool Playing, string Exe)>();
        using var enumerator = new MMDeviceEnumerator();

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;

                for (var i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    var processId = (int)session.GetProcessID;
                    if (processId == 0 || session.IsSystemSoundsSession || processId == Environment.ProcessId)
                    {
                        continue;
                    }

                    var root = ProcessTree.RootOf(processId, processes);
                    var playing = session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                    var exe = processes.TryGetValue(root, out var entry) ? entry.ExeName : string.Empty;
                    apps[root] = (apps.TryGetValue(root, out var known) && known.Playing) || playing ? (true, exe) : (false, exe);
                }
            }
        }

        return [.. apps
            .Select(app => new AudioApp(app.Key, ProcessTree.DisplayName(app.Key), WindowTitle(app.Key), app.Value.Playing, AppOutputRouting.Get(app.Key)))
            .OrderByDescending(app => app.Playing)
            .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public IReadOnlyList<AudioOutput> Outputs()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }

        var outputs = new List<AudioOutput>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active | DeviceState.Unplugged))
        {
            using (device)
            {
                var bluetooth = BluetoothAudio.IsBluetooth(device.ID);

                // Disconnected wired outputs are of no use; disconnected Bluetooth speakers can be reconnected.
                if (device.State == DeviceState.Active || bluetooth)
                {
                    outputs.Add(new AudioOutput(device.ID, device.FriendlyName, bluetooth, device.State == DeviceState.Active, device.ID == defaultId));
                }
            }
        }

        return [.. outputs.OrderBy(output => output.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public void RouteApp(int processId, string? outputId)
    {
        var processes = ProcessTree.Snapshot();
        var root = ProcessTree.RootOf(processId, processes);
        var exe = processes.TryGetValue(root, out var entry) ? entry.ExeName : null;

        // Windows keeps the choice per app, but applies it per process: set it on every process of the app.
        foreach (var process in processes.Values.Where(process => process.ProcessId == root
            || (exe is not null && string.Equals(process.ExeName, exe, StringComparison.OrdinalIgnoreCase) && ProcessTree.RootOf(process.ProcessId, processes) == root)))
        {
            AppOutputRouting.Set(process.ProcessId, outputId);
        }
    }

    public void ConnectBluetooth(string outputId) => BluetoothAudio.Reconnect(outputId);

    public async IAsyncEnumerable<byte[]> CaptureMp3(int processId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var encoder = new LiveMp3Encoder(CaptureFormat);

        await using var recorder = await new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .WithFormat(CaptureFormat)
            .BuildAsync();

        recorder.DataAvailable += (buffer, _, _, _) => encoder.Write(buffer);
        recorder.RecordingStopped += (_, _) => encoder.Complete();
        recorder.StartRecording();

        using var registration = cancellationToken.Register(encoder.Complete);

        await foreach (var chunk in encoder.Output.ReadAllAsync(CancellationToken.None))
        {
            yield return chunk;
        }

        recorder.StopRecording();
        cancellationToken.ThrowIfCancellationRequested();
    }

    public IAudioPlayer Play(string outputId, WaveFormat format) => new WasapiPlayer(outputId, format);

    /// <summary>Plays a live PCM stream on one device. Up to two seconds are buffered; a slow device drops the oldest.</summary>
    private sealed class WasapiPlayer : IAudioPlayer
    {
        private readonly MMDevice device;
        private readonly WasapiOut output;
        private readonly BufferedWaveProvider buffer;

        public WasapiPlayer(string outputId, WaveFormat format)
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(outputId);
            if (device.State != DeviceState.Active)
            {
                device.Dispose();
                throw new InvalidOperationException($"{device.FriendlyName} is not connected.");
            }

            buffer = new BufferedWaveProvider(format, TimeSpan.FromSeconds(2)) { DiscardOnBufferOverflow = true, ReadFully = true };
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 120);
            output.Init(buffer);
            output.Play();
        }

        public void Write(ReadOnlySpan<byte> pcm) => buffer.AddSamples(pcm.ToArray(), 0, pcm.Length);

        public void Dispose()
        {
            output.Stop();
            output.Dispose();
            device.Dispose();
        }
    }

    private static string WindowTitle(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.MainWindowTitle;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}
