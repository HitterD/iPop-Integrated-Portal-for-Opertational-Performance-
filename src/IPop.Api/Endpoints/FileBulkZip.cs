using System.Collections.Concurrent;
using IPop.Application.Files;
using IPop.Infrastructure.Files;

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

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Finished zips waiting for their one download. Expired files are deleted; each person keeps at most two.</summary>
public sealed class BulkZipStore(Func<DateTime>? clock = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const int PerUser = 2;

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    private sealed record Entry(Guid User, string Path, string Name, DateTime Expires, long Seq);
    private long _seq;

    public int Count => _entries.Count;

    public string Add(Guid user, string zipPath, string name)
    {
        Sweep();
        // A third unclaimed zip replaces the oldest one: disk use stays at a few archives per person.
        foreach (var old in _entries.Where(p => p.Value.User == user).OrderByDescending(p => p.Value.Seq).Skip(PerUser - 1).ToList())
            if (_entries.TryRemove(old.Key, out var e)) FileBulkZip.TryDelete(e.Path);
        var id = Guid.NewGuid().ToString("N");
        _entries[id] = new Entry(user, zipPath, name, _now() + Lifetime, Interlocked.Increment(ref _seq));
        return id;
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

    private void Sweep()
    {
        var now = _now();
        foreach (var (id, e) in _entries)
            if (e.Expires <= now && _entries.TryRemove(id, out _)) FileBulkZip.TryDelete(e.Path);
    }
}
