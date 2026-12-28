using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// Big attachments are downloaded from the NAS once and then served from the local copy (a PDF viewer's range
/// requests used to download the whole file again each time).
public class AttachmentFileCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipop-attcache-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private AttachmentFileCache Cache() => new(new ConfigurationBuilder()
        .AddInMemoryCollection([new("Attachments:CacheDir", _dir)]).Build());

    [Fact]
    public async Task Parallel_and_later_requests_share_one_download()
    {
        var downloads = 0;
        var cache = Cache();
        Task<Stream> Download(CancellationToken _)
        {
            Interlocked.Increment(ref downloads);
            return Task.FromResult<Stream>(new MemoryStream(Enumerable.Repeat((byte)7, 1000).ToArray()));
        }

        var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync("mail-abc", Download, default)));
        var again = await cache.GetAsync("mail-abc", Download, default);

        Assert.Equal(1, downloads);
        Assert.All(paths, p => Assert.Equal(again, p));
        Assert.Equal(1000, new FileInfo(again).Length);
    }

    [Fact]
    public async Task A_failed_download_leaves_nothing_behind_and_is_retried()
    {
        var cache = Cache();
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync("mail-x", _ => throw new IOException("nas down"), default));
        Assert.Empty(Directory.GetFiles(_dir));
        var ok = await cache.GetAsync("mail-x", _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])), default);
        Assert.Equal(3, new FileInfo(ok).Length);
    }

    private AttachmentFileCache Cache(params (string Key, string Value)[] extra) => new(new ConfigurationBuilder().AddInMemoryCollection(
        extra.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)).Append(new("Attachments:CacheDir", _dir))).Build());

    private static Func<CancellationToken, Task<Stream>> Bytes(int n) => _ => Task.FromResult<Stream>(new MemoryStream(new byte[n]));

    [Fact]
    public async Task The_cap_holds_within_a_burst_and_the_least_recently_read_goes_first()
    {
        var cache = Cache(("Attachments:CacheMaxMb", "1"));
        for (var i = 0; i < 10; i++)
        {
            var path = await cache.GetAsync($"f{i}", Bytes(300 * 1024), default);
            await cache.Sweeping;
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow.AddMinutes(i - 60));
        }
        var left = new DirectoryInfo(_dir).GetFiles("*.bin");
        Assert.InRange(left.Sum(f => f.Length), 1, 1024 * 1024);
        Assert.Contains(left, f => f.Name == "f9.bin");
        Assert.DoesNotContain(left, f => f.Name == "f0.bin");
    }

    [Fact]
    public async Task Copies_unread_for_a_week_and_leftovers_of_a_crash_are_removed()
    {
        Directory.CreateDirectory(_dir);
        void Old(string name, double days) { var p = Path.Combine(_dir, name); File.WriteAllText(p, "x"); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-days)); File.SetLastAccessTimeUtc(p, DateTime.UtcNow.AddDays(-days)); }
        Old("old.bin", 8); Old("recent.bin", 6); Old("crashed.bin.abc.part", 1);
        var cache = Cache();
        await cache.GetAsync("new", Bytes(1), default);
        await cache.Sweeping;
        Assert.Equal(["new.bin", "recent.bin"], Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).Order());
    }

    [Fact]
    public async Task A_nearly_full_volume_is_not_written_but_files_still_open()
    {
        var kept = Path.Combine(_dir, "kept.bin");
        Directory.CreateDirectory(_dir); File.WriteAllBytes(kept, new byte[5]);
        var cache = Cache(("Cache:MinFreeMb", "999999999"));

        await using (var s = await cache.OpenAsync("new", 7, Bytes(7), default)) Assert.Equal(7, s.Length);
        await using (var s = await cache.OpenAsync("kept", 5, _ => throw new InvalidOperationException("NAS not needed"), default)) Assert.Equal(5, s.Length);

        Assert.Equal([kept], Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_cache_folder_that_cannot_be_written_does_not_fail_the_download()
    {
        File.WriteAllText(_dir, "a file where the folder should be");
        try { await using var s = await Cache().OpenAsync("x", 3, Bytes(3), default); Assert.Equal(3, s.Length); }
        finally { File.Delete(_dir); }
    }

    [Fact]
    public async Task A_copy_of_the_wrong_size_is_not_kept()
    {
        var cache = Cache();
        await cache.GetAsync("x", Bytes(2), default);
        await using (var s = await cache.OpenAsync("x", 9, Bytes(9), default)) Assert.Equal(9, s.Length);
        Assert.Empty(Directory.GetFiles(_dir));
    }
}
