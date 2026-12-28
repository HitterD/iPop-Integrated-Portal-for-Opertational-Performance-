using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

/// When a hub connects again after a drop. A deploy drops every tab of everybody at the same moment, so the waits differ
/// per tab (one draw when the tab opens): without that, all tabs came back, and re-read everything, in the same second.
/// The hubs of one tab share the draw and come back together, so what they re-read can be read once.
///
/// WithAutomaticReconnect gives up after its schedule and raises Closed; without RunAsync the hub
/// stayed dead until a page refresh. It retries StartAsync on a widening backoff while the owner
/// still wants the connection (signed in, not replaced/disposed).
public static class HubRetry
{
    /// 0..1, this tab's place in the spread.
    private static readonly double Tab = Random.Shared.NextDouble();

    /// The chat hub comes back just behind the app hub: then its own re-read of the room list serves both.
    public static readonly TimeSpan BehindAppHub = TimeSpan.FromMilliseconds(500);

    private static TimeSpan Spread(double seconds, double tab) => TimeSpan.FromSeconds(seconds * (0.7 + 0.6 * tab));

    /// Automatic reconnect: at once (one person's network blinked), then 1 to 8 s (a deploy: that first try fails for
    /// everybody), then 2, 10 and 30 s give or take 30%, then null (Closed, RunAsync takes over).
    /// urgent (the calls hub: a ring must not wait) leaves the 1 to 8 s out.
    public static TimeSpan? AutoDelay(long attempt, double tab, bool urgent = false) => (urgent && attempt > 0 ? attempt + 1 : attempt) switch
    {
        0 => TimeSpan.Zero,
        1 => TimeSpan.FromSeconds(1 + 7 * tab),
        2 => Spread(2, tab),
        3 => Spread(10, tab),
        4 => Spread(30, tab),
        _ => null,
    };

    /// 5s, 15s, 30s, then every 60s, give or take 30%.
    public static TimeSpan Delay(int attempt, double tab) => Spread(attempt switch { 0 => 5, 1 => 15, 2 => 30, _ => 60 }, tab);

    public static IRetryPolicy Policy(bool urgent = false, TimeSpan behind = default) => new TabPolicy(urgent, behind);

    private sealed class TabPolicy(bool urgent, TimeSpan behind) : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retry) => AutoDelay(retry.PreviousRetryCount, Tab, urgent) + behind;
    }

    public static async Task RunAsync(HubConnection conn, Func<bool> stillWanted, Action onStarted, TimeSpan behind = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            await Task.Delay(Delay(attempt, Tab) + behind);
            if (!stillWanted()) return;
            if (conn.State != HubConnectionState.Disconnected) return; // someone else restarted it
            try { await conn.StartAsync(); }
            catch { continue; }
            if (stillWanted()) onStarted();
            return;
        }
    }
}
