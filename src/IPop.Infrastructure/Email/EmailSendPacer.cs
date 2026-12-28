namespace IPop.Infrastructure.Email;

/// Shared by every outbox loop of one process: hands out send slots at most MaxPerMinute apart, so more
/// concurrency can overlap slow sends without exceeding the configured rate.
public sealed class EmailSendPacer(int maxPerMinute)
{
    private readonly long _gapTicks = TimeSpan.TicksPerMinute / Math.Max(1, maxPerMinute);
    private readonly Lock _gate = new();
    private long _next;

    public async Task WaitTurnAsync(CancellationToken ct)
    {
        long slot;
        lock (_gate)
        {
            slot = Math.Max(DateTime.UtcNow.Ticks, _next);
            _next = slot + _gapTicks;
        }
        var wait = slot - DateTime.UtcNow.Ticks;
        if (wait > 0) await Task.Delay(TimeSpan.FromTicks(wait), ct);
    }
}
