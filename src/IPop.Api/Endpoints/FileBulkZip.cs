using System.Collections.Concurrent;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.Extensions.Hosting;

namespace IPop.Api.Endpoints;

/// <summary>
/// "Download as zip" without the zip passing through the browser's WASM heap (audit item 62, B-6; PR #35 review). The zip is built
/// on the API's disk as before, and handed over through the same signed URL as any other download: the page asks for a ticket,
/// the API builds the zip (so every error still comes back as a message), keeps the file for a few minutes, and the browser's
/// download manager fetches it once. Shared by the old POST /bulk-download (which still returns the file itself) and the ticket.
/// </summary>
internal static class FileBulkZip
{
    internal const int MaxItems = 200;
    internal const long MaxBytes = 500L * 1024 * 1024;

    /// <summary>The zip, or the answer to give instead (too many items, an unreadable file, too large, NAS trouble).</summary>
    internal static async Task<(IResult? Error, int Added)> BuildAsync(IFileAccessService svc, Guid userId, string server, string[] paths, Stream tmp, CancellationToken ct)
    {
        if (paths.Length > MaxItems)
            return (Results.BadRequest(new { code = "too_many_items", message = $"Select at most {MaxItems} files." }), 0);
        BulkZip.Outcome outcome;
        try { outcome = await BulkZip.BuildAsync(svc, userId, server, paths, tmp, MaxBytes, ct); }
        catch (Exception ex)
        {
            // An item that could not be read fails the download; it is never left out of the zip unnoticed (B-8).
            if (ex is BulkZipException zipEx) return (Results.Json(new { code = "synology_error", message = zipEx.Message }, statusCode: 502), 0);
            if (ex is SynoException { IsAuthFailure: true } auth) return (FileErrors.Auth(auth), 0);
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                return (Results.Json(new { code = "synology_error", message = "The NAS took too long to send a file. Try fewer files." }, statusCode: 504), 0);
            if (ex is IOException or HttpRequestException)
                return (Results.Json(new { code = "synology_error", message = "The connection to the NAS dropped while building the zip. Try again." }, statusCode: 502), 0);
            throw;
        }
        if (outcome.TooLarge)
            return (Results.Json(new { code = "zip_too_large", message = $"The selection is larger than {MaxBytes / (1024 * 1024)} MB. Download fewer files at a time." }, statusCode: 413), 0);
        return (null, outcome.Added);
    }

