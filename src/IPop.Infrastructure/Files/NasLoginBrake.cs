using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Per-NAS brake against DSM Auto Block (BIGIS #55). DSM counts failed sign-ins per client IP, and every
/// iPop user signs in from the same node IP. The brake pauses sign-ins to one NAS (answering "held"/"blocked"
/// without touching it) when:
/// <list type="bullet">
/// <item>a single "IP blocked" (407) arrives: the NAS already blocks iPop;</item>
/// <item><see cref="DistinctActorThreshold"/> different users (or the service account) had a stored or
/// non-password sign-in refused within <see cref="Window"/>: one user alone can never trip it;</item>
/// <item><see cref="InteractiveBadPasswordThreshold"/> typed-in wrong passwords arrived within the window.
/// Typos are capped per user by the rate limiter (5 per 10 min), so only many users together reach it.</item>
/// </list>
/// Keys are per NAS and per kind: the service account uses its own key, so user failures on "ict" never stop
/// chat attachments.
/// </summary>
public sealed class NasLoginBrake(TimeProvider? clock = null)
{
    public const int DistinctActorThreshold = 3;
    public const int InteractiveBadPasswordThreshold = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BlockedHoldFor = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<(DateTimeOffset At, string Actor)>> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTimeOffset>> _typos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset Until, NasFailure Reason)> _holds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The brake key: user sign-ins use the server id, the service account its own key.</summary>
    public static string KeyFor(string server, bool service) => service ? "service:" + server : server;

    /// <summary>Is sign-in on <paramref name="key"/> paused? <paramref name="reason"/> is IpBlocked or Held.</summary>
    public bool IsHeld(string key, out NasFailure reason, out DateTimeOffset until)
    {
        lock (_gate)
        {
            if (_holds.TryGetValue(key, out var h) && h.Until > _time.GetUtcNow())
            {
                (reason, until) = (h.Reason, h.Until);
                return true;
            }
            _holds.Remove(key);
            (reason, until) = (NasFailure.None, default);
            return false;
        }
    }

    /// <summary>
    /// Counts a refused sign-in by <paramref name="actor"/> (a user id, or "service"). Network failures do not
    /// count: DSM never saw a password.
    /// </summary>
    public void RecordFailure(string key, NasFailure failure, string actor, bool interactive)
    {
        if (failure is NasFailure.None or NasFailure.Unreachable or NasFailure.Held or NasFailure.NoCredential) return;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (failure == NasFailure.IpBlocked)
            {
                _holds[key] = (now + BlockedHoldFor, NasFailure.IpBlocked);
                return;
            }
            if (interactive && failure == NasFailure.BadCredentials)
            {
                if (!_typos.TryGetValue(key, out var typos)) _typos[key] = typos = [];
                typos.RemoveAll(t => now - t > Window);
                typos.Add(now);
                if (typos.Count >= InteractiveBadPasswordThreshold) { Hold(key, now); typos.Clear(); }
                return;
            }
            if (!_failures.TryGetValue(key, out var list)) _failures[key] = list = [];
            list.RemoveAll(f => now - f.At > Window);
            list.Add((now, actor));
            if (list.Select(f => f.Actor).Distinct().Count() >= DistinctActorThreshold) { Hold(key, now); list.Clear(); }
        }
    }

    private void Hold(string key, DateTimeOffset now)
    {
        // Keep a stronger IpBlocked hold if one is already running.
        if (!(_holds.TryGetValue(key, out var h) && h.Reason == NasFailure.IpBlocked && h.Until > now))
            _holds[key] = (now + HoldFor, NasFailure.Held);
    }

    /// <summary>Recent counted (non-typo) refusals still inside the window (for tests and status).</summary>
    public int RecentFailures(string key)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
            return _failures.TryGetValue(key, out var list) ? list.Count(f => now - f.At <= Window) : 0;
    }
}
