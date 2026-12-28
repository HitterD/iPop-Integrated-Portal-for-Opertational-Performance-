namespace IPop.Notifier.Core;

/// Where the next catch-up starts: kept from the moment the connection drops, because a live notification that arrives
/// while the catch-up still waits moves LastShownAt past the ones that were missed. Pure (compiled into IPop.Tests).
public sealed class CatchUpPoint
{
    private DateTime? missedSince;

    /// The connection dropped. False: still not caught up from an earlier drop, so that point stays.
    public bool Drop(DateTime? lastShownAt)
    {
        if (missedSince is not null) return false;
        missedSince = lastShownAt;
        return true;
    }

    /// Reads everything since the point. A failed read (null: dropped again, or a 5xx / timeout while still connected)
    /// keeps the point for the next catch-up.
    public async Task<(DateTime Since, T? Result)> ReadAsync<T>(DateTime lastShownAt, Func<DateTime, Task<T?>> read) where T : class
    {
        var since = missedSince ?? lastShownAt;
        missedSince = null;
        var result = await read(since);
        if (result is null) missedSince = since;
        return (since, result);
    }
}
