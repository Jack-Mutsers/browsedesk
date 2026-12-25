namespace BrowseDesk.Core.Outputs;

/// <summary>The types of output in the Outputs panel's dropdown: each speaker system, and this PC.</summary>
public static class OutputTypes
{
    public const string Google = "google";

    public const string Sonos = "sonos";

    public const string ThisPc = "this-pc";

    private static readonly string[] SpeakerSystems = [Google, Sonos];

    /// <summary>
    /// The types to offer: the speaker systems with a speaker that answers here. When none answers, the systems that are
    /// known, and before the first speaker is found all of them. This PC is always there.
    /// </summary>
    public static IReadOnlyList<string> Shown(IEnumerable<(string System, bool Answers)> speakers)
    {
        var known = speakers.ToList();
        foreach (var candidates in new[] { known.Where(speaker => speaker.Answers), known })
        {
            var systems = SpeakerSystems.Where(system => candidates.Any(speaker => speaker.System == system)).ToList();
            if (systems.Count > 0)
            {
                return [.. systems, ThisPc];
            }
        }

        return [.. SpeakerSystems, ThisPc];
    }

    /// <summary>The user's choice, or the first speaker system that is here when the chosen one is not.</summary>
    public static string Choose(string preferred, IReadOnlyList<string> shown) => shown.Contains(preferred) ? preferred : shown[0];
}
