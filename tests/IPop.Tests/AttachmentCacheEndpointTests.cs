using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Rbac;
using IPop.Application.Files;
using IPop.Application.Mail;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Attachments;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using IPop.Tests.NasConnect;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

/// Performance findings A7-A9: the real attachment and mail endpoints, the real NAS transport and a fake DSM on 127.0.0.1.
public sealed class AttachmentCacheEndpointTests(ITestOutputHelper output) : IDisposable
{
    private readonly TestDb _t = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-attep-" + Guid.NewGuid().ToString("N"));
    private string CacheDir => Path.Combine(_root, "cache");
    public void Dispose() { _t.Dispose(); try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static LoopbackNas Nas(int answerMs = 0) => new() { File = new byte[300_000], AnswerDelay = TimeSpan.FromMilliseconds(answerMs) };
    private string[] Copies() => Directory.Exists(CacheDir) ? Directory.GetFiles(CacheDir) : [];

    private Attachment AddAttachment(User uploader)
    {
        var a = new Attachment { Id = Guid.NewGuid(), Area = "news", FileName = "a.png", ContentType = "image/png", Size = 300_000,
            Sha256 = "x", StoragePath = "/ict/news/a.png", UploaderId = uploader.Id, CreatedAt = DateTime.UtcNow };
        _t.Db.Attachments.Add(a); _t.Db.SaveChanges();
        return a;
    }

    private (MailAttachment File, MailRecipient Me) AddMail(User from, User to, string path)
    {
        var mail = new Mail { Id = Guid.NewGuid(), SenderId = from.Id, Subject = "s", Body = "b" };
        var file = new MailAttachment { Id = Guid.NewGuid(), MailId = mail.Id, UploaderId = from.Id, FileName = "a.pdf", FileSize = 300_000,
            MimeType = "application/pdf", SynologyServer = "ict", SynologyPath = path, CreatedAt = DateTime.UtcNow };
        var me = new MailRecipient { Id = Guid.NewGuid(), MailId = mail.Id, UserId = to.Id, RecipientType = "to", Folder = "inbox" };
        _t.Db.AddRange(mail, file, me); _t.Db.SaveChanges();
        return (file, me);
    }

    [Theory]
    [InlineData(false)]   // as before: no cache
    [InlineData(true)]
    public async Task Reading_an_attachment_ten_times(bool cached)
    {
        using var nas = Nas(answerMs: 250);   // the prod median of this endpoint
        var user = _t.AddUser("98001");
        var a = AddAttachment(user);
        await using var app = await StartAsync(nas, cached);

        await app.Get(user, $"/api/attachments/{a.Id}");   // signs in and reads once
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 9; i++)
        {
            using var res = await app.Get(user, $"/api/attachments/{a.Id}");
            Assert.Equal(300_000, (await res.Content.ReadAsByteArrayAsync()).Length);
            Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        }
        output.WriteLine($"cached={cached}: {nas.Downloads} NAS downloads for 10 reads, {sw.Elapsed.TotalMilliseconds / 9:0} ms per repeat read");
        Assert.Equal(cached ? 1 : 10, nas.Downloads);
    }

