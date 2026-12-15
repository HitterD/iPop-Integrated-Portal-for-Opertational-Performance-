using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Per-NAS brake against DSM Auto Block (BIGIS #55). DSM counts failed sign-ins per client IP, and every
/// iPop user signs in from the same node IP. So after <see cref="FailureThreshold"/> refused sign-ins to one
/// NAS within <see cref="Window"/> (from any users), or a single "IP blocked" (407), iPop stops signing in to
/// that NAS for a while and answers "held"/"blocked" without touching it.
/// </summary>
public sealed class NasLoginBrake(TimeProvider? clock = null)
{
    public const int FailureThreshold = 3;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BlockedHoldFor = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset Until, NasFailure Reason)> _holds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Is sign-in to <paramref name="server"/> paused? <paramref name="reason"/> is IpBlocked or Held.</summary>
    public bool IsHeld(string server, out NasFailure reason, out DateTimeOffset until)
    {
        lock (_gate)
        {
            if (_holds.TryGetValue(server, out var h) && h.Until > _time.GetUtcNow())
            {
                (reason, until) = (h.Reason, h.Until);
                return true;
            }
            _holds.Remove(server);
            (reason, until) = (NasFailure.None, default);
            return false;
        }
    }

    /// <summary>Counts a refused sign-in. Network failures do not count: DSM never saw a password.</summary>
    public void RecordFailure(string server, NasFailure failure)
    {
        if (failure is NasFailure.None or NasFailure.Unreachable or NasFailure.Held or NasFailure.NoCredential) return;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (failure == NasFailure.IpBlocked)
            {
                _holds[server] = (now + BlockedHoldFor, NasFailure.IpBlocked);
                return;
            }
            if (!_failures.TryGetValue(server, out var list)) _failures[server] = list = [];
            list.RemoveAll(t => now - t > Window);
            list.Add(now);
            if (list.Count >= FailureThreshold)
            {
                // Keep a stronger IpBlocked hold if one is already running.
                if (!(_holds.TryGetValue(server, out var h) && h.Reason == NasFailure.IpBlocked && h.Until > now))
                    _holds[server] = (now + HoldFor, NasFailure.Held);
                list.Clear();
            }
        }
    }

    /// <summary>Recent refused sign-ins still inside the window (for tests and status).</summary>
    public int RecentFailures(string server)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
            return _failures.TryGetValue(server, out var list) ? list.Count(t => now - t <= Window) : 0;
    }
}
