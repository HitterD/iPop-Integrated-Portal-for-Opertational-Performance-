using IPop.Application.Notifications;

namespace IPop.Notifier.Core;

/// The summary that has not been on screen yet (pop-ups paused, Do Not Disturb, full screen, Busy, no room). There is
/// never more than one: a newer summary joins it, so the person gets one card for everything since the last summary they
/// really saw. Kept in <see cref="LocalState"/>, so it outlives a restart. Pure, no Windows parts (compiled into IPop.Tests).
/// <param name="At">The newest summary in it (server time).</param>
/// <param name="Waited">It could not come out at once, so some of it may have been read since: count again before showing.</param>
public sealed record PendingDigest(DateTime At, int Total, Dictionary<string, int> ByCategory, bool Waited = false)
{
    /// The server counts each notification in one summary only, so the numbers add up.
    public static PendingDigest Join(PendingDigest? waiting, DigestEvent d)
    {
        var by = new Dictionary<string, int>(d.ByCategory ?? []);
        if (waiting is null) return new(d.At, d.Total, by);
        if (waiting.At == d.At) return waiting; // the same one again
        foreach (var (category, count) in waiting.ByCategory) by[category] = by.GetValueOrDefault(category) + count;
        return new(d.At > waiting.At ? d.At : waiting.At, waiting.Total + d.Total, by, Waited: true);
    }

    /// Is a row that came in at <paramref name="at"/> part of it? Later ones belong to the next summary, and earlier ones
    /// were in the last one on screen (<paramref name="shownAt"/>, null = none yet).
    public bool Covers(DateTime at, DateTime? shownAt) => at <= At && (shownAt is not { } shown || at > shown);

    /// Could this later row have been part of it? A conversation has one row, and a new message moves its time forward.
    public bool MayHaveMoved(DateTime at, string? eventType) => at > At && eventType == "chat.message";

    /// The rows of a recount: the <paramref name="covered"/> ones, then as many <paramref name="moved"/> conversations as the
    /// summary had chats that are not found any more. The summary does not say which chats it counted, so a new chat can stand
    /// in for one that was read; the number never exceeds the server's.
    public List<T> Recount<T>(IEnumerable<T> covered, IEnumerable<T> moved, Func<T, string> categoryOf)
    {
        var rows = covered.Take(Total).ToList();
        var missing = ByCategory.GetValueOrDefault(NotificationCategory.Chat) - rows.Count(r => categoryOf(r) == NotificationCategory.Chat);
        rows.AddRange(moved.Take(Math.Clamp(missing, 0, Total - rows.Count)));
        return rows;
    }
}
