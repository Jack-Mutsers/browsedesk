namespace BrowseDesk.Core.MiniStream;

/// <summary>
/// Which speakers a stream controls. A speaker that is unticked while it plays is released: it keeps playing what it
/// plays, and stopping, pausing or a new station only reach the speakers that are still ticked.
/// </summary>
public sealed class SpeakerHandover
{
    private readonly List<string> controlled = [];
    private readonly HashSet<string> released = [];

    /// <summary>The ticked speakers this stream plays on (and starts again on a new station).</summary>
    public IReadOnlyList<string> Controlled => controlled;

    /// <summary>Speakers still playing this stream that it no longer controls.</summary>
    public IReadOnlyCollection<string> Released => released;

    public void Add(IEnumerable<string> speakerIds)
    {
        foreach (var id in speakerIds)
        {
            released.Remove(id);
            if (!controlled.Contains(id))
            {
                controlled.Add(id);
            }
        }
    }

    /// <summary>The speaker was stopped or taken by another stream: it is no longer ours at all.</summary>
    public void Forget(string speakerId)
    {
        controlled.Remove(speakerId);
        released.Remove(speakerId);
    }

    /// <summary>Unticked while playing: it plays on, on its own.</summary>
    public void Release(string speakerId)
    {
        if (controlled.Remove(speakerId))
        {
            released.Add(speakerId);
        }
    }

    /// <summary>
    /// How to stop the current stream: the whole stream when no released speaker still plays it, otherwise only the
    /// controlled speakers (the stream lives on for the released ones). Released speakers stay with that old stream, so
    /// they are let go of here.
    /// </summary>
    public StopPlan PlanStop()
    {
        var plan = released.Count == 0 ? new StopPlan(true, []) : new StopPlan(false, [.. controlled]);
        released.Clear();

        return plan;
    }
}

/// <param name="WholeStream">Stop the stream (with every speaker on it).</param>
/// <param name="Speakers">Otherwise: stop these speakers one by one.</param>
public sealed record StopPlan(bool WholeStream, IReadOnlyList<string> Speakers);
