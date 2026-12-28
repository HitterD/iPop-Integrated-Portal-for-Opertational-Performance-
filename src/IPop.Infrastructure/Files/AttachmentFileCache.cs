using System.Collections.Concurrent;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Local disk copy of NAS attachments. The first request downloads the file once (one download per file at a time);
/// later ones, also the range requests of a PDF viewer or a video, are served from disk, even while the NAS is down.
/// The cache knows nothing about permissions: callers must check the user's access BEFORE every read.
/// Copies not read for 7 days go, and the least recently read ones beyond <c>Attachments:CacheMaxMb</c> (3072).
/// Nothing is written while the volume is nearly full (<see cref="CacheVolume"/>); files then come straight from the NAS.
/// Copies of deleted attachments go at once (<see cref="Remove"/>) or within minutes (<see cref="RemoveDeletedAsync"/>).
/// </summary>
public sealed class AttachmentFileCache(IConfiguration config)
{
    public static readonly TimeSpan Unused = TimeSpan.FromDays(7);
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OrphanAfter = TimeSpan.FromHours(2);
    private const string AttachmentPrefix = "att-", MailPrefix = "mail-", MailThumbPrefix = "mail-thumb-";

    private sealed class Gate { public readonly SemaphoreSlim Lock = new(1, 1); public int Users; }

    private readonly ConcurrentDictionary<string, Gate> _gates = new();
    private readonly object _sweepGate = new();
    private DateTime _lastSweep;
    private long _bytes;   // size of the folder at the last sweep plus what was added since

    private string Dir => config["Attachments:CacheDir"] ?? Path.Combine(Path.GetTempPath(), "ipop-attachment-cache");
    private long MaxBytes => (config.GetValue<long?>("Attachments:CacheMaxMb") ?? 3072) * 1024 * 1024;

    /// The running (or last) clean-up. It runs beside the request: listing a full folder on a network volume takes time.
    internal Task Sweeping { get; private set; } = Task.CompletedTask;

    public static string AttachmentKey(Guid id) => $"{AttachmentPrefix}{id:N}";

    /// The local copy opened for reading. A cache that cannot be used (disk full, or a copy that is not
    /// <paramref name="size"/> bytes) is skipped and the file comes straight from the NAS, as without a cache.
    public async Task<Stream> OpenAsync(string key, long? size, Func<CancellationToken, Task<Stream>> download, CancellationToken ct)
    {
        try
        {
            var file = File.OpenRead(await GetAsync(key, download, ct));
            if (size is null || file.Length == size) return file;
            await file.DisposeAsync();
            Remove(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SweepIfDue(PathFor(key)); }
        return await download(ct);
    }

    /// Path of the local copy of <paramref name="key"/>, downloading it with <paramref name="download"/> when missing.
    public async Task<string> GetAsync(string key, Func<CancellationToken, Task<Stream>> download, CancellationToken ct)
    {
        Directory.CreateDirectory(Dir);
        var path = PathFor(key);
        var gate = _gates.GetOrAdd(path, _ => new Gate());
        Interlocked.Increment(ref gate.Users);
        try
        {
            await gate.Lock.WaitAsync(ct);
            try
            {
                if (!File.Exists(path))
                {
                    if (!CacheVolume.HasRoom(Dir, 0, CacheVolume.MinFreeBytes(config))) throw new IOException("The cache volume is nearly full");
                    var tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
                    try
                    {
                        await using (var src = await download(ct))
                        await using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                        {
                            await src.CopyToAsync(dst, ct);
                            Interlocked.Add(ref _bytes, dst.Length);
                        }
                        File.Move(tmp, path, overwrite: true);
                    }
                    catch
                    {
                        TryDelete(tmp);
                        throw;
                    }
                }
                try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            finally { gate.Lock.Release(); }
        }
        finally
        {
            // Last one out removes the gate, so the table does not grow with every attachment ever opened.
            if (Interlocked.Decrement(ref gate.Users) == 0) _gates.TryRemove(new KeyValuePair<string, Gate>(path, gate));
        }
        SweepIfDue(path);
        return path;
    }

    /// Drops the copy of a deleted file.
    public void Remove(string key) => TryDelete(PathFor(key));

    /// Drops the copies of attachments whose row was deleted, whichever module deleted it. Returns how many went.
    public async Task<int> RemoveDeletedAsync(IPopDbContext db, CancellationToken ct)
    {
        if (!Directory.Exists(Dir)) return 0;
        var copies = Directory.EnumerateFiles(Dir, "*.bin").Select(Path.GetFileNameWithoutExtension).Select(n => (Name: n!, Owner: OwnerOf(n!)))
            .Where(c => c.Owner is not null).Select(c => (c.Name, c.Owner!.Value.Mail, c.Owner!.Value.Id)).ToList();
        var removed = 0;
        foreach (var chunk in copies.Chunk(1000))
        {
            var mail = chunk.Where(c => c.Mail).Select(c => c.Id).Distinct().ToList();
            var other = chunk.Where(c => !c.Mail).Select(c => c.Id).ToList();
            var live = new HashSet<Guid>();
            if (mail.Count > 0) live.UnionWith(await db.MailAttachments.AsNoTracking().Where(a => mail.Contains(a.Id)).Select(a => a.Id).ToListAsync(ct));
            if (other.Count > 0) live.UnionWith(await db.Attachments.AsNoTracking().Where(a => other.Contains(a.Id) && a.DeletedAt == null).Select(a => a.Id).ToListAsync(ct));
            foreach (var c in chunk.Where(c => !live.Contains(c.Id))) { Remove(c.Name); removed++; }
        }
        return removed;
    }

    private static (bool Mail, Guid Id)? OwnerOf(string name)
    {
        var prefix = new[] { AttachmentPrefix, MailThumbPrefix, MailPrefix }.FirstOrDefault(p => name.StartsWith(p, StringComparison.Ordinal));
        return prefix is not null && Guid.TryParseExact(name[prefix.Length..], "N", out var id) ? (prefix != AttachmentPrefix, id) : null;
    }

    private string PathFor(string key) =>
        Path.Combine(Dir, string.Concat(key.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')) + ".bin");

    /// When the cap is passed, and otherwise at most every 10 minutes; one clean-up at a time.
    private void SweepIfDue(string keep)
    {
        lock (_sweepGate)
        {
            if (!Sweeping.IsCompleted) return;
            if (DateTime.UtcNow - _lastSweep < SweepEvery && Interlocked.Read(ref _bytes) <= MaxBytes) return;
            _lastSweep = DateTime.UtcNow;
            Sweeping = Task.Run(() => Sweep(keep));
        }
    }

    private void Sweep(string keep)
    {
        var now = DateTime.UtcNow;
        try
        {
            Interlocked.Exchange(ref _bytes, 0);   // copies finishing from here on count themselves
            var all = new DirectoryInfo(Dir).GetFiles();
            foreach (var orphan in all.Where(f => f.Name.EndsWith(".part", StringComparison.Ordinal) && f.LastWriteTimeUtc < now - OrphanAfter))
                TryDelete(orphan.FullName);   // left behind by a crash or a restart
            var files = all.Where(f => f.Name.EndsWith(".bin", StringComparison.Ordinal)).OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            // A little below the cap, so a full cache is not listed again for every new file.
            var target = total > MaxBytes ? MaxBytes / 10 * 9 : MaxBytes;
            foreach (var f in files.Where(f => f.FullName != keep))
            {
                if (f.LastAccessTimeUtc >= now - Unused && total <= target) break;
                if (TryDelete(f.FullName)) total -= f.Length;
            }
            Interlocked.Add(ref _bytes, total);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
