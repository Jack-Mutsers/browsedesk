
namespace BrowseDesk.Audio.Tests;

public class ProcessTreeTests
{
    private static readonly Dictionary<int, ProcessTree.Entry> Processes = new()
    {
        [1] = new(1, 0, "explorer.exe"),
        [10] = new(10, 1, "firefox.exe"),
        [11] = new(11, 10, "firefox.exe"),
        [12] = new(12, 11, "FIREFOX.EXE"),
        [20] = new(20, 1, "Spotify.exe"),
        [30] = new(30, 31, "loop.exe"),
        [31] = new(31, 30, "loop.exe"),
    };

    [Theory]
    [InlineData(12, 10)]
    [InlineData(11, 10)]
    [InlineData(10, 10)]
    [InlineData(20, 20)]
    [InlineData(99, 99)]
    public void FindsTheTopmostProcessOfTheSameApp(int processId, int root) =>
        Assert.Equal(root, ProcessTree.RootOf(processId, Processes));

    [Fact]
    public void SurvivesParentCycles() =>
        Assert.Contains(ProcessTree.RootOf(30, Processes), new[] { 30, 31 });
}

public class AppOutputRoutingTests
{
    [Fact]
    public void ConvertsEndpointIdsToDevicePathsAndBack()
    {
        const string endpoint = "{0.0.0.00000000}.{5c1b8e8a-3c1d-4f3e-9a9e-2a7d9c1b2e3f}";
        var path = AppOutputRouting.ToDevicePath(endpoint);

        Assert.Equal(@"\\?\SWD#MMDEVAPI#" + endpoint + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}", path);
        Assert.Equal(endpoint, AppOutputRouting.FromDevicePath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"\\?\SWD#OTHER#x")]
    public void IgnoresOtherPaths(string? path) => Assert.Null(AppOutputRouting.FromDevicePath(path));
}

public class BluetoothAudioTests
{
    [Theory]
    [InlineData(@"{2}.\\?\bthenum#{0000110b-0000-1000-8000-00805f9b34fb}_vid&0001_pid&0001#9&1a2b#{6994ad04}\aec2", true)]
    [InlineData(@"{2}.\\?\BTHHFENUM#BthHFPAudio#8&2c1#{6994ad04}\aec2", true)]
    [InlineData(@"{2}.\\?\hdaudio#func_01&ven_10ec&dev_0257#4&1c3#{6994ad04}\speakers", false)]
    public void RecognisesBluetoothFilters(string filterId, bool isBluetooth) =>
        Assert.Equal(isBluetooth, BluetoothAudio.IsBluetoothFilter(filterId));
}

public class StreamHubTests
{
    [Fact]
    public async Task SendsCapturedAudioToEveryListener()
    {
        var audio = new FakeAudioSystem();
        var hub = new StreamHub(audio);
        var stream = hub.Start(100, "Firefox");
        var (first, leaveFirst) = stream.Listen();
        var (second, _) = stream.Listen();

        await audio.Capture.Writer.WriteAsync([1, 2, 3]);

        Assert.Equal(new byte[] { 1, 2, 3 }, await first.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new byte[] { 1, 2, 3 }, await second.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        leaveFirst();
        Assert.Equal(1, stream.Listeners);
    }

    [Fact]
    public void ReusesTheRunningStreamOfAnApp()
    {
        var hub = new StreamHub(new FakeAudioSystem());

        var stream = hub.Start(100, "Firefox");

        Assert.Same(stream, hub.Start(100, "Firefox"));
        Assert.Same(stream, hub.FindByToken(stream.Token));
        Assert.Null(hub.FindByToken("wrong"));
        Assert.Matches("^[0-9a-f]{32}$", stream.Token);
    }

    [Fact]
    public async Task StoppingEndsTheListeners()
    {
        var hub = new StreamHub(new FakeAudioSystem());
        var stream = hub.Start(100, "Firefox");
        var (reader, _) = stream.Listen();

        Assert.True(hub.Stop(stream.Id));

        await reader.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(hub.Streams);
        Assert.False(hub.Stop(stream.Id));
    }

    [Fact]
    public async Task ForgetsAStreamWhoseCaptureEnded()
    {
        var audio = new FakeAudioSystem();
        var hub = new StreamHub(audio);
        var stream = hub.Start(100, "Firefox");
        var (reader, _) = stream.Listen();

        audio.Capture.Writer.Complete();

        await reader.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(hub.Streams);
    }
}
