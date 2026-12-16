namespace IPop.Notifier.Remote;

/// The state of a monitor switch on the user's PC (1.8.4), kept apart from the windows so it can be tested.
/// `Current` is the monitor being shared. A switch has a target and, once made, the new host page that will share it.
/// Only that page sharing commits the switch: an old page that rejoins during the switch window (network drop,
/// sleep) still shares the OLD monitor (1.8.3 committed `monitor = target` on any "joined", review of PR #12).
public sealed class MonitorSwitch
{
    public int Current { get; private set; }
    public int? Target { get; private set; }
    public object? NewPage { get; private set; }
    /// The new page already entered the room (it replaced the old page there): a fallback must rejoin the old page.
    public bool NewPageConnected { get; private set; }
    /// Bumped on every start / commit / failure: delayed callbacks of an earlier switch see they are stale.
    public int Run { get; private set; }
    /// A failure the helper hasn't been told yet, because the old page was rejoining when it happened.
    public int? UntoldFailure { get; private set; }
    public bool Active => Target is not null;

    public enum Outcome { NoSwitch, Committed, NotTheNewPage }

    /// Starts a switch to <paramref name="index"/> (clamped to the monitors there are). Null = nothing to do: one already
    /// runs, or it is the monitor being shared (unless forced, e.g. the displays changed).
    public int? Begin(int index, int count, bool force)
    {
        var next = Math.Clamp(index < 0 ? 0 : index, 0, Math.Max(0, count - 1));
        if (Active || (!force && (count < 2 || next == Current))) return null;
        Target = next;
        NewPage = null;
        NewPageConnected = false;
        Run++;
        return next;
    }

    public bool IsRun(int run) => Active && run == Run;

    public void PageCreated(object page) { if (Active) { NewPage = page; NewPageConnected = false; } }

    public void PageConnected(object page) { if (Active && ReferenceEquals(page, NewPage)) NewPageConnected = true; }

    /// A host page says it is sharing. Commits the switch only when it is the switch's new page.
    public Outcome Shared(object page)
    {
        if (!Active) return Outcome.NoSwitch;
        if (NewPage is null || !ReferenceEquals(page, NewPage)) return Outcome.NotTheNewPage;
        Current = Target!.Value;
        Clear();
        return Outcome.Committed;
    }

    /// The switch failed: the monitor it wanted (for the helper's message). The old monitor stays current.
    /// <paramref name="oldPageRejoins"/>: tell the helper again once the old page is back in the room.
    public int Fail(bool oldPageRejoins)
    {
        var target = Target ?? Current;
        Clear();
        UntoldFailure = oldPageRejoins ? target : null;
        return target;
    }

    /// The old page is sharing again after a fallback: the failure to tell now (once), if any.
    public int? TakeUntoldFailure() { var f = UntoldFailure; UntoldFailure = null; return f; }

    /// A new session, or the displays went away: start from the main monitor.
    public void Reset(int current = 0) { Clear(); Current = current; UntoldFailure = null; }

    /// The displays changed and the shared monitor no longer exists.
    public void Clamp(int count) { if (Current >= count) Current = 0; }

    private void Clear() { Target = null; NewPage = null; NewPageConnected = false; Run++; }
}
