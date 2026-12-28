using IPop.Application.Files;
using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Files;

/// <summary>Settings for <see cref="NasLoginBrake"/>: config section <c>Files:NasBrake</c>.</summary>
public sealed class NasBrakeOptions
{
    /// <summary>
    /// Refused sign-ins (stored and typed-in together, all users) allowed per NAS within
    /// <see cref="NasLoginBrake.Window"/> before iPop pauses. Default 6: below DSM's default Auto Block
    /// (10 failed attempts in 5 minutes), so iPop stops before the NAS blocks its address.
    /// </summary>
    public int MaxFailures { get; init; } = 6;
    /// <summary>Optional per-site override (<c>Files:NasBrake:Sites:spj = 4</c>).</summary>
    public IReadOnlyDictionary<string, int> Sites { get; init; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    public const int Floor = 2;

    /// <summary>
    /// Refused sign-ins of the last <see cref="NasLoginBrake.Window"/> plus sign-ins the NAS has not answered yet stay
    /// at or below this: 9 by default, one below DSM's 10. Always above <see cref="MaxFor"/>, so there is room for
    /// new sign-ins until the brake holds.
    /// </summary>
    public int CeilingFor(string server) => MaxFor(server) + 3;

    public int MaxFor(string server) =>
        Math.Max(Floor, Sites.TryGetValue(server, out var site) ? site : MaxFailures);

    public static NasBrakeOptions From(IConfiguration cfg)
    {
        var section = cfg.GetSection("Files:NasBrake");
        var sites = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in section.GetSection("Sites").GetChildren())
            if (int.TryParse(s.Value, out var n)) sites[s.Key] = n;
        return new NasBrakeOptions
        {
            MaxFailures = int.TryParse(section["MaxFailures"], out var max) ? max : 6,
            Sites = sites,
        };
    }
}

/// <summary>
/// Per-NAS brake against DSM Auto Block (BIGIS #55). DSM counts failed sign-ins per client IP, and every
/// iPop user signs in from the same node IP. The brake pauses sign-ins to one NAS (answering "held"/"blocked"
/// without touching it) when:
/// <list type="bullet">
/// <item>a single "IP blocked" (407) arrives: the NAS already blocks iPop;</item>
/// <item>refused sign-ins (stored logins and typed-in passwords counted together) reach
/// <see cref="NasBrakeOptions.MaxFailures"/> within <see cref="Window"/>, from at least
/// <see cref="MinActors"/> different users. One user alone never trips it: their typos are capped by the
/// per-user rate limit and their stored-login refusals by the per-user negative cache.</item>
/// </list>
/// One user who alone reaches the ceiling is paused on that NAS (<see cref="IsActorHeld"/>) for
/// <see cref="HoldFor"/>; other users are not affected.
/// Keys are per NAS and per kind: the service account uses its own key, so user failures on "ict" never stop
/// chat attachments.
/// </summary>
public sealed partial class NasLoginBrake(TimeProvider? clock = null, NasBrakeOptions? options = null)
{
    public const int MinActors = 2;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan BlockedHoldFor = TimeSpan.FromMinutes(30);

    public NasBrakeOptions Options { get; } = options ?? new NasBrakeOptions();
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<(DateTimeOffset At, string Actor)>> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset Until, NasFailure Reason)> _holds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Key, string Actor), DateTimeOffset> _actorHolds = new();

    /// <summary>The brake key: user sign-ins use the server id, the service account its own key.</summary>
    public static string KeyFor(string server, bool service) => service ? "service:" + server : server;

    private static string ServerOf(string key) => key.StartsWith("service:", StringComparison.Ordinal) ? key[8..] : key;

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

    /// <summary>Is this one user (or the service account) paused on <paramref name="key"/>?</summary>
    public bool IsActorHeld(string key, string actor)
    {
        lock (_gate)
        {
            if (_actorHolds.TryGetValue((key.ToLowerInvariant(), actor), out var until) && until > _time.GetUtcNow()) return true;
            _actorHolds.Remove((key.ToLowerInvariant(), actor));
            return false;
        }
    }

    /// <summary>
    /// Counts a refused sign-in by <paramref name="actor"/> (a user id, or "service"). Stored and typed-in
    /// refusals count alike; network failures don't count, since DSM never saw a password.
    /// </summary>
    public void RecordFailure(string key, NasFailure failure, string actor)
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
            if (!_failures.TryGetValue(key, out var list)) _failures[key] = list = [];
            list.RemoveAll(f => now - f.At > Window);
            list.Add((now, actor));
            var max = Options.MaxFor(ServerOf(key));
            // One user alone reaching the ceiling (typos across a rate-limit window boundary plus stored
            // refusals) pauses only that user on this NAS.
            if (list.Count(f => f.Actor == actor) >= max)
            {
                _actorHolds[(key.ToLowerInvariant(), actor)] = now + HoldFor;
                list.RemoveAll(f => f.Actor == actor);
                return;
            }
            if (list.Count >= max && list.Select(f => f.Actor).Distinct().Count() >= MinActors)
            {
                // Keep a stronger IpBlocked hold if one is already running.
                if (!(_holds.TryGetValue(key, out var h) && h.Reason == NasFailure.IpBlocked && h.Until > now))
                    _holds[key] = (now + HoldFor, NasFailure.Held);
                list.Clear();
            }
        }
    }

    /// <summary>Counted refusals still inside the window (for tests and status).</summary>
    public int RecentFailures(string key)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
            return _failures.TryGetValue(key, out var list) ? list.Count(f => now - f.At <= Window) : 0;
    }
}
