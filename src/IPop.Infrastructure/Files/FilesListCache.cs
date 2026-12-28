using System.Collections.Concurrent;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>
/// A short per-user cache of folder pages (audit item 62, F-5): N people opening M folders no longer send N×M calls
/// to DSM. Entries live 20 s and are dropped the moment <see cref="FilesRealtime.PushAsync"/> says a folder changed
/// (every write endpoint and the transfer worker call it), and again after any write by the same user.
/// Keyed by user: each person's listing comes from their own NAS rights and is never shared.
/// </summary>
public sealed class FilesListCache(Func<DateTime>? clock = null)
{
    // Declared before Shared: static initialisers run in text order, and Shared's Ttl reads this.
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(20);

    /// <summary>The cache the API process shares; <see cref="FilesRealtime"/> clears it from its static push paths.</summary>
    public static FilesListCache Shared { get; } = new();

    private const int MaxEntries = 300;
    /// <summary>Pages hold up to 3,000 rows each, so the entry count alone does not bound memory: rows are capped too.</summary>
    private const int MaxRows = 150_000;

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly ConcurrentDictionary<string, Entry> _map = new();
    private long _generation;

    public TimeSpan Ttl { get; set; } = DefaultTtl;
    public int Count => _map.Count;

    private sealed record Entry(SynoListPage Page, DateTime Expires, Guid User, string Server, string Dir);

    /// <summary>Taken before the NAS is asked; <see cref="Set"/> refuses to store an answer that a write overtook.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    public bool TryGet(Guid user, string server, string path, int offset, int limit, out SynoListPage page)
    {
        if (_map.TryGetValue(Key(user, server, path, offset, limit), out var e))
        {
            if (e.Expires > _now()) { page = e.Page; return true; }
            _map.TryRemove(Key(user, server, path, offset, limit), out _);
        }
        page = null!;
        return false;
    }

    /// <returns>False when a write overtook the read (<paramref name="generation"/> is stale): the page is not kept.</returns>
    public bool Set(Guid user, string server, string path, int offset, int limit, SynoListPage page, long generation)
    {
        if (generation != Generation) return false;
        if (_map.Count >= MaxEntries || (_map.Count > 20 && _map.Values.Sum(e => e.Page.Items.Count) + page.Items.Count > MaxRows)) Sweep();
        var dir = FilesRealtime.NormalizeDir(path);
        _map[Key(user, server, path, offset, limit)] = new Entry(page, _now() + Ttl, user, server.Trim().ToLowerInvariant(), dir);
        // A write that landed between the check above and the store must not leave this page behind.
        if (generation != Generation) { _map.TryRemove(Key(user, server, path, offset, limit), out _); return false; }
        return true;
    }

    /// <summary>
    /// A folder changed on <paramref name="server"/>: its own pages, everything below it (a moved or deleted folder) and
    /// its parent (the folder's modified time shows there) are dropped for every user. "*" drops the whole server.
    /// </summary>
    public void Invalidate(string server, string? dir)
    {
        Interlocked.Increment(ref _generation);
        var s = server.Trim().ToLowerInvariant();
        var d = FilesRealtime.NormalizeDir(dir);
        var parent = d == FilesRealtime.Wildcard ? null : FilesRealtime.ParentDir(d);
        foreach (var (key, e) in _map)
        {
            if (e.Server != s) continue;
            if (d == FilesRealtime.Wildcard || Same(e.Dir, d) || (parent is not null && Same(e.Dir, parent)) || IsUnder(e.Dir, d))
                _map.TryRemove(key, out _);
        }
    }

    /// <summary>After any write by this person (even a failed one that may have changed something).</summary>
    public void InvalidateUser(Guid user)
    {
        Interlocked.Increment(ref _generation);
        foreach (var (key, e) in _map)
            if (e.User == user) _map.TryRemove(key, out _);
    }

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _map.Clear();
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string dir, string ancestor) =>
        ancestor == "/" || dir.StartsWith(ancestor + "/", StringComparison.OrdinalIgnoreCase);

    private static string Key(Guid user, string server, string path, int offset, int limit) =>
        $"{user:N}|{server.Trim().ToLowerInvariant()}|{FilesRealtime.NormalizeDir(path)}|{offset}|{limit}";

    private void Sweep()
    {
        var now = _now();
        foreach (var (key, e) in _map)
            if (e.Expires <= now) _map.TryRemove(key, out _);
        // Still full: the soonest-to-expire half goes.
        if (_map.Count >= MaxEntries || _map.Values.Sum(e => e.Page.Items.Count) > MaxRows)
            foreach (var (key, _) in _map.OrderBy(p => p.Value.Expires).Take(MaxEntries / 2))
                _map.TryRemove(key, out _);
    }
}
