using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Files;

/// <summary>Every conversion slot is busy and none freed up in time: ask the user to try again shortly.</summary>
public sealed class PreviewBusyException() : Exception("Preview conversions are busy");

/// <summary>
/// Disk cache of converted Files previews (Word/PowerPoint to PDF, .xls to .xlsx), plus the limits that keep
/// those conversions from taking the API down. Converting a document costs seconds of CPU and holds the file and
/// the result in memory, and Quick Look used to do it on every open (audit item 62, F-7).
/// Entries are keyed by server, path, mtime and size (and by user for per-user <c>/home</c> paths), so a file
/// edited on the NAS gets a fresh conversion. Callers must still check the user's NAS access before serving an
/// entry: this cache knows nothing about permissions.
/// Limits: at most <c>Preview:MaxConcurrent</c> (2) conversions at a time, each stopped waiting after
/// <c>Preview:TimeoutSeconds</c> (60), a request waits <c>Preview:QueueWaitSeconds</c> (30) for a free slot, sources above <c>Preview:MaxMb</c> (50) are refused by the caller.
/// When the total passes <c>Preview:CacheMaxMb</c> (1024) the least recently opened entries go first; entries
/// unopened for 14 days go too. A result that cannot be stored (<see cref="CacheVolume"/>, a full disk) is served once
/// from a temp file.
/// </summary>
public sealed class PreviewCache
{
    /// Bump when the converter or the API image's fonts change, so old renderings are not served.
    public const string Version = "v1";
    public static readonly TimeSpan Unused = TimeSpan.FromDays(14);
    private static readonly TimeSpan OrphanAfter = TimeSpan.FromHours(1);

    private sealed class Gate { public readonly SemaphoreSlim Lock = new(1, 1); public int Users; }

    private readonly IConfiguration _config;
    private readonly ConcurrentDictionary<string, Gate> _gates = new();
    private readonly SemaphoreSlim _slots;
    private DateTime _lastSweep;

    public PreviewCache(IConfiguration config)
    {
        _config = config;
        var n = Math.Max(1, config.GetValue<int?>("Preview:MaxConcurrent") ?? 2);
        _slots = new SemaphoreSlim(n, n);
    }

    private string Dir => _config["Preview:CacheDir"] ?? Path.Combine(Path.GetTempPath(), "ipop-preview-cache");
    private long MaxBytes => (_config.GetValue<long?>("Preview:CacheMaxMb") ?? 1024) * 1024 * 1024;
    private TimeSpan QueueWait => TimeSpan.FromSeconds(_config.GetValue<int?>("Preview:QueueWaitSeconds") ?? 30);
    private TimeSpan Timeout => TimeSpan.FromSeconds(_config.GetValue<int?>("Preview:TimeoutSeconds") ?? 60);

    /// Largest source file that is converted for a preview.
    public long MaxSourceBytes => (_config.GetValue<long?>("Preview:MaxMb") ?? 50) * 1024 * 1024;

    /// <param name="owner">Set for paths whose meaning depends on who asks (<see cref="IsPerUserPath"/>).</param>
    public static string Key(string server, string path, long mtime, long size, string kind, string? owner = null)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Version}\n{kind}\n{server.ToLowerInvariant()}\n{path}\n{mtime}\n{size}\n{owner}")));

    /// On Synology, /home is the signed-in user's own home folder: the same path is a different file per user.
    public static bool IsPerUserPath(string path)
        => path.Equals("/home", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/home/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The cached result for <paramref name="key"/> opened for reading, converting first when missing (one producer
    /// per key, <c>Preview:MaxConcurrent</c> at a time overall). The stream is opened before the sweep runs, so
    /// eviction cannot remove the file from under the caller.
    /// </summary>
    /// <exception cref="PreviewBusyException">No conversion slot came free within 30 s.</exception>
    /// <exception cref="TimeoutException">The conversion ran past <c>Preview:TimeoutSeconds</c>.</exception>
    public async Task<FileStream> OpenAsync(string key, string extension, Func<CancellationToken, Task<byte[]>> produce, CancellationToken ct)
    {
        try { Directory.CreateDirectory(Dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var path = Path.Combine(Dir, key + extension);
        var gate = _gates.GetOrAdd(key, _ => new Gate());
        Interlocked.Increment(ref gate.Users);
        FileStream stream;
        var produced = false;
        try
        {
            await gate.Lock.WaitAsync(ct);
            try
            {
                if (!File.Exists(path))
                {
                    var bytes = await ProduceLimitedAsync(produce, ct);
                    if (!await TryStoreAsync(path, bytes, ct)) return await SpoolAsync(bytes, ct);
                    produced = true;
                }
                try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                stream = Open(path);
            }
            finally { gate.Lock.Release(); }
        }
        finally
        {
            // Last one out removes the gate, so the table does not grow with every file version ever previewed.
            if (Interlocked.Decrement(ref gate.Users) == 0) _gates.TryRemove(new KeyValuePair<string, Gate>(key, gate));
        }
        Sweep(path, force: produced);
        return stream;
    }

    private async Task<bool> TryStoreAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            if (!CacheVolume.HasRoom(Dir, bytes.Length, CacheVolume.MinFreeBytes(_config))) return false;
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (ex is IOException or UnauthorizedAccessException) return false;
            throw;
        }
    }

    /// A temp file that is gone once the answer is sent.
    private static async Task<FileStream> SpoolAsync(byte[] bytes, CancellationToken ct)
    {
        var file = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try { await file.WriteAsync(bytes, ct); file.Position = 0; return file; }
        catch { await file.DisposeAsync(); throw; }
    }

    private static FileStream Open(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// Runs <paramref name="produce"/> in a free slot. The slot is only given back when the work really finished:
    /// a timed-out conversion cannot be killed (DevExpress ignores cancellation), and must not let more pile up.
    private async Task<byte[]> ProduceLimitedAsync(Func<CancellationToken, Task<byte[]>> produce, CancellationToken ct)
    {
        if (!await _slots.WaitAsync(QueueWait, ct)) throw new PreviewBusyException();
        CancellationTokenSource cts;
        Task<byte[]> work;
        try
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            work = Task.Run(() => produce(cts.Token));
        }
        catch { _slots.Release(); throw; }
        _ = work.ContinueWith(t => { _ = t.Exception; cts.Dispose(); _slots.Release(); }, TaskScheduler.Default);   // t.Exception: observed, the caller may be gone
        try { return await work.WaitAsync(Timeout, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Preview conversion timed out"); }
    }

    /// After every new entry (a burst must not overshoot the cap) and otherwise at most once a minute: drop entries
    /// unopened for 14 days, then the least recently opened beyond the cap, and part-files a crash left behind.
    private void Sweep(string keep, bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastSweep < TimeSpan.FromMinutes(1)) return;
        _lastSweep = now;
        try
        {
            var all = new DirectoryInfo(Dir).GetFiles();
            foreach (var orphan in all.Where(f => f.Name.EndsWith(".part", StringComparison.Ordinal) && f.LastWriteTimeUtc < now - OrphanAfter))
                try { orphan.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            var files = all.Where(f => f.FullName != keep && !f.Name.EndsWith(".part", StringComparison.Ordinal)).OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length) + new FileInfo(keep).Length;
            foreach (var f in files)
            {
                if (f.LastAccessTimeUtc >= now - Unused && total <= MaxBytes) break;
                try { f.Delete(); total -= f.Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
