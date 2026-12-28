using IPop.Infrastructure.Files;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

/// <summary>Files audit item 62 (F-7): converted previews are cached on disk by server + path + mtime + size, behind limits.</summary>
public sealed class PreviewCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipop-preview-cache-test-" + Guid.NewGuid().ToString("N"));

    private PreviewCache Cache(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?> { ["Preview:CacheDir"] = _dir };
        foreach (var (k, v) in extra) values["Preview:" + k] = v;
        return new PreviewCache(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static async Task<(string Path, byte[] Bytes)> Read(Task<FileStream> opened)
    {
        await using var s = await opened;
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return (s.Name, ms.ToArray());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Key_changes_with_mtime_size_path_kind_and_owner_but_not_server_case()
    {
        var k = PreviewCache.Key("SPJ", "/a/b.docx", 100, 5, "pdf");
        Assert.Equal(k, PreviewCache.Key("spj", "/a/b.docx", 100, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 101, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 100, 6, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/c.docx", 100, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 100, 5, "xlsx"));
        Assert.NotEqual(k, PreviewCache.Key("krw", "/a/b.docx", 100, 5, "pdf"));
        Assert.NotEqual(k, PreviewCache.Key("spj", "/a/b.docx", 100, 5, "pdf", "user1"));
        Assert.NotEqual(PreviewCache.Key("spj", "/home/x.docx", 1, 1, "pdf", "user1"), PreviewCache.Key("spj", "/home/x.docx", 1, 1, "pdf", "user2"));
    }

    [Theory]
    [InlineData("/home", true)]
    [InlineData("/home/x.docx", true)]
    [InlineData("/HOME/sub/x.docx", true)]
    [InlineData("/homes/x.docx", false)]
    [InlineData("/team/home/x.docx", false)]
    [InlineData("/Finance/x.docx", false)]
    public void Only_home_paths_are_per_user(string path, bool perUser) => Assert.Equal(perUser, PreviewCache.IsPerUserPath(path));

    [Fact]
    public async Task Second_open_is_served_from_disk_without_converting_again()
    {
        var cache = Cache();
        var runs = 0;
        Task<byte[]> Convert(CancellationToken _) { runs++; return Task.FromResult(new byte[] { 1, 2, 3 }); }
        var key = PreviewCache.Key("spj", "/a.docx", 1, 3, "pdf");
        var first = await Read(cache.OpenAsync(key, ".pdf", Convert, default));
        var second = await Read(cache.OpenAsync(key, ".pdf", Convert, default));
        Assert.Equal(first.Path, second.Path);
        Assert.Equal(1, runs);
        Assert.Equal(new byte[] { 1, 2, 3 }, second.Bytes);
    }

    [Fact]
    public async Task A_changed_file_converts_again()
    {
        var cache = Cache();
        var runs = 0;
        Task<byte[]> Convert(CancellationToken _) { runs++; return Task.FromResult(new byte[] { 9 }); }
        await Read(cache.OpenAsync(PreviewCache.Key("spj", "/a.docx", 1, 3, "pdf"), ".pdf", Convert, default));
        await Read(cache.OpenAsync(PreviewCache.Key("spj", "/a.docx", 2, 3, "pdf"), ".pdf", Convert, default));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Concurrent_opens_of_one_file_convert_once()
    {
        var cache = Cache();
        var runs = 0;
        async Task<byte[]> Convert(CancellationToken _) { Interlocked.Increment(ref runs); await Task.Delay(100); return [1]; }
        var key = PreviewCache.Key("spj", "/slow.docx", 1, 1, "pdf");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Read(cache.OpenAsync(key, ".pdf", Convert, default))));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_failed_conversion_leaves_nothing_behind_and_is_retried()
    {
        var cache = Cache();
        var key = PreviewCache.Key("spj", "/bad.docx", 1, 1, "pdf");
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.OpenAsync(key, ".pdf", _ => throw new InvalidOperationException(), default));
        Assert.Empty(Directory.GetFiles(_dir));
        var ok = await Read(cache.OpenAsync(key, ".pdf", _ => Task.FromResult(new byte[] { 7 }), default));
        Assert.Equal(new byte[] { 7 }, ok.Bytes);
    }

    [Fact]
    public async Task Over_the_cap_the_least_recently_opened_entry_goes_first_even_in_a_burst()
    {
        // 1 MB cap, three 600 KB entries created back to back: the oldest is evicted, the newest stays.
        var cache = Cache(("CacheMaxMb", "1"));
        var big = new byte[600 * 1024];
        var old = (await Read(cache.OpenAsync(PreviewCache.Key("spj", "/1", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default))).Path;
        File.SetLastAccessTimeUtc(old, DateTime.UtcNow.AddHours(-3));
        var mid = (await Read(cache.OpenAsync(PreviewCache.Key("spj", "/2", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default))).Path;
        File.SetLastAccessTimeUtc(mid, DateTime.UtcNow.AddHours(-2));
        var fresh = (await Read(cache.OpenAsync(PreviewCache.Key("spj", "/3", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default))).Path;
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task Part_files_a_crash_left_behind_are_removed_once_they_are_old()
    {
        var cache = Cache();
        Directory.CreateDirectory(_dir);
        var stale = Path.Combine(_dir, "abc.pdf.deadbeef.part");
        var recent = Path.Combine(_dir, "def.pdf.cafe.part");
        File.WriteAllBytes(stale, [1]); File.WriteAllBytes(recent, [1]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-5));
        await Read(cache.OpenAsync(PreviewCache.Key("spj", "/x", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(new byte[] { 1 }), default));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(recent), "a part-file being written right now must stay");
    }

    [Fact]
    public async Task At_most_the_configured_number_of_conversions_run_at_once()
    {
        var cache = Cache(("MaxConcurrent", "2"));
        int running = 0, peak = 0;
        async Task<byte[]> Convert(CancellationToken _)
        {
            var now = Interlocked.Increment(ref running);
            int seen; while ((seen = Volatile.Read(ref peak)) < now && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(120);
            Interlocked.Decrement(ref running);
            return [1];
        }
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Read(cache.OpenAsync(PreviewCache.Key("spj", "/f" + i, 1, 1, "pdf"), ".pdf", Convert, default))));
        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task A_request_that_finds_every_slot_taken_gets_busy()
    {
        var cache = Cache(("MaxConcurrent", "1"), ("QueueWaitSeconds", "1"));
        var release = new TaskCompletionSource();
        var first = Read(cache.OpenAsync(PreviewCache.Key("spj", "/a", 1, 1, "pdf"), ".pdf", async _ => { await release.Task; return [1]; }, default));
        await Task.Delay(100);
        await Assert.ThrowsAsync<PreviewBusyException>(() => cache.OpenAsync(PreviewCache.Key("spj", "/b", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(new byte[] { 2 }), default));
        release.SetResult();
        await first;
    }

    [Fact]
    public async Task A_conversion_past_the_timeout_fails_but_keeps_its_slot_until_it_really_ends()
    {
        var cache = Cache(("MaxConcurrent", "1"), ("TimeoutSeconds", "1"));
        var stuck = new TaskCompletionSource();
        await Assert.ThrowsAsync<TimeoutException>(() => cache.OpenAsync(PreviewCache.Key("spj", "/stuck", 1, 1, "pdf"), ".pdf", async _ => { await stuck.Task; return [1]; }, default));
        Assert.Empty(Directory.GetFiles(_dir));

        var started = false;
        var second = Read(cache.OpenAsync(PreviewCache.Key("spj", "/next", 1, 1, "pdf"), ".pdf", _ => { started = true; return Task.FromResult(new byte[] { 2 }); }, default));
        await Task.Delay(300);
        Assert.False(started, "the stuck conversion still occupies the only slot (DevExpress cannot be cancelled)");
        stuck.SetResult();
        Assert.Equal(new byte[] { 2 }, (await second).Bytes);
    }

    [Fact]
    public async Task The_opened_stream_survives_the_entry_being_evicted()
    {
        var cache = Cache(("CacheMaxMb", "1"));
        var big = new byte[700 * 1024];
        await using var held = await cache.OpenAsync(PreviewCache.Key("spj", "/held", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default);
        File.SetLastAccessTimeUtc(held.Name, DateTime.UtcNow.AddHours(-9));
        await Read(cache.OpenAsync(PreviewCache.Key("spj", "/other", 1, 1, "pdf"), ".pdf", _ => Task.FromResult(big), default));
        Assert.False(File.Exists(held.Name));
        using var ms = new MemoryStream();
        await held.CopyToAsync(ms);
        Assert.Equal(big.Length, ms.Length);
    }

    [Fact]
    public async Task A_nearly_full_volume_is_not_written_but_the_preview_still_opens()
    {
        var cache = new PreviewCache(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Preview:CacheDir"] = _dir, ["Cache:MinFreeMb"] = "999999999" }).Build());
        Assert.Equal([1, 2, 3], (await Read(cache.OpenAsync("k", ".pdf", _ => Task.FromResult(new byte[] { 1, 2, 3 }), default))).Bytes);
        Assert.Empty(Directory.GetFiles(_dir));
    }
}
