using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// <summary>Files audit item 62 (F-7): converted previews are cached on disk by server + path + mtime + size.</summary>
public sealed class PreviewCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipop-preview-cache-test-" + Guid.NewGuid().ToString("N"));

    private PreviewCache Cache(long? maxMb = null)
    {
        var values = new Dictionary<string, string?> { ["Preview:CacheDir"] = _dir };
        if (maxMb is not null) values["Preview:CacheMaxMb"] = maxMb.ToString();
        return new PreviewCache(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Key_changes_with_mtime_size_path_and_kind_but_not_server_case()
    {
        var k = PreviewCache.Key("SPJ", "/a/b.docx", 100, 5, "pdf");
        Assert.Equal(k, PreviewCache.Key("spj", "/a/b.docx", 100, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 101, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 100, 6, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/c.docx", 100, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 100, 5, "xlsx"));
        Assert.NotEqual(k, PreviewCache.Key("krw", "/a/b.docx", 100, 5, "pdf"));
    }

    [Fact]
    public async Task Second_open_is_served_from_disk_without_converting_again()
    {
        var cache = Cache();
        var runs = 0;
        Task<byte[]> Convert(CancellationToken _) { runs++; return Task.FromResult(new byte[] { 1, 2, 3 }); }
        var key = PreviewCache.Key("spj", "/a.docx", 1, 3, "pdf");
        var first = await cache.GetAsync(key, ".pdf", Convert, default);
        var second = await cache.GetAsync(key, ".pdf", Convert, default);
        Assert.Equal(first, second);
        Assert.Equal(1, runs);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(second));
    }

    [Fact]
    public async Task A_changed_file_converts_again()
    {
        var cache = Cache();
        var runs = 0;
        Task<byte[]> Convert(CancellationToken _) { runs++; return Task.FromResult(new byte[] { 9 }); }
        await cache.GetAsync(PreviewCache.Key("spj", "/a.docx", 1, 3, "pdf"), ".pdf", Convert, default);
        await cache.GetAsync(PreviewCache.Key("spj", "/a.docx", 2, 3, "pdf"), ".pdf", Convert, default);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Concurrent_opens_of_one_file_convert_once()
    {
        var cache = Cache();
        var runs = 0;
        async Task<byte[]> Convert(CancellationToken _) { Interlocked.Increment(ref runs); await Task.Delay(100); return [1]; }
        var key = PreviewCache.Key("spj", "/slow.docx", 1, 1, "pdf");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => cache.GetAsync(key, ".pdf", Convert, default)));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_failed_conversion_leaves_nothing_behind_and_is_retried()
    {
        var cache = Cache();
        var key = PreviewCache.Key("spj", "/bad.docx", 1, 1, "pdf");
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(key, ".pdf", _ => throw new InvalidOperationException(), default));
        Assert.Empty(Directory.GetFiles(_dir));
        var path = await cache.GetAsync(key, ".pdf", _ => Task.FromResult(new byte[] { 7 }), default);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Over_the_cap_the_least_recently_opened_entry_goes_first()
    {
        // 1 MB cap, three 600 KB entries: the oldest is evicted, the newest stays.
        var cache = Cache(maxMb: 1);
        var big = new byte[600 * 1024];
        var old = await cache.GetAsync(PreviewCache.Key("spj", "/1", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default);
        File.SetLastAccessTimeUtc(old, DateTime.UtcNow.AddHours(-3));
        var mid = await cache.GetAsync(PreviewCache.Key("spj", "/2", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default);
        File.SetLastAccessTimeUtc(mid, DateTime.UtcNow.AddHours(-2));
        PrivateReset(cache);   // the sweep runs at most once a minute
        var fresh = await cache.GetAsync(PreviewCache.Key("spj", "/3", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    private static void PrivateReset(PreviewCache cache)
        => typeof(PreviewCache).GetField("_lastSweep", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(cache, DateTime.MinValue);
}
