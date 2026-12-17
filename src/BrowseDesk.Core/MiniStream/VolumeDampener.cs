namespace BrowseDesk.Core.MiniStream;

/// <summary>
/// "Dempen": a speaker goes to 15% at once (someone calls, something to discuss) and later back to the volume it had.
/// The volumes to go back to are in <paramref name="before"/>, which the settings keep, so a restart of BrowseDesk in
/// between doesn't lose them.
/// </summary>
/// <param name="before">By speaker id: the volume (0 to 1) it had.</param>
/// <param name="volumeOf">Asks the speaker its volume now.</param>
/// <param name="setVolume">Sets a speaker's volume.</param>
/// <param name="save">Saves <paramref name="before"/>.</param>
public sealed class VolumeDampener(IDictionary<string, double> before, Func<string, Task<double>> volumeOf, Func<string, double, Task> setVolume, Action save)
{
    public const double Level = 0.15;

    private readonly HashSet<string> busy = [];

    public bool IsDampened(string speaker) => before.ContainsKey(speaker);

    /// <summary>Dempen for all switches on as long as one speaker is not dampened yet, and only then off again.</summary>
    public bool AllDampened(IReadOnlyCollection<string> speakers) => speakers.Count > 0 && speakers.All(IsDampened);

    /// <summary>Turns a speaker down, or back to how it was. A second click while the first still runs does nothing.</summary>
    public async Task SetAsync(string speaker, bool dampened)
    {
        if (IsDampened(speaker) == dampened || !busy.Add(speaker))
        {
            return;
        }

        try
        {
            if (dampened)
            {
                await DampenAsync(speaker);
            }
            else
            {
                // Forgotten only once the speaker has its volume back: when it can't be reached, it can be tried again.
                await setVolume(speaker, before[speaker]);
                Forget(speaker);
            }
        }
        finally
        {
            busy.Remove(speaker);
        }
    }

    /// <summary>The user chose another volume for the speaker: that one stays, there is nothing to go back to.</summary>
    public void Forget(string speaker)
    {
        if (before.Remove(speaker))
        {
            save();
        }
    }

    private async Task DampenAsync(string speaker)
    {
        var volume = await volumeOf(speaker);
        before[speaker] = volume;
        save();

        // Dempen never makes a speaker louder.
        if (volume <= Level)
        {
            return;
        }

        try
        {
            await setVolume(speaker, Level);
        }
        catch
        {
            Forget(speaker);
            throw;
        }
    }
}
