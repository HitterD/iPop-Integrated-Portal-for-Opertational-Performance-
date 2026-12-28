using System.Net;
using System.Text;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Files performance (audit item 62, group 5): the listing cache and its invalidation, the batched audit queue, DSM paging,
/// the signed download/preview URLs and the ETag.
public class FilesSpeedTests
{
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid();
    private static SynoListPage Page(params string[] names) =>
        new(names.Select(n => new SynoItem(n, "/s/" + n, false, 1, 1)).ToList(), names.Length, names.Length);

    // ── F-5: the short per-user listing cache ──────────────────────────────

    [Fact]
    public void Cache_keeps_a_page_for_its_ttl_per_user_and_then_drops_it()
    {
        var now = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        var cache = new FilesListCache(() => now) { Ttl = TimeSpan.FromSeconds(20) };
        Assert.True(cache.Set(Alice, "spj", "/s/docs", 0, 500, Page("a"), cache.Generation));

        Assert.True(cache.TryGet(Alice, "SPJ", "/s/docs/", 0, 500, out var hit));   // same folder, however it is spelled
        Assert.Equal("a", hit.Items[0].Name);
        Assert.False(cache.TryGet(Bob, "spj", "/s/docs", 0, 500, out _), "another person's NAS rights are never shared");
        Assert.False(cache.TryGet(Alice, "krw", "/s/docs", 0, 500, out _));
        Assert.False(cache.TryGet(Alice, "spj", "/s/docs", 500, 500, out _), "another page is another entry");

        now = now.AddSeconds(21);
        Assert.False(cache.TryGet(Alice, "spj", "/s/docs", 0, 500, out _));
    }

    [Fact]
    public void A_change_drops_the_folder_everything_below_it_and_its_parent_for_every_user()
    {
        var cache = new FilesListCache();
        foreach (var u in new[] { Alice, Bob })
            foreach (var p in new[] { "/s", "/s/a", "/s/a/deep", "/s/b", "/t" })
                cache.Set(u, "spj", p, 0, 500, Page("x"), cache.Generation);
        cache.Set(Alice, "krw", "/s/a", 0, 500, Page("x"), cache.Generation);

        cache.Invalidate("spj", "/s/a");

        foreach (var u in new[] { Alice, Bob })
        {
            Assert.False(cache.TryGet(u, "spj", "/s/a", 0, 500, out _));
            Assert.False(cache.TryGet(u, "spj", "/s/a/deep", 0, 500, out _));
            Assert.False(cache.TryGet(u, "spj", "/s", 0, 500, out _), "the parent shows the folder's modified time");
            Assert.True(cache.TryGet(u, "spj", "/s/b", 0, 500, out _), "a sibling is untouched");
            Assert.True(cache.TryGet(u, "spj", "/t", 0, 500, out _));
        }
        Assert.True(cache.TryGet(Alice, "krw", "/s/a", 0, 500, out _), "another site is untouched");

        cache.Invalidate("spj", FilesRealtime.Wildcard);
        Assert.False(cache.TryGet(Alice, "spj", "/t", 0, 500, out _));
        Assert.True(cache.TryGet(Alice, "krw", "/s/a", 0, 500, out _));
    }

    [Fact]
    public void A_listing_read_before_a_write_is_not_kept_after_it()
    {
        var cache = new FilesListCache();
        var before = cache.Generation;          // the NAS is asked now …
        cache.Invalidate("spj", "/s");          // … a write lands while it answers …
        Assert.False(cache.Set(Alice, "spj", "/s", 0, 500, Page("old"), before));   // … so the old answer is dropped
        Assert.False(cache.TryGet(Alice, "spj", "/s", 0, 500, out _));
    }

    [Fact]
    public void After_any_write_the_person_loses_their_cached_listings()
    {
        var cache = new FilesListCache();
        cache.Set(Alice, "spj", "/s", 0, 500, Page("x"), cache.Generation);
        cache.Set(Bob, "spj", "/s", 0, 500, Page("x"), cache.Generation);
        cache.InvalidateUser(Alice);
        Assert.False(cache.TryGet(Alice, "spj", "/s", 0, 500, out _));
        Assert.True(cache.TryGet(Bob, "spj", "/s", 0, 500, out _));
    }

