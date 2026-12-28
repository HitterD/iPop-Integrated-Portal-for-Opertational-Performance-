using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Attachments;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Attachments;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Links;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// The other ways a chat file name or a linked host reached the server log: a local file that cannot be read while it is being sent,
/// the worker that moves kept files to the NAS, and the link preview fetch.
public class ChatLogPrivacyPathsTests : IDisposable
{
    private const string Name = "Slip Gaji Budi Hartono", Host = "rapat-budi-hartono.example.com";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-chatpath-" + Guid.NewGuid().ToString("N"));
    private readonly ChatNikPrivacyWorld _w = new();
    private readonly ChatLogCapture _log = new();
    private readonly List<Action> _unlock = [];

    public ChatLogPrivacyPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var unlock in _unlock) unlock();
        _w.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    // ── A local file that cannot be opened while it is being sent ──

    [Theory]
    [InlineData("download")]
    [InlineData("thumbnail")]
    public async Task Unreadable_local_attachment_answers_503_and_logs_its_stored_id_only(string route)
    {
        var (a, stored) = LocalAttachment("pdf", "application/pdf", thumbnailIsFile: true);
        var (app, client) = await Start();
        await using var _ = app;

        var res = await client.SendAsync(Get($"/api/chat/attachments/{a.Id}/{route}"));

        await AssertRefused(res, HttpStatusCode.ServiceUnavailable, stored);
    }

    /// The wrapper around the file must not change what a good read answers (ChatNikFilter refuses results it cannot look into).
    [Theory]
    [InlineData("download")]
    [InlineData("thumbnail")]
    public async Task Readable_local_attachment_is_still_sent_to_an_ordinary_user(string route)
    {
        var (a, _) = LocalAttachment("pdf", "application/pdf", thumbnailIsFile: true, locked: false);
        var (app, client) = await Start();
        await using var running = app;

        using var ranged = Get($"/api/chat/attachments/{a.Id}/{route}");
        ranged.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        var res = await client.SendAsync(ranged);

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("x", await res.Content.ReadAsStringAsync());
        Assert.Contains("immutable", res.Headers.CacheControl!.ToString());
    }

    [Theory]
    [InlineData("/api/media/ticket")]
    [InlineData("/api/media/view-ticket")]
    public async Task Unreadable_local_video_answers_503_on_the_ticket_urls(string ticket)
    {
        var (a, stored) = LocalAttachment("mp4", "video/mp4");
        var (app, client) = await Start();
        await using var _ = app;

        using var ask = ChatNikPrivacyWorld.Req(HttpMethod.Post, ticket, ChatNikPrivacyWorld.MeNik, body: new { source = "chat", id = a.Id });
        var issued = await client.SendAsync(ask);
        Assert.True(issued.IsSuccessStatusCode, $"{(int)issued.StatusCode} {await issued.Content.ReadAsStringAsync()}");
        var url = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("streamUrl").GetString()!;
        var res = await client.GetAsync(url);

        await AssertRefused(res, HttpStatusCode.ServiceUnavailable, stored);
    }

    [Fact]
    public async Task Sticker_from_an_unreadable_picture_answers_storage_unavailable()
    {
        var (a, _) = LocalAttachment("png", "image/png");
        var (app, client) = await Start();
        await using var running = app;

        var res = await client.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/stickers/from-attachment/{a.Id}", ChatNikPrivacyWorld.MeNik));

        await AssertRefused(res, HttpStatusCode.ServiceUnavailable, a.Id.ToString());
    }

    // ── Files kept on the server moving to the NAS ──

    [Fact]
    public async Task Move_to_the_NAS_that_fails_logs_the_failure_without_the_name()
    {
        var (a, _) = LocalAttachment("pdf", "application/pdf", locked: false);
        a.SynologyPath = $"chat-files/{_w.Group.Id:N}/{Guid.NewGuid():N}_{Name}.pdf";
        _w.T.Db.SaveChanges();
        Write(a.SynologyPath);
        var worker = Worker(ChatLogNas.Fake(upload: (dir, file) => new SynoException($"Synology HTTP 500: {{\"path\":\"{dir}/{file}\"}}", 1800)));

        await worker.RunOnceAsync(default);

        var line = Assert.Single(_log.Chat());
        Assert.Contains("SynoException (code 1800", line);
        AssertNothingPersonal();
    }

    [Fact]
    public void A_failed_pass_logs_the_failure_without_its_message()
    {
        Worker(ChatLogNas.Fake()).LogFailedPass(new IOException($"Could not read chat-files/{Name}.pdf"));

        Assert.Contains("IOException", Assert.Single(_log.Chat()));
        AssertNothingPersonal();
    }

    [Theory]
    [InlineData("io", "disk")]
    [InlineData("denied", "disk")]
    [InlineData("socket", "network")]
    [InlineData("http", "network")]
    public void A_disk_error_is_not_reported_as_a_network_error(string kind, string cause)
    {
        Exception ex = kind switch
        {
            "io" => new IOException("locked"),
            "denied" => new UnauthorizedAccessException("denied"),
            "socket" => new IOException("reset", new SocketException((int)SocketError.ConnectionReset)),
            _ => new HttpIOException(HttpRequestError.ResponseEnded),
        };

        Assert.EndsWith($"({cause})", ChatLogText.Failure(ex));
    }

    // ── Link previews: the host is part of what somebody wrote ──

    [Theory]
    [InlineData(404)]
    [InlineData(200)]
    public async Task Link_preview_logs_the_outcome_without_the_host(int status)
    {
        using var fetcher = Fetcher(_ => status == 200 ? LinkPreviewFetchTests.Html("<p>nothing to show</p>") : new HttpResponseMessage(HttpStatusCode.NotFound));
        var log = LoggerFactory.Create(b => b.AddProvider(_log)).CreateLogger<LinkPreviewService>();
        var svc = new LinkPreviewService(new LinkPreviewCache(), fetcher, new LinkPreviewOptions(),
            new LinkPreviewImageSigner("test-secret-0123456789-0123456789"), null!, log);

        Assert.Null(await svc.GetAsync($"https://{Host}/slip", Guid.NewGuid(), default));

        Assert.Contains(status == 200 ? "empty" : "HttpError", Assert.Single(_log.Chat()));
        AssertNothingPersonal();
    }

    [Fact]
    public async Task Link_preview_image_that_fails_logs_the_outcome_without_the_host()
    {
        using var fetcher = Fetcher(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        await LinkPreviewEndpoints.FetchAndResizeAsync(fetcher, new Uri($"https://{Host}/a.png"), new ChatLogger(_log, "IPop.LinkPreview"), default);

        Assert.Contains("HttpError", Assert.Single(_log.Chat()));
        AssertNothingPersonal();
    }

    // ── The shared attachment store (Notes, News, …): stores under a random id ──

    [Fact]
    public async Task Attachment_store_upload_failure_never_holds_the_sender_file_name()
    {
        var gateway = DispatchProxy.Create<ISynologyGateway, FailingGateway>();
        var options = new AttachmentOptions { Username = "svc", Password = "x", LocalRoot = _root };
        var store = new SynologyAttachmentStore(_w.T.Verify(), gateway, options, new AttachmentSession(),
            LoggerFactory.Create(b => b.AddProvider(_log)).CreateLogger<SynologyAttachmentStore>());

        await store.PutAsync(AttachmentAreas.Chat, $"{Name}.pdf", "application/pdf", new MemoryStream([1, 2, 3]), _w.Me.Id, default);

        Assert.Contains(_log.Chat(), l => l.Contains("storing on local disk"));
        AssertNothingPersonal();
    }

    /// Signs in, then fails the upload quoting what it was asked to write, as DSM does.
    public class FailingGateway : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(ISynologyGateway.AuthAsync) => Task.FromResult("sid"),
            nameof(ISynologyGateway.UploadAsync) => Task.FromException(new SynoException($"Synology error at {args![2]}/{args[3]}", 1800)),
            _ => throw new NotSupportedException(method.Name),
        };
    }

    private Task<(WebApplication App, HttpClient Client)> Start() => _w.StartAsync(
        app => { app.MapMediaStream(); app.MapStickers(); },
        b =>
        {
            b.Environment.ContentRootPath = _root;
            b.Logging.AddProvider(_log).SetMinimumLevel(LogLevel.Trace).AddFilter("Microsoft", LogLevel.Warning);
            b.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            b.Services.AddSingleton(DispatchProxy.Create<IStickerService, Unused>());
        });

    public class Unused : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => null; }

    private static HttpRequestMessage Get(string path) => ChatNikPrivacyWorld.Req(HttpMethod.Get, path, ChatNikPrivacyWorld.MeNik);

    private string Write(string relative)
    {
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "x");
        return full;
    }

    /// A file of a message in the group, on this server's disk; locked so that opening it fails like a real disk or permission error.
    private (ChatAttachment Row, string StoredId) LocalAttachment(string ext, string mime, bool thumbnailIsFile = false, bool locked = true)
    {
        var stored = Guid.NewGuid().ToString("N");
        var relative = $"chat-files/{_w.Group.Id:N}/{stored}_{Name}.{ext}";
        var message = _w.T.AddMessage(_w.Group.Id, _w.Me.Id, "(attachment)");
        var row = new ChatAttachment
        {
            Id = Guid.NewGuid(), MessageId = message.Id, FileName = $"{Name}.{ext}", FileSize = 1, MimeType = mime,
            SynologyServer = "local", SynologyPath = relative, ThumbnailPath = thumbnailIsFile ? relative : null, CreatedAt = DateTime.UtcNow,
        };
        _w.T.Db.ChatAttachments.Add(row);
        _w.T.Db.SaveChanges();
        var full = Write(relative);
        if (!locked) return (row, stored);
        if (OperatingSystem.IsWindows())
        {
            var held = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None);
            _unlock.Add(held.Dispose);
        }
        else
        {
            File.SetUnixFileMode(full, UnixFileMode.None);
            _unlock.Add(() => File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite));
        }
        return (row, stored);
    }

    private async Task AssertRefused(HttpResponseMessage res, HttpStatusCode status, string stored)
    {
        AssertNothingPersonal();
        Assert.Equal(status, res.StatusCode);
        Assert.Contains("storage_unavailable", await res.Content.ReadAsStringAsync());
        Assert.DoesNotContain("immutable", res.Headers.CacheControl?.ToString() ?? "");   // a passing error is never cached
        Assert.Contains(_log.Chat(), l => l.Contains(stored) && l.Contains("(disk)"));
    }

    private LocalToNasWorker Worker(IFileAccessService nas)
    {
        var services = new ServiceCollection().AddScoped(_ => _w.T.Verify()).AddSingleton(nas).BuildServiceProvider();
        return new LocalToNasWorker(services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(),
            LoggerFactory.Create(b => b.AddProvider(_log)).CreateLogger<LocalToNasWorker>(), _root);
    }

    private static SafeHttpFetcher Fetcher(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new LinkPreviewFetchTests.FakeDns(new() { [Host] = ["93.184.216.34"] }), new LinkPreviewFetchTests.FakeTransport(respond));

    private void AssertNothingPersonal()
    {
        foreach (var (_, text) in _log.Lines)
            foreach (var secret in new[] { Name, "Budi Hartono", "Slip Gaji", Host, "budi-hartono" })
                Assert.DoesNotContain(secret, text);
    }
}
