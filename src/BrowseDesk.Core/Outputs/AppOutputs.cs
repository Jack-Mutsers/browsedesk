namespace BrowseDesk.Core.Outputs;

/// <summary>The apps on BrowseDesk's left side; each has its own outputs.</summary>
public static class AudioApps
{
    public const string Web = "web";

    public const string Radio = "radio";

    public const string Spotify = "spotify";

    public static readonly IReadOnlyList<string> All = [Web, Radio, Spotify];
}

/// <summary>Where an app plays on this PC, besides the network speakers.</summary>
public static class LocalTarget
{
    /// <summary>Silent here while the network speakers play it (and here when they don't).</summary>
    public const string Silent = "silent";

    /// <summary>The Windows default output: this PC's speakers or headphones.</summary>
    public const string ThisPc = "this-pc";

    /// <summary>Any other value is the id of a Windows output, a Bluetooth speaker or headphones.</summary>
    public static bool IsDevice(string? target) => target is not null && target != Silent && target != ThisPc;
}

/// <summary>One app's outputs: the network speakers it streams to and where it plays on this PC.</summary>
public sealed class AppOutputs
{
    /// <summary>The network speakers ticked for this app.</summary>
    public List<string> Speakers { get; set; } = [];

    /// <summary>See <see cref="LocalTarget"/>.</summary>
    public string Local { get; set; } = LocalTarget.ThisPc;

    /// <summary>A copy (a new tab starts with a copy of the last used outputs).</summary>
    public AppOutputs Copy() => new() { Speakers = [.. Speakers], Local = Local };
}
