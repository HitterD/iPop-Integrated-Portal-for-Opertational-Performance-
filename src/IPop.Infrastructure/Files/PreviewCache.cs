using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Files;

/// <summary>
/// Disk cache of converted Files previews (Word/PowerPoint to PDF, .xls to .xlsx). Converting a document costs
/// seconds of CPU and holds the file plus the result in memory, and Quick Look used to do it on every open
/// (audit item 62, F-7). Entries are keyed by server, path, mtime and size, so a file edited on the NAS gets a
/// fresh conversion. Callers must still check the user's NAS access before serving an entry: this cache knows
/// nothing about permissions. When the total passes <c>Preview:CacheMaxMb</c> (default 1024) the least recently
/// opened entries go first; entries unopened for 14 days go too.
/// </summary>
public sealed class PreviewCache(IConfiguration config)
{
    /// Bump when the converter or the API image's fonts change, so old renderings are not served.
    public const string Version = "v1";
    public static readonly TimeSpan Unused = TimeSpan.FromDays(14);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();
    private DateTime _lastSweep;

    private string Dir => config["Preview:CacheDir"] ?? Path.Combine(Path.GetTempPath(), "ipop-preview-cache");
    private long MaxBytes => (config.GetValue<long?>("Preview:CacheMaxMb") ?? 1024) * 1024 * 1024;

    public static string Key(string server, string path, long mtime, long size, string kind)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Version}\n{kind}\n{server.ToLowerInvariant()}\n{path}\n{mtime}\n{size}")));

    /// Path of the cached result for <paramref name="key"/>, producing it first when missing (one producer per key).
    public async Task<string> GetAsync(string key, string extension, Func<CancellationToken, Task<byte[]>> produce, CancellationToken ct)
    {
        Directory.CreateDirectory(Dir);
        var path = Path.Combine(Dir, key + extension);
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path))
            {
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    await File.WriteAllBytesAsync(tmp, await produce(ct), ct);
                    File.Move(tmp, path, overwrite: true);
                }
                catch
                {
                    try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    throw;
                }
            }
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { }
        }
        finally { gate.Release(); }
        Sweep(path);
        return path;
    }

    /// Opens a cached file so a sweep or a replacement cannot pull it out from under the response.
    public static FileStream Open(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// At most once a minute: drop entries unopened for 14 days, then the least recently opened beyond the cap.
    private void Sweep(string keep)
    {
        var now = DateTime.UtcNow;
        if (now - _lastSweep < TimeSpan.FromMinutes(1)) return;
        _lastSweep = now;
        try
        {
            var files = new DirectoryInfo(Dir).GetFiles().Where(f => f.FullName != keep && !f.Name.EndsWith(".part")).OrderBy(f => f.LastAccessTimeUtc).ToList();
            var total = files.Sum(f => f.Length) + new FileInfo(keep).Length;
            foreach (var f in files)
            {
                if (f.LastAccessTimeUtc >= now - Unused && total <= MaxBytes) break;
                try { f.Delete(); total -= f.Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
    }
}