    private sealed class Silent : IRealtime
    {
        public readonly List<(string Evt, object? Payload)> Sent = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) { Sent.Add((evt, payload)); return Task.CompletedTask; }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void The_shared_cache_starts_with_its_real_lifetime()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), FilesListCache.Shared.Ttl);   // a static-initialisation order slip once made it 0
    }

    [Fact]
    public async Task The_existing_push_paths_clear_the_shared_cache_before_clients_refetch()
    {
        var shared = FilesListCache.Shared;
        shared.Clear();
        shared.Set(Alice, "jtb", "/proj/2026", 0, 500, Page("x"), shared.Generation);
        shared.Set(Alice, "jtb", "/other", 0, 500, Page("x"), shared.Generation);
        var rt = new Silent();

        await FilesRealtime.PushAsync(rt, "JTB", ["/proj/2026/"]);

        Assert.False(shared.TryGet(Alice, "jtb", "/proj/2026", 0, 500, out _));
        Assert.True(shared.TryGet(Alice, "jtb", "/other", 0, 500, out _));
        Assert.Single(rt.Sent);
        shared.Clear();
    }

    private sealed class CountingFiles : IFileAccessService
    {
        public int Calls;
        public Func<int, int, SynoListPage> Next = (o, l) => Page("a");
        public Task<SynoListPage> ListFolderPageAsync(Guid userId, string server, string path, int offset, int limit, CancellationToken ct)
        { Calls++; return Task.FromResult(Next(offset, limit)); }
        // Everything else is not used by the page endpoint.
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid u, string s, string n, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid u, string n, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid u, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearCredentialAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> DownloadAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsync(Guid u, string s, string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(Guid u, string s, string p, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(Guid u, string s, string f, string n, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid u, string s, string p, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(Guid u, string s, IEnumerable<string> p, string d, bool r, bool o, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid u, string s, string p, string? pw, int? e, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid u, string s, string? p, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(Guid u, string s, string i, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid u, string s, CancellationToken ct) => throw new NotSupportedException();
        public void DropSession(Guid u, string s) { }
        public void DropAllSessions(Guid u) { }
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
        public Task<Stream> DownloadAsServiceAsync(string p, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsServiceAsync(string d, string f, Stream c, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Opening_the_same_folder_twice_asks_the_NAS_once_until_a_write_or_a_refresh()
    {
        var cache = new FilesListCache();
        var files = new CountingFiles();

        await FilePageEndpoints.ListAsync(cache, Alice, "spj", "/s/docs", 0, 500, fresh: false, files, default);
        await FilePageEndpoints.ListAsync(cache, Alice, "spj", "/s/docs", 0, 500, fresh: false, files, default);
        Assert.Equal(1, files.Calls);

        await FilePageEndpoints.ListAsync(cache, Alice, "spj", "/s/docs", 0, 500, fresh: true, files, default);   // Refresh button
        Assert.Equal(2, files.Calls);

        cache.Invalidate("spj", "/s/docs");                                                                       // someone uploaded
        await FilePageEndpoints.ListAsync(cache, Alice, "spj", "/s/docs", 0, 500, fresh: false, files, default);
        Assert.Equal(3, files.Calls);
    }

    [Fact]
    public void The_page_never_lists_the_recycle_folder_but_the_bin_listing_keeps_its_own_entries()
    {
        var page = new SynoListPage([new SynoItem("a.txt", "/s/a.txt", false, 1, 1), new SynoItem("#recycle", "/s/#recycle", true, 0, 1)], 2, 2);
        Assert.Equal(["a.txt"], FilePageEndpoints.Shape(page, "/s").Items.Select(i => i.Name));
        Assert.Equal(2, FilePageEndpoints.Shape(page, "/s/#recycle").Items.Count);
        var shaped = FilePageEndpoints.Shape(page, "/s");
        Assert.Equal(2, shaped.NextOffset);   // the walk counts what DSM sent, not what was shown
        Assert.False(shaped.HasMore);
    }

    // ── F-1 server side: DSM paging ─────────────────────────────────────────

    [Fact]
    public void A_page_ends_the_walk_when_nothing_is_left_or_nothing_came()
    {
        var all = Enumerable.Range(0, 1200).Select(i => new SynoItem($"f{i}", $"/s/f{i}", false, 1, 1)).ToList();
        var p1 = SynoListPage.Slice(all, 0, 500);
        var p3 = SynoListPage.Slice(all, 1000, 500);
        Assert.Equal((500, 1200, 500, true), (p1.Items.Count, p1.Total, p1.NextOffset, p1.HasMore));
        Assert.Equal((200, 1200, 1200, false), (p3.Items.Count, p3.Total, p3.NextOffset, p3.HasMore));
        Assert.False(new SynoListPage([], 9999, 0).HasMore, "an empty page never loops");
    }

    private sealed class Capture(string json) : HttpMessageHandler
    {
        public readonly List<string> Urls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Urls.Add(req.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task The_gateway_asks_DSM_for_one_page_in_name_order_without_real_path()
    {
        var json = """{"success":true,"data":{"total":5000,"offset":500,"files":[{"name":"b.txt","path":"/s/b.txt","isdir":false,"additional":{"size":12,"time":{"mtime":1700000000}}},{"name":"sub","path":"/s/sub","isdir":true,"additional":{"size":0,"time":{"mtime":1700000100}}}]}}""";
        var handler = new Capture(json);
        var gw = new HttpSynologyGateway(new HttpClient(handler), new ConfigurationBuilder().Build());

        var page = await gw.ListFolderPageAsync("spj", "sid", "/s", 500, 500, default);

        Assert.Equal(5000, page.Total);
        Assert.Equal(502, page.NextOffset);
        Assert.True(page.HasMore);
        Assert.Equal(new SynoItem("b.txt", "/s/b.txt", false, 12, 1700000000), page.Items[0]);
        var url = Uri.UnescapeDataString(handler.Urls.Single());
        Assert.Contains("offset=500", url);
        Assert.Contains("limit=500", url);
        Assert.Contains("sort_by=name", url);
        Assert.DoesNotContain("real_path", url);   // F-8
        Assert.Contains("[\"size\",\"time\",\"owner\"]", url);   // owner + created feed the optional columns (item 62 U-3)
    }

    [Fact]
    public async Task The_whole_folder_listing_no_longer_asks_for_real_path_either()
    {
        var handler = new Capture("""{"success":true,"data":{"files":[]}}""");
        var gw = new HttpSynologyGateway(new HttpClient(handler), new ConfigurationBuilder().Build());
        await gw.ListFolderAsync("spj", "sid", "/s", default);
        Assert.DoesNotContain("real_path", Uri.UnescapeDataString(handler.Urls.Single()));
    }

    [Fact]
    public async Task The_service_pages_on_the_NAS_when_the_gateway_can_and_slices_when_it_cannot()
    {
        using var tdb = new TestDb();
        var user = tdb.AddUser("90100");
        var paged = new HttpSynologyGateway(new HttpClient(new Capture("""{"success":true,"data":{"total":3,"offset":0,"files":[{"name":"a","path":"/s/a","isdir":false}]}}""")), new ConfigurationBuilder().Build());
        var svc = new FileAccessService(tdb.Db, new SlicingGateway(paged), new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<FileAccessService>.Instance);
        var (ok, _) = await svc.SetCredentialAsync(user.Id, "spj", "alice", "pw", default);
        Assert.True(ok);
        var page = await svc.ListFolderPageAsync(user.Id, "spj", "/s", 0, 1, default);
        Assert.Equal((1, 3, 1, true), (page.Items.Count, page.Total, page.NextOffset, page.HasMore));

        var plain = new PlainGateway();
        var svc2 = new FileAccessService(tdb.Db, plain, new EphemeralDataProtectionProvider(), new ConfigurationBuilder().Build(), NullLogger<FileAccessService>.Instance);
        await svc2.SetCredentialAsync(user.Id, "spj", "alice", "pw", default);
        var cut = await svc2.ListFolderPageAsync(user.Id, "spj", "/s", 2, 2, default);
        Assert.Equal(["f2", "f3"], cut.Items.Select(i => i.Name));
        Assert.Equal(5, cut.Total);
    }

    private class PlainGateway : ISynologyGateway
    {
        public virtual Task<string> AuthAsync(string server, string username, string password, CancellationToken ct) => Task.FromResult("sid");
        public Task<IReadOnlyList<string>> ListSharesAsync(string server, string sid, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["/s"]);
        public virtual Task<IReadOnlyList<SynoItem>> ListFolderAsync(string server, string sid, string path, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SynoItem>>(Enumerable.Range(0, 5).Select(i => new SynoItem($"f{i}", $"/s/f{i}", false, 1, 1)).ToList());
        public Task<Stream> DownloadAsync(string server, string sid, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsync(string server, string sid, string dir, string filename, Stream content, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(string server, string sid, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(string server, string sid, string path, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(string server, string sid, string folderPath, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(string server, string sid, string path, string? password, int? expiresInDays, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(string server, string sid, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(string server, string sid, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(string server, string sid, CancellationToken ct) => throw new NotSupportedException();
    }

    /// A gateway that is also paged: sign-in is stubbed, listing goes to the real HTTP gateway over the fake handler.
    private sealed class SlicingGateway(HttpSynologyGateway real) : PlainGateway, IPagedSynologyGateway
    {
        public Task<SynoListPage> ListFolderPageAsync(string server, string sid, string path, int offset, int limit, CancellationToken ct) =>
            real.ListFolderPageAsync(server, sid, path, offset, limit, ct);
    }

    // ── F-3: audit rows are queued and saved in batches ─────────────────────

    private static (FileAuditQueue Queue, FileAuditWriter Writer, TestDb Db, Func<int> Opened) AuditSetup(
        Func<int, bool>? failOn = null, TimeProvider? time = null, Action? onSaveScopeClosed = null)
    {
        var tdb = new TestDb();
        var opened = 0;
        var services = new ServiceCollection();
        services.AddScoped<IPopDbContext>(_ =>
        {
            var n = ++opened;
            if (failOn?.Invoke(n) == true) throw new InvalidOperationException("database is down");
            return new IPopDbContext(tdb.Options);
        });
        var q = new FileAuditQueue();
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        if (onSaveScopeClosed is not null) scopes = new ClosingScopeFactory(scopes, onSaveScopeClosed);
        var w = new FileAuditWriter(q, scopes, NullLogger<FileAuditWriter>.Instance)
        { RetryDelay = TimeSpan.FromMilliseconds(5), Time = time ?? TimeProvider.System };
        return (q, w, tdb, () => opened);
    }

    private static AuditLog Row(int i) => new() { ActorNik = "90001", Action = "files.list", Entity = "File", EntityId = $"spj:/s/{i}", CreatedAt = DateTime.UtcNow };

    [Fact]
    public async Task Every_audit_row_is_kept_and_a_burst_costs_few_saves()
    {
        var (queue, writer, tdb, opened) = AuditSetup();
        using var _ = tdb;
        for (var i = 0; i < 450; i++) queue.Enqueue(Row(i));

        await writer.DrainAsync();

        Assert.Equal(450, tdb.Verify().AuditLogs.Count(a => a.Action == "files.list"));
        Assert.Equal(450, tdb.Verify().AuditLogs.Select(a => a.EntityId).Distinct().Count());
        Assert.Equal(3, opened());   // 200 + 200 + 50: three saves, not 450
    }

    [Fact]
    public async Task A_failed_save_is_retried_and_loses_nothing()
    {
        var (queue, writer, tdb, opened) = AuditSetup(failOn: n => n <= 2);
        using var _ = tdb;
        for (var i = 0; i < 5; i++) queue.Enqueue(Row(i));

        await writer.DrainAsync();

        Assert.Equal(5, tdb.Verify().AuditLogs.Count(a => a.Action == "files.list"));
        Assert.Equal(3, opened());
    }

    /// <summary>Fake clock that tells the test when the worker has started waiting out the batch window.</summary>
    private sealed class TimerSignalClock(SemaphoreSlim timerCreated) : Microsoft.Extensions.Time.Testing.FakeTimeProvider
    {
        public override System.Threading.ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            timerCreated.Release();
            return timer;
        }
    }

    /// <summary>Scope factory that tells the test each time a save scope is closed, i.e. the save is finished.</summary>
    private sealed class ClosingScopeFactory(IServiceScopeFactory inner, Action closed) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), closed);

        private sealed class Scope(IServiceScope inner, Action closed) : IServiceScope
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose() { inner.Dispose(); closed(); }
        }
    }

    [Fact]
    public async Task A_worker_that_runs_saves_queued_rows_and_flushes_the_rest_on_stop()
    {
        // No wall-clock wait: the batch window runs on a fake clock and the test waits for explicit signals.
        // The 30 s limit below is only a hang guard; it never decides the outcome.
        var guard = TimeSpan.FromSeconds(30);
        var timerCreated = new SemaphoreSlim(0);
        var saveClosed = new SemaphoreSlim(0);
        var clock = new TimerSignalClock(timerCreated);
        var (queue, writer, tdb, _) = AuditSetup(time: clock, onSaveScopeClosed: () => saveClosed.Release());
        using var _tdb = tdb;
        await writer.StartAsync(default);
        for (var i = 0; i < 10; i++) queue.Enqueue(Row(i));

        Assert.True(await timerCreated.WaitAsync(guard), "the worker never started its batch window");
        clock.Advance(FileAuditWriter.BatchWindow);
        Assert.True(await saveClosed.WaitAsync(guard), "the worker never finished saving the batch");
        Assert.Equal(10, tdb.Verify().AuditLogs.Count());

        for (var i = 10; i < 15; i++) queue.Enqueue(Row(i));
        await writer.StopAsync(default);
        Assert.Equal(15, tdb.Verify().AuditLogs.Count());
    }

    // ── B-6 / F-7: signed URLs, names and ETags ─────────────────────────────

    [Fact]
    public void A_ticket_round_trips_and_a_forged_or_expired_one_is_refused()
    {
        var dp = new EphemeralDataProtectionProvider();
        var grant = new FileTicketEndpoints.Grant('d', Alice, "spj", "/s/Laporan Mei – 報告.pdf", 300_000_000, 1_700_000_000);
        var ticket = FileTicketEndpoints.Protect(dp, grant);
        Assert.Equal(grant, FileTicketEndpoints.Unprotect(dp, ticket));
        Assert.Null(FileTicketEndpoints.Unprotect(dp, ticket + "x"));
        Assert.Null(FileTicketEndpoints.Unprotect(dp, "not-a-ticket"));
        Assert.Null(FileTicketEndpoints.Unprotect(new EphemeralDataProtectionProvider(), ticket));
        Assert.Null(FileTicketEndpoints.Unprotect(dp, null));
    }

    [Theory]
    [InlineData("Laporan Mei.pdf")]
    [InlineData("Laporan Bulan Mei – ñ 報告 (final).pdf")]
    [InlineData("a\"b\\c;d,e.txt")]
    [InlineData("emoji 😀.docx")]
    public void Content_Disposition_carries_the_real_name_for_any_file_name(string name)
    {
        var header = FileTicketEndpoints.Disposition("attachment", name);
        Assert.StartsWith("attachment;", header);
        Assert.All(header, c => Assert.True(c is >= ' ' and < '\u007f', "the header itself is plain ASCII"));
        // RFC 6266: filename* = UTF-8''percent-encoded real name; a client that reads it gets the name back.
        var star = header[(header.IndexOf("filename*=UTF-8''", StringComparison.OrdinalIgnoreCase) + "filename*=UTF-8''".Length)..];
        star = star.Split(';')[0];
        Assert.Equal(FileTicketEndpoints.SafeName(name), Uri.UnescapeDataString(star));
        var fallback = header[(header.IndexOf("filename=\"", StringComparison.Ordinal) + 10)..];
        fallback = fallback[..fallback.IndexOf('"')];
        Assert.DoesNotContain('\\', fallback);
        Assert.Equal(Path.GetExtension(name), Path.GetExtension(fallback));
    }

    [Fact]
    public void Only_pictures_and_pdf_are_shown_in_place_and_only_office_files_are_converted()
    {
        Assert.Equal("application/pdf", FileTicketEndpoints.InlineMime("a.PDF"));
        Assert.Equal("image/png", FileTicketEndpoints.InlineMime("a.png"));
        Assert.Null(FileTicketEndpoints.InlineMime("a.html"));
        Assert.Null(FileTicketEndpoints.InlineMime("a.exe"));
        Assert.True(FileTicketEndpoints.IsConvertible("a.docx"));
        Assert.True(FileTicketEndpoints.IsConvertible("a.pptx"));
        Assert.False(FileTicketEndpoints.IsConvertible("a.xlsx"));
    }

    [Fact]
    public void The_etag_follows_mtime_and_size_and_answers_if_none_match()
    {
        Assert.Null(FileHttpCache.ETag(null, 5));
        Assert.Null(FileHttpCache.ETag(0, 5));
        var tag = FileHttpCache.ETag(1_700_000_000, 4096)!;
        Assert.NotEqual(tag, FileHttpCache.ETag(1_700_000_001, 4096));   // the file was saved again
        Assert.NotEqual(tag, FileHttpCache.ETag(1_700_000_000, 4097));

        var http = new DefaultHttpContext();
        Assert.False(FileHttpCache.NotModified(http, 1_700_000_000, 4096), "first visit: no validator from the browser");
        Assert.Equal(tag, http.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=0, must-revalidate", http.Response.Headers.CacheControl.ToString());

        var again = new DefaultHttpContext();
        again.Request.Headers.IfNoneMatch = tag;
        Assert.True(FileHttpCache.NotModified(again, 1_700_000_000, 4096));
        var changed = new DefaultHttpContext();
        changed.Request.Headers.IfNoneMatch = tag;
        Assert.False(FileHttpCache.NotModified(changed, 1_700_000_999, 4096));
        var noVersion = new DefaultHttpContext();
        noVersion.Request.Headers.IfNoneMatch = "*";
        Assert.False(FileHttpCache.NotModified(noVersion, null, null), "no mtime from the caller: never answered from a tag");
    }

    // ── Web: the listing's etag and the signed-link client ──────────────────

    [Fact]
    public void The_listing_etag_is_stable_across_sessions_and_moves_when_the_folder_changes()
    {
        var a = new List<IPop.Web.Services.SynoItemDto> { new("a.txt", "/s/a.txt", false, 10, 1000), new("sub", "/s/sub", true, 0, 2000) };
        var same = new List<IPop.Web.Services.SynoItemDto> { new("a.txt", "/s/a.txt", false, 10, 1000), new("sub", "/s/sub", true, 0, 2000) };
        var etag = IPop.Web.Services.FileState.Etag(a);
        Assert.Equal(etag, IPop.Web.Services.FileState.Etag(same));
        Assert.StartsWith("2-7d0-", etag);   // entry count, then the newest mtime (2000 = 0x7d0)
        Assert.Equal("2-7d0-b7bb4b7315f01535", etag);   // fixed: it is saved in the browser and compared after a reload

        Assert.NotEqual(etag, IPop.Web.Services.FileState.Etag([.. a, new("b.txt", "/s/b.txt", false, 1, 100)]));
        Assert.NotEqual(etag, IPop.Web.Services.FileState.Etag([a[0] with { Size = 11 }, a[1]]));
        Assert.NotEqual(etag, IPop.Web.Services.FileState.Etag([a[0] with { Name = "a2.txt" }, a[1]]));
        Assert.NotEqual(etag, IPop.Web.Services.FileState.Etag([a[0], a[1] with { Mtime = 2001 }]));
        Assert.Equal("0-0-cbf29ce484222325", IPop.Web.Services.FileState.Etag([]));
    }

    private sealed class Ticketing(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public string? Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Sent = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static (IPop.Web.Services.AuthState Auth, HttpClient Http) WebClient(HttpMessageHandler h)
    {
        var http = new HttpClient(h) { BaseAddress = new Uri("https://ipop.example/") };
        using var ctx = new Bunit.BunitContext();
        return (new IPop.Web.Services.AuthState(http, ctx.JSInterop.JSRuntime), http);
    }

    [Fact]
    public async Task The_page_gets_an_absolute_signed_url_or_the_servers_own_message()
    {
        var ok = new Ticketing(HttpStatusCode.OK, """{"url":"/api/files/get/TICKET/Laporan.pdf","mime":"application/pdf","expiresAt":"2026-12-16T10:00:00Z"}""");
        var (auth, http) = WebClient(ok);
        var link = await IPop.Web.Services.FileLinks.GetAsync(auth, http, "spj", "/s/Laporan.pdf", IPop.Web.Services.FileLinks.Download, 123, 456);
        Assert.Equal("https://ipop.example/api/files/get/TICKET/Laporan.pdf", link.Url);
        Assert.Contains("\"kind\":\"download\"", ok.Sent);
        Assert.Contains("\"mtime\":456", ok.Sent);

        var refused = new Ticketing(HttpStatusCode.UnsupportedMediaType, """{"code":"not_viewable","message":"This kind of file can't be previewed here. Download it instead."}""");
        (auth, http) = WebClient(refused);
        link = await IPop.Web.Services.FileLinks.GetAsync(auth, http, "spj", "/s/x.exe", IPop.Web.Services.FileLinks.Inline);
        Assert.Null(link.Url);
        Assert.Equal(415, link.Status);
        Assert.Equal("This kind of file can't be previewed here. Download it instead.", link.Message);
    }

    // ── PR #35 review fixes ─────────────────────────────────────────────────

    [Fact]
    public void A_folder_that_changes_between_pages_never_lists_a_path_twice()
    {
        var acc = new IPop.Web.Services.FolderAccumulator();
        acc.Add([new("a", "/s/a", false, 1, 1), new("b", "/s/b", false, 1, 1)]);
        // The next page starts one entry early (an upload shifted the offsets): "b" comes again, newer.
        acc.Add([new("b", "/s/b", false, 2, 9), new("c", "/s/c", false, 1, 1)]);
        Assert.Equal(["/s/a", "/s/b", "/s/c"], acc.Items.Select(i => i.Path));
        Assert.Equal(2, acc.Items[1].Size);   // the newest copy wins, in the first one's place

        var old = IPop.Web.Services.FolderAccumulator.Dedupe([new("x", "/s/x", false, 1, 1), new("x", "/s/x", false, 5, 1)]);
        Assert.Single(old);
        Assert.Equal(5, old[0].Size);
    }

    [Fact]
    public async Task A_full_audit_queue_is_never_a_dropped_row_the_request_saves_it_itself()
    {
        using var tdb = new TestDb();
        var queue = new FileAuditQueue(capacity: 1);
        var services = new ServiceCollection().AddSingleton(queue).AddScoped<IPopDbContext>(_ => new IPopDbContext(tdb.Options)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        await FileEndpoints.QueueAudit(http, "files.list", "spj:/a");   // fits: queued
        await FileEndpoints.QueueAudit(http, "files.list", "spj:/b");   // queue full: written now

        Assert.Equal(["spj:/b"], tdb.Verify().AuditLogs.Select(a => a.EntityId).ToList());
        Assert.True(queue.Reader.TryRead(out var queued));
        Assert.Equal("spj:/a", queued!.EntityId);
        Assert.True(queue.TryEnqueue(queued), "a drained queue takes rows again");
    }

    [Theory]
    [InlineData("/api/files/get/CfDJ8abc/Laporan.pdf", true)]
    [InlineData("/api/media/view/TICKET/a.pdf", true)]
    [InlineData("/api/files/page", false)]
    public void Signed_urls_never_reach_the_slow_request_log(string path, bool excluded) =>
        Assert.Equal(excluded, IPop.Api.Diagnostics.SlowRequestLog.IsExcluded(new PathString(path)));

    [Fact]
    public void A_zip_waits_for_one_download_by_its_owner_and_old_ones_are_cleaned_up()
    {
        var now = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        var store = new BulkZipStore(() => now);
        string Make() { var p = Path.Combine(Path.GetTempPath(), "ipop-test-" + Guid.NewGuid().ToString("N") + ".zip"); File.WriteAllText(p, "zip"); return p; }
        var a = Make(); var b = Make(); var c = Make();
        var ia = store.Add(Alice, a, "a.zip"); var ib = store.Add(Alice, b, "b.zip");
        Assert.Null(store.Take(Bob, ib));                    // not someone else's
        var ic = store.Add(Alice, c, "c.zip");               // a third replaces the oldest
        Assert.False(File.Exists(a));
        Assert.Null(store.Take(Alice, ia));
        var taken = store.Take(Alice, ib);
        Assert.NotNull(taken);
        Assert.Equal("b.zip", taken!.Value.Name);
        taken.Value.Stream.Dispose();
        Assert.False(File.Exists(b), "deleted once sent");
        Assert.Null(store.Take(Alice, ib));                  // once
        now = now.AddMinutes(11);
        Assert.Null(store.Take(Alice, ic));                  // expired
        Assert.False(File.Exists(c));
    }

    [Fact]
    public void A_bulk_ticket_round_trips_and_the_cache_is_bounded_by_rows()
    {
        var dp = new EphemeralDataProtectionProvider();
        var g = new FileTicketEndpoints.Grant('z', Alice, "", "abc123", 0, 0);
        Assert.Equal(g, FileTicketEndpoints.Unprotect(dp, FileTicketEndpoints.Protect(dp, g)));

        var cache = new FilesListCache();
        var big = new SynoListPage(Enumerable.Range(0, 3000).Select(i => new SynoItem($"f{i}", $"/s/f{i}", false, 1, 1)).ToList(), 3000, 3000);
        for (var i = 0; i < 120; i++) cache.Set(Alice, "spj", $"/s/{i}", 0, 3000, big, cache.Generation);
        Assert.True(cache.Count * 3000 <= 150_000 + 3000, $"{cache.Count} pages of 3000 rows kept");
    }

    // ── PR #35 re-review: zip disk limits ───────────────────────────────────

    [Fact]
    public void Zip_builds_are_limited_per_person_in_total_and_by_disk_budget()
    {
        var store = new BulkZipStore(maxBuilds: 2, diskBudget: 3L * FileBulkZip.MaxBytes);
        var carol = Guid.NewGuid();
        using var a = store.TryBegin(Alice, out var why);
        Assert.NotNull(a);
        Assert.Null(store.TryBegin(Alice, out why));
        Assert.Equal(ZipAdmission.UserBusy, why);                 // a second build for the same person at once
        using var b = store.TryBegin(Bob, out why);
        Assert.NotNull(b);
        Assert.Null(store.TryBegin(carol, out why));
        Assert.Equal(ZipAdmission.ServerBusy, why);               // only two at a time on the API
        a!.Dispose();
        using var again = store.TryBegin(Alice, out why);         // a finished build frees its place (dispose twice is harmless)
        a.Dispose();
        Assert.NotNull(again);
        Assert.Equal(StatusOf(FileBulkZip.Refusal(ZipAdmission.UserBusy)), 429);
        Assert.Equal(StatusOf(FileBulkZip.Refusal(ZipAdmission.OutOfSpace)), 503);

        // Disk budget: zips waiting count against it, each running build is assumed to reach the limit.
        var tight = new BulkZipStore(maxBuilds: 5, diskBudget: 2L * FileBulkZip.MaxBytes);
        var big = Path.Combine(Path.GetTempPath(), "ipop-test-" + Guid.NewGuid().ToString("N") + ".zip");
        using (var f = File.Create(big)) f.SetLength(FileBulkZip.MaxBytes / 2);
        tight.Add(Alice, big, "big.zip");
        using var first = tight.TryBegin(Bob, out why);           // 0.5 + 1 build x 1 = 1.5 of 2 units
        Assert.NotNull(first);
        Assert.Null(tight.TryBegin(carol, out why));              // 0.5 + 2 x 1 = 2.5 > 2
        Assert.Equal(ZipAdmission.OutOfSpace, why);
        tight.Take(Alice, tight.Add(Alice, big, "again.zip"))?.Stream.Dispose();
    }

    private static int StatusOf(IResult r) => ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)r).StatusCode ?? 200;

    [Fact]
    public void A_head_request_does_not_use_up_the_zip_and_orphans_are_swept()
    {
        var now = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        var store = new BulkZipStore(() => now);
        var dir = Path.Combine(Path.GetTempPath(), "ipop-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var kept = Path.Combine(dir, "ipop-bulk-kept.zip"); File.WriteAllText(kept, "12345");
            var id = store.Add(Alice, kept, "k.zip");
            Assert.Equal(("k.zip", 5L), store.Peek(Alice, id));       // HEAD: name and size, zip stays
            Assert.Equal(("k.zip", 5L), store.Peek(Alice, id));
            Assert.Null(store.Peek(Bob, id));

            var orphan = Path.Combine(dir, "ipop-bulk-orphan.zip"); File.WriteAllText(orphan, "x");
            var unrelated = Path.Combine(dir, "report.zip"); File.WriteAllText(unrelated, "x");
            File.SetLastWriteTimeUtc(orphan, now.AddHours(-2)); File.SetLastWriteTimeUtc(kept, now.AddHours(-2));
            store.Sweep(dir);
            Assert.False(File.Exists(orphan), "left by a crash or restart");
            Assert.True(File.Exists(kept), "a zip somebody is waiting for stays");
            Assert.True(File.Exists(unrelated));

            now = now.AddMinutes(11);
            store.Sweep(dir);
            Assert.False(File.Exists(kept), "expired and never claimed");
        }
        finally { Directory.Delete(dir, true); }
    }
}
