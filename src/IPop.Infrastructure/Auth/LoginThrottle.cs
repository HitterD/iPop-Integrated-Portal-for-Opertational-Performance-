namespace IPop.Infrastructure.Auth;

/// Failed sign-ins per client address. The per-account lockout (5 tries) cannot see one address spraying a single
/// password over many accounts; this counts across accounts. Memory is bounded: expired or oldest entries are dropped.
public sealed class LoginThrottle(int failuresPerWindow, TimeSpan window, TimeProvider? clock = null, int maxTracked = 20_000)
{
    // A zero window or limit silently turns the throttle off (every failure expires at once): fail loudly instead.
    private readonly int limit = failuresPerWindow > 0 ? failuresPerWindow : throw new ArgumentOutOfRangeException(nameof(failuresPerWindow));
    private readonly TimeSpan window = window > TimeSpan.Zero ? window : throw new ArgumentOutOfRangeException(nameof(window), window, "The window must be positive.");
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, (int Count, DateTimeOffset Start)> entries = [];

    public int Tracked { get { lock (gate) return entries.Count; } }

    /// Failures counted for a key in the current window (0 when unknown or expired).
    public int Failures(string? address)
    {
        if (string.IsNullOrEmpty(address)) return 0;
        address = Bound(address);
        lock (gate) return entries.TryGetValue(address, out var e) && time.GetUtcNow() - e.Start < window ? e.Count : 0;
    }

    /// Longest key held as is; longer keys are stored as a hash so a huge value cannot use much memory.
    public const int MaxKeyLength = 128;

    public bool IsBlocked(string? address)
    {
        if (string.IsNullOrEmpty(address)) return false;
        address = Bound(address);
        lock (gate)
        {
            if (!entries.TryGetValue(address, out var e)) return false;
            if (time.GetUtcNow() - e.Start >= window) { entries.Remove(address); return false; }
            return e.Count >= limit;
        }
    }

    public void RecordFailure(string? address)
    {
        if (string.IsNullOrEmpty(address)) return;
        address = Bound(address);
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (entries.TryGetValue(address, out var e) && now - e.Start < window) entries[address] = (e.Count + 1, e.Start);
            else
            {
                if (entries.Count >= maxTracked) Trim(now);
                entries[address] = (1, now);
            }
        }
    }

    public void RecordSuccess(string? address)
    {
        if (string.IsNullOrEmpty(address)) return;
        address = Bound(address);
        lock (gate) entries.Remove(address);
    }

    /// Short keys unchanged; a longer one becomes "#" + SHA-256 hex (65 chars), still one entry per distinct value.
    internal static string Bound(string key) => key.Length <= MaxKeyLength ? key
        : "#" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    private void Trim(DateTimeOffset now)
    {
        foreach (var k in entries.Where(p => now - p.Value.Start >= window).Select(p => p.Key).ToList()) entries.Remove(k);
        if (entries.Count < maxTracked) return;
        // Lowest counts go first and blocks last: otherwise a flood of one-off failures (cheap unknown IDs) would evict
        // the entry of the account under attack (a block, or 4 of 5 guesses used) and buy a fresh set of guesses.
        // Limit: a flood can still push out other low-count entries (a person's single typo is forgotten, harmless),
        // and a flood of entries with as many failures as the target's, older-first, can still evict it; that costs the
        // attacker that many failures per entry times maxTracked.
        foreach (var k in entries.OrderBy(p => p.Value.Count >= limit).ThenBy(p => p.Value.Count).ThenBy(p => p.Value.Start)
                     .Take(Math.Max(1, maxTracked / 10)).Select(p => p.Key).ToList()) entries.Remove(k);
    }
}
