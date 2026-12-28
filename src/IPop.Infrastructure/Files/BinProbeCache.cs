namespace IPop.Infrastructure.Files;

/// <summary>
/// Remembers, per user and share, whether the Recycle Bin was proven to work, so the test delete does not run on every
/// conflict. The answer is short-lived: an admin may switch the bin off, and every Replace still checks that the old copy
/// really reached the bin before it writes anything.
/// </summary>
public sealed class BinProbeCache(Func<DateTimeOffset>? now = null)
{
    /// <summary>A proven bin is trusted this long; an unproven answer is retried sooner.</summary>
    public static readonly TimeSpan ConfirmedTtl = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan UnconfirmedTtl = TimeSpan.FromMinutes(1);

    /// <summary>Shared by every request of this API process.</summary>
    public static BinProbeCache Shared { get; } = new();

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<string, (bool Confirmed, DateTimeOffset At)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private static string Key(Guid userId, string server, string share) => $"{userId:N}|{server.Trim().ToLowerInvariant()}|{share.Trim().ToLowerInvariant()}";

    public bool TryGet(Guid userId, string server, string share, out bool confirmed)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(Key(userId, server, share), out var e) && _now() - e.At < (e.Confirmed ? ConfirmedTtl : UnconfirmedTtl))
            {
                confirmed = e.Confirmed;
                return true;
            }
        }
        confirmed = false;
        return false;
    }

    public void Set(Guid userId, string server, string share, bool confirmed)
    {
        lock (_gate)
        {
            if (_entries.Count > 2000) _entries.Clear(); // a few users × a few shares: this is only a runaway guard
            _entries[Key(userId, server, share)] = (confirmed, _now());
        }
    }
}