    [Fact]
    public async Task A_cached_attachment_opens_while_the_nas_is_down_but_not_without_access_or_after_deletion()
    {
        using var nas = Nas();
        var user = _t.AddUser("98002");
        var a = AddAttachment(user);
        await using var app = await StartAsync(nas, cached: true);
        Assert.Equal(HttpStatusCode.OK, (await app.Get(user, $"/api/attachments/{a.Id}")).StatusCode);
        nas.Dead = true;
        Assert.Equal(HttpStatusCode.OK, (await app.Get(user, $"/api/attachments/{a.Id}")).StatusCode);

        app.Policy.Allowed = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Get(user, $"/api/attachments/{a.Id}")).StatusCode);
        app.Policy.Allowed = true;

        // Notes and News mark rows straight in the database, without the attachment store.
        await _t.Db.Attachments.Where(x => x.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, DateTime.UtcNow));
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(user, $"/api/attachments/{a.Id}")).StatusCode);
        Assert.Single(Copies());
        Assert.Equal(1, await app.Worker().DropDeletedCopiesAsync(default));
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task Deleting_through_the_store_removes_the_copy_at_once()
    {
        using var nas = Nas();
        var user = _t.AddUser("98003");
        var a = AddAttachment(user);
        await using var app = await StartAsync(nas, cached: true);
        await app.Get(user, $"/api/attachments/{a.Id}");
        Assert.Single(Copies());
        using var scope = app.App.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IAttachmentStore>().DeleteAsync(a.Id, default);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task A_small_mail_attachment_is_read_from_the_nas_once_and_access_is_checked_every_time()
    {
        using var nas = Nas();
        User from = _t.AddUser("98004"), me = _t.AddUser("98005"), stranger = _t.AddUser("98006");
        var (file, mine) = AddMail(from, me, "/ict/mail/drafts/x/a.pdf");
        await using var app = await StartAsync(nas, cached: true);
        var url = $"/api/mail/attachments/{file.Id}/download";
        for (var i = 0; i < 3; i++)
        {
            using var ok = await app.Get(me, url);
            Assert.Equal(300_000, (await ok.Content.ReadAsByteArrayAsync()).Length);
        }
        Assert.Equal(1, nas.Downloads);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Get(stranger, url)).StatusCode);

        // access taken away
        await _t.Db.MailRecipients.Where(r => r.Id == mine.Id).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Get(me, url)).StatusCode);
        // mail deleted
        await _t.Db.MailAttachments.Where(x => x.Id == file.Id).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get(me, url)).StatusCode);
        Assert.Equal(1, await app.Worker().DropDeletedCopiesAsync(default));
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task A_file_read_with_a_personal_nas_login_never_enters_the_shared_cache()
    {
        using var nas = Nas();
        User from = _t.AddUser("98007"), me = _t.AddUser("98008"), noLogin = _t.AddUser("98009");
        var (file, _) = AddMail(from, me, "/home/old/a.pdf");
        file.FileSize = 20_000_000;   // big ones used to be shared
        _t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = file.MailId!.Value, UserId = noLogin.Id, RecipientType = "to", Folder = "inbox" });
        _t.Db.SaveChanges();
        await using var app = await StartAsync(nas, cached: true);
        using (var scope = app.App.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IFileAccessService>().SetCredentialAsync(me.Id, "ict", "u", "pw", default);
        var url = $"/api/mail/attachments/{file.Id}/download";

        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await app.Get(me, url)).StatusCode);
        Assert.Equal(2, nas.Downloads);
        Assert.Empty(Copies());
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Get(noLogin, url)).StatusCode);   // no NAS login of their own

        var media = new MediaStreamEndpoints.MediaRef("mail", file.Id.ToString("N"), me.Id, "a.pdf", "application/pdf");
        using var s = app.App.Services.CreateScope();
        var keys = new[] { media, media with { UserId = noLogin.Id } }
            .Select(m => MediaStreamEndpoints.CacheKeyAsync(m, _t.Verify(), s.ServiceProvider, default).Result).ToList();
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task The_media_cache_shares_only_what_the_service_account_reads()
    {
        using var nas = Nas();
        User from = _t.AddUser("98010"), me = _t.AddUser("98011");
        var (file, _) = AddMail(from, me, "/ict/mail/drafts/x/a.mp4");
        await using var app = await StartAsync(nas, cached: true);
        using var s = app.App.Services.CreateScope();
        Task<string> Key(string source, string key, User u) => MediaStreamEndpoints.CacheKeyAsync(
            new MediaStreamEndpoints.MediaRef(source, key, u.Id, "a.mp4", "video/mp4"), _t.Verify(), s.ServiceProvider, default);

        Assert.Equal(await Key("mail", file.Id.ToString("N"), from), await Key("mail", file.Id.ToString("N"), me));
        // Files: a ticket only carries what the browser says, so another person's copy must not answer it.
        Assert.NotEqual(await Key("files", "krw|/a.mp4|1|2", from), await Key("files", "krw|/a.mp4|1|2", me));
    }

    // ── deploy config ──

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void The_prod_caches_sit_on_the_data_volume_within_the_agreed_space()
    {
        var yaml = File.ReadAllText(Path.Combine(Repo(), "deploy", "k8s", "apps", "ipop-base", "config.yaml"));
        var env = Regex.Matches(yaml, "^  (\\S*__(?:CacheDir|CacheMaxMb|MinFreeMb)): \"([^\"]*)\"", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.All(env.Keys, k => Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", k));   // sh drops any other name
        foreach (var c in new[] { "Attachments", "Preview", "Media" }) Assert.StartsWith("/data/", env[c + "__CacheDir"]);
        const int chat = 3072;   // the chat cache's share (C2)
        Assert.InRange(new[] { "Attachments", "Preview", "Media" }.Sum(c => int.Parse(env[c + "__CacheMaxMb"])) + chat, 1, 15 * 1024);
        Assert.Equal("5120", env["Cache__MinFreeMb"]);
    }

    // ── host ──

    private sealed class Policy : IAttachmentAccessPolicy
    {
        public bool Allowed = true;
        public string Area => "news";
        public Task<bool> CanReadAsync(Guid attachmentId, Guid userId, CancellationToken ct) => Task.FromResult(Allowed);
    }

    private sealed record Host(WebApplication App, HttpClient Client, Policy Policy) : IAsyncDisposable
    {
        public async Task<HttpResponseMessage> Get(User u, string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("X-Test-Sub", u.Id.ToString()); req.Headers.Add("X-Test-Nik", u.Nik);
            return await Client.SendAsync(req);
        }
        public LocalToNasWorker Worker() => new(App.Services.GetRequiredService<IServiceScopeFactory>(), App.Configuration, NullLogger<LocalToNasWorker>.Instance);
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.StopAsync(); await App.DisposeAsync(); }
    }

    private async Task<Host> StartAsync(LoopbackNas nas, bool cached)
    {
        Directory.CreateDirectory(_root);
        var cfg = new ConfigurationBuilder().AddConfiguration(nas.Cfg).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Synology:ServiceAccount:Server"] = "ict", ["Synology:ServiceAccount:Username"] = "svc", ["Synology:ServiceAccount:Password"] = "pw",
            ["Attachments:CacheDir"] = CacheDir, ["Cache:MinFreeMb"] = "0",
        }).Build();
        var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var policy = new Policy();
        b.Services.AddScoped(_ => new IPopDbContext(_t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddSingleton<IConfiguration>(cfg);
        b.Services.AddSingleton<ISynologyGateway>(nas.Gateway);
        b.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        b.Services.AddSingleton(new SynologySessionCache());
        b.Services.AddScoped<IFileAccessService>(sp => new FileAccessService(sp.GetRequiredService<IPopDbContext>(), nas.Gateway,
            sp.GetRequiredService<IDataProtectionProvider>(), cfg, NullLogger<FileAccessService>.Instance, sp.GetRequiredService<SynologySessionCache>()));
        b.Services.AddSingleton(new AttachmentFileCache(cfg));
        b.Services.AddSingleton<AttachmentSession>();
        b.Services.AddScoped<IAttachmentStore>(sp => new SynologyAttachmentStore(sp.GetRequiredService<IPopDbContext>(), nas.Gateway,
            AttachmentOptions.Bind(cfg), sp.GetRequiredService<AttachmentSession>(), null, cached ? sp.GetRequiredService<AttachmentFileCache>() : null));
        b.Services.AddSingleton<IAttachmentAccessPolicy>(policy);
        b.Services.AddSingleton(DispatchProxy.Create<IMailService, MailNikPrivacyTests.NullProxy>());
        b.Services.AddSingleton(DispatchProxy.Create<IRealtime, MailNikPrivacyTests.NullProxy>());
        b.Services.AddSingleton((IPop.Infrastructure.Documents.MailPdfRenderer)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(IPop.Infrastructure.Documents.MailPdfRenderer)));
        b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapAttachments(); app.MapMail();
        await app.StartAsync();
        return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, policy);
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var id = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, sub.ToString()), new Claim("nik", Request.Headers["X-Test-Nik"].ToString())], "test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
        }
    }
}