    /// <summary>Builds the zip into a kept temp file. Returns its path, or the error answer (the file is removed then).</summary>
    internal static async Task<(IResult? Error, string? ZipPath, int Added)> BuildToFileAsync(IFileAccessService svc, Guid userId, string server, string[] paths, CancellationToken ct)
    {
        var zipPath = Path.Combine(Path.GetTempPath(), "ipop-bulk-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await using (var tmp = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var (error, added) = await BuildAsync(svc, userId, server, paths, tmp, ct);
                if (error is not null) { TryDelete(zipPath); return (error, null, 0); }
                return (null, zipPath, added);
            }
        }
        catch { TryDelete(zipPath); throw; }
    }

    /// <summary>The refusal to give when no zip can be built now, in words the page can show.</summary>
    internal static IResult Refusal(ZipAdmission why) => why switch
    {
        ZipAdmission.UserBusy => Results.Json(new { code = "zip_busy", message = "A zip is already being prepared for you. Wait for it to finish, then try again." }, statusCode: 429),
        ZipAdmission.ServerBusy => Results.Json(new { code = "zip_busy", message = "Other zip downloads are being prepared. Try again in a minute." }, statusCode: 503),
        _ => Results.Json(new { code = "zip_no_space", message = "The server is holding other zip downloads right now. Try again in a few minutes." }, statusCode: 503),
    };

    /// <summary>Deletes <c>ipop-bulk-*.zip</c> files in <paramref name="folder"/> older than <paramref name="olderThan"/> (startup: all of them).</summary>
    internal static void DeleteOrphans(string folder, TimeSpan olderThan)
    {
        try
        {
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("ipop-bulk-*.zip"))
                if (DateTime.UtcNow - f.LastWriteTimeUtc >= olderThan) TryDelete(f.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public enum ZipAdmission { Ok, UserBusy, ServerBusy, OutOfSpace }

/// <summary>
/// Finished zips waiting for their one download, and the limits that keep them from filling the disk (PR #35 re-review):
/// one build per person at a time, a few at once on the whole API, and a byte budget over the zips waiting plus the room
/// every running build may still take. Expired zips are deleted; each person keeps at most two.
/// </summary>
public sealed class BulkZipStore(Func<DateTime>? clock = null, long diskBudget = BulkZipStore.DefaultDiskBudget, int maxBuilds = BulkZipStore.DefaultMaxBuilds)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const long DefaultDiskBudget = 3L * 1024 * 1024 * 1024;
    public const int DefaultMaxBuilds = 3;
    private const int PerUser = 2;
    /// <summary>A zip file older than this that the store does not know is an orphan (a crash or restart left it).</summary>
    private static readonly TimeSpan OrphanAge = TimeSpan.FromHours(1);

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly HashSet<Guid> _building = [];
    private readonly object _gate = new();

    private sealed record Entry(Guid User, string Path, string Name, DateTime Expires, long Seq, long Bytes);
    private long _seq;

    public int Count => _entries.Count;
    public long PendingBytes => _entries.Values.Sum(e => e.Bytes);

    /// <summary>A running build's claim on a build place and on disk room. Dispose it when the build is over.</summary>
    public sealed class BuildSlot(BulkZipStore owner, Guid user) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.End(user); }
    }

    /// <summary>A place to build a zip, or why not: this person already has one running, the API is busy, or the disk budget is spent.</summary>
    public BuildSlot? TryBegin(Guid user, out ZipAdmission why)
    {
        Sweep();
        lock (_gate)
        {
            if (_building.Contains(user)) { why = ZipAdmission.UserBusy; return null; }
            if (_building.Count >= maxBuilds) { why = ZipAdmission.ServerBusy; return null; }
            // Every running build may grow to the zip limit, and so may this one.
            if (PendingBytes + (_building.Count + 1) * FileBulkZip.MaxBytes > diskBudget) { why = ZipAdmission.OutOfSpace; return null; }
            _building.Add(user);
            why = ZipAdmission.Ok;
            return new BuildSlot(this, user);
        }
    }

    private void End(Guid user) { lock (_gate) _building.Remove(user); }

    public string Add(Guid user, string zipPath, string name)
    {
        Sweep();
        // A third unclaimed zip replaces the oldest one: disk use stays at a few archives per person.
        foreach (var old in _entries.Where(p => p.Value.User == user).OrderByDescending(p => p.Value.Seq).Skip(PerUser - 1).ToList())
            if (_entries.TryRemove(old.Key, out var e)) FileBulkZip.TryDelete(e.Path);
        var id = Guid.NewGuid().ToString("N");
        long bytes = 0;
        try { bytes = new FileInfo(zipPath).Length; } catch (IOException) { }
        _entries[id] = new Entry(user, zipPath, name, _now() + Lifetime, Interlocked.Increment(ref _seq), bytes);
        return id;
    }

    /// <summary>The name and size of a waiting zip, without taking it (what a HEAD request asks for).</summary>
    public (string Name, long Bytes)? Peek(Guid user, string id)
    {
        Sweep();
        return _entries.TryGetValue(id, out var e) && e.User == user ? (e.Name, e.Bytes) : null;
    }

    /// <summary>The zip for its owner, once: it is deleted when the response has been sent.</summary>
    public (FileStream Stream, string Name)? Take(Guid user, string id)
    {
        Sweep();
        if (!_entries.TryGetValue(id, out var e) || e.User != user || !_entries.TryRemove(id, out _)) return null;
        try
        {
            return (new FileStream(e.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose), e.Name);
        }
        catch (IOException) { return null; }
    }

    /// <summary>Deletes expired zips, and (with <paramref name="folder"/>) <c>ipop-bulk-*.zip</c> files nobody is waiting for.</summary>
    public void Sweep(string? folder = null)
    {
        var now = _now();
        foreach (var (id, e) in _entries)
            if (e.Expires <= now && _entries.TryRemove(id, out _)) FileBulkZip.TryDelete(e.Path);
        if (folder is null) return;
        try
        {
            var known = _entries.Values.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("ipop-bulk-*.zip"))
                if (!known.Contains(f.FullName) && now - f.LastWriteTimeUtc > OrphanAge) FileBulkZip.TryDelete(f.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Removes zips left behind by a crash or restart (at startup, when nothing can be waiting for them) and expired ones, every few minutes.</summary>
public sealed class BulkZipSweeper(BulkZipStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // At startup the store is empty, so every ipop-bulk file in the temp folder is an orphan whatever its age.
        FileBulkZip.DeleteOrphans(Path.GetTempPath(), TimeSpan.Zero);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) store.Sweep(Path.GetTempPath()); }
        catch (OperationCanceledException) { }
    }
}
