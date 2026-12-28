using IPop.Infrastructure.Calendar;

namespace IPop.Api.Presence;

/// Presence "leave" (#206 part 2) glue: who is on leave now (one cached read for everyone), and a filter that refreshes it
/// the moment a calendar event or an event type is saved, changed or removed.
public static class LeavePresence
{
    /// On leave for presence = <see cref="LeaveStatus.ShowsOnLeave"/>; BackOn only then (never for a hidden-label type).
    public static (bool OnLeave, DateOnly? BackOn) For(this IReadOnlyDictionary<Guid, LeaveStatus> everyone, Guid userId) =>
        everyone.TryGetValue(userId, out var s) && s.ShowsOnLeave ? (true, s.BackOn) : (false, null);

    public static async Task<IReadOnlyDictionary<Guid, LeaveStatus>> EveryoneAsync(ICalendarLeaveService? leave, CancellationToken ct) =>
        leave is null ? new Dictionary<Guid, LeaveStatus>() : await leave.GetEveryoneOnLeaveAsync(ct);

    /// After any write (not GET) on the group: drop cached leave answers and wake the presence sweep, which recomputes and
    /// broadcasts presenceChanged for whoever started or stopped being on leave.
    public static TBuilder RefreshesLeavePresence<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            AfterWrite(ctx.HttpContext);
            return result;
        });

    public static void AfterWrite(HttpContext http)
    {
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) return;
        http.RequestServices.GetService<ICalendarLeaveService>()?.Invalidate();
        http.RequestServices.GetService<PresenceSweepSignal>()?.Kick();
    }
}

/// Wakes <see cref="PresenceSweepWorker"/> before its interval ends (a leave change should show now, not in 30 s).
public sealed class PresenceSweepSignal
{
    private readonly SemaphoreSlim signal = new(0, 1);

    public void Kick()
    {
        try { signal.Release(); } catch (SemaphoreFullException) { }
    }

    /// True when kicked, false when the interval passed.
    public Task<bool> WaitAsync(TimeSpan interval, CancellationToken ct) => signal.WaitAsync(interval, ct);
}
