using System.Security.Claims;
using System.Text.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using IPop.Web.Components;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace IPop.Tests;

public class ChatVideoGalleryTests
{
    private static BunitContext CreateUiContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new ChatState(auth, http));
        ctx.Services.AddSingleton(new ChatAttachments(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new MediaStream(auth, http));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    [Fact]
    public void Migration_AddsNullableVideoMetadataColumns_AndSnapshotMatchesModel()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations, x => x.Key.EndsWith("_ChatAttachmentVideoMetadata"));
        var mig = migrations.CreateMigration(entry.Value, db.Database.ProviderName!);

        var sql = mig.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToArray();
        Assert.Equal(3, sql.Length);
        Assert.Contains("\"Width\" integer NULL", sql[0]);
        Assert.Contains("\"Height\" integer NULL", sql[1]);
        Assert.Contains("\"DurationSeconds\" double precision NULL", sql[2]);

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData("clip.wmv", "video/x-ms-wmv")]
    [InlineData("clip.flv", "video/x-flv")]
    [InlineData("clip.3gp", "video/3gpp")]
    [InlineData("clip.mpeg", "video/mpeg")]
    [InlineData("clip.mpg", "video/mpeg")]
    [InlineData("clip.ogv", "video/ogg")]
    [InlineData("clip.mov", "video/quicktime")]
    public void VideoMimeResolution_CoversAllStreamableExtensions(string fileName, string expectedMime)
    {
        Assert.Equal(expectedMime, ChatEndpoints.ResolveMime(fileName, null));
        Assert.Equal(expectedMime, ChatAttachments.Mime(null, fileName));
    }

    [Fact]
    public async Task GetRoomMediaAsync_FiltersVisualMedia_ExcludesDocsAndDeleted_AndIncludesSenderContext()
    {
        using var t = new TestDb();
        var u1 = t.AddUser("U1");
        var u2 = t.AddUser("U2");
        u2.PhotoPath = Guid.NewGuid().ToString("N");
        t.Db.SaveChanges();

        var svc = new ChatService(t.Verify());
        var dm = await svc.CreateDirectRoomAsync(u1.Id, u2.Id, default);

        var imgId = Guid.NewGuid();
        var vidId = Guid.NewGuid();
        var pdfId = Guid.NewGuid();
        var delImgId = Guid.NewGuid();
        t.Db.ChatAttachments.AddRange(
            new IPop.Core.Entities.ChatAttachment { Id = imgId, FileName = "pic.jpg", FileSize = 100, MimeType = "image/jpeg", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/pic.jpg", ThumbnailPath = $"chat-files/{dm.Id:N}/pic.thumb.jpg", Width = 800, Height = 600, CreatedAt = DateTime.UtcNow },
            new IPop.Core.Entities.ChatAttachment { Id = vidId, FileName = "vid.mp4", FileSize = 5000, MimeType = "video/mp4", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/vid.mp4", ThumbnailPath = $"chat-files/{dm.Id:N}/vid.thumb.jpg", Width = 720, Height = 1280, DurationSeconds = 4.2, CreatedAt = DateTime.UtcNow },
            new IPop.Core.Entities.ChatAttachment { Id = pdfId, FileName = "doc.pdf", FileSize = 300, MimeType = "application/pdf", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/doc.pdf", CreatedAt = DateTime.UtcNow },
            new IPop.Core.Entities.ChatAttachment { Id = delImgId, FileName = "gone.png", FileSize = 200, MimeType = "image/png", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/gone.png", CreatedAt = DateTime.UtcNow }
        );
        await t.Db.SaveChangesAsync();

        var sendSvc = new ChatService(t.Verify());
        await sendSvc.SendMessageAsync(u2.Id, new SendMessageRequest(dm.Id, "lihat ini", Guid.NewGuid(), null, null, [imgId, vidId, pdfId]), default);
        var delMsg = await sendSvc.SendMessageAsync(u2.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [delImgId]), default);
        await sendSvc.DeleteMessageAsync(u2.Id, delMsg.Message!.Id, false, default);

        var media = await new ChatService(t.Verify()).GetRoomMediaAsync(dm.Id, u1.Id, default);
        Assert.Equal(2, media.Count);
        Assert.DoesNotContain(media, m => m.Attachment.Id == pdfId || m.Attachment.Id == delImgId);

        var vid = Assert.Single(media, m => m.Attachment.Id == vidId);
        Assert.Equal(720, vid.Attachment.Width);
        Assert.Equal(1280, vid.Attachment.Height);
        Assert.Equal(4.2, vid.Attachment.DurationSeconds);
        Assert.Equal($"/api/chat/attachments/{vidId}/thumbnail", vid.Attachment.ThumbnailUrl);
        Assert.Equal(u2.Nik, vid.SenderNik);
        Assert.Equal($"/api/photos/{u2.PhotoPath}", vid.SenderAvatarUrl);
        Assert.Equal("lihat ini", vid.Caption);
    }

    [Fact]
    public void MessageBubble_SingleVideoWithoutCaption_UsesCleanOverlayTileWithoutNativeControlsOrBar()
    {
        using var ctx = CreateUiContext();
        var vid = new AttachmentDto(Guid.NewGuid(), "clip.mp4", 420000, "video/mp4", null, 720, 1280, 4);
        var message = new MessageDto(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Ko Alphin", "KA1", "text", "(attachment)",
            DateTime.UtcNow, null, false, null, null, null, null, 0, null, [vid], [], [], false, Guid.NewGuid());

        var cut = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, message));

        Assert.Contains("media-only media-image-only", cut.Markup);
        Assert.Contains("att-grid g-1", cut.Markup);
        Assert.Contains("vid-play-circle", cut.Markup);
        Assert.Contains("0:04", cut.Markup);
        Assert.Contains("bmeta media", cut.Markup);
        Assert.DoesNotContain("<video", cut.Markup);
        Assert.DoesNotContain("att-media-bar", cut.Markup);
    }

    [Fact]
    public void MessageBubble_TwoMixedMedia_AndFiveMedia_RenderExactGridLayouts()
    {
        using var ctx = CreateUiContext();
        var photo = new AttachmentDto(Guid.NewGuid(), "a.jpg", 100, "image/jpeg", "/api/chat/attachments/1/thumbnail", 800, 600);
        var video = new AttachmentDto(Guid.NewGuid(), "b.mov", 200, "video/quicktime", "/api/chat/attachments/2/thumbnail", 720, 1280, 2);
        var msg2 = new MessageDto(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Alice", "A1", "text", "cek ac",
            DateTime.UtcNow, null, false, null, null, null, null, 0, null, [photo, video], [], [], false, Guid.NewGuid());

        var cut2 = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, msg2));
        Assert.Contains("media-captioned", cut2.Markup);
        Assert.Contains("att-grid g-2", cut2.Markup);
        Assert.Equal(2, cut2.FindAll(".media-tile").Count);

        var five = Enumerable.Range(0, 5)
            .Select(i => new AttachmentDto(Guid.NewGuid(), $"p{i}.jpg", 100, "image/jpeg", null))
            .ToList();
        var msg5 = msg2 with { Attachments = five };
        var cut5 = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, msg5));
        Assert.Contains("att-grid g-4", cut5.Markup);
        Assert.Equal(4, cut5.FindAll(".media-tile").Count);
        Assert.Contains("+1", cut5.Find(".more-overlay").TextContent);
    }

    [Fact]
    public void AttachmentViewer_WithRoomMedia_RendersSenderHeaderActionsAndFilmstrip()
    {
        using var ctx = CreateUiContext();
        var v1 = new AttachmentDto(Guid.NewGuid(), "v1.mp4", 1000, "video/mp4", null, 1280, 720, 9);
        var p2 = new AttachmentDto(Guid.NewGuid(), "p2.jpg", 500, "image/jpeg", null, 800, 600);
        var items = new List<RoomMediaItemDto>
        {
            new(v1, Guid.NewGuid(), Guid.NewGuid(), "Ko Alphin", "KA1", null, DateTime.UtcNow, null),
            new(p2, Guid.NewGuid(), Guid.NewGuid(), "Adrio", "AA1", null, DateTime.UtcNow, null)
        };

        var cut = ctx.Render<AttachmentViewer>(p => p
            .Add(x => x.Attachment, v1)
            .Add(x => x.Siblings, [v1, p2])
            .Add(x => x.MediaItems, items)
            .Add(x => x.OnJumpToMessage, _ => { })
            .Add(x => x.OnReply, _ => { })
            .Add(x => x.OnReact, _ => { })
            .Add(x => x.OnForward, _ => { })
            .Add(x => x.OnTogglePin, _ => { })
            .Add(x => x.CanTogglePin, _ => true));

        Assert.Contains("wa-gallery", cut.Markup);
        Assert.Contains("Ko Alphin", cut.Markup);
        Assert.Equal(2, cut.FindAll(".lb-strip-item").Count);
        Assert.Single(cut.FindAll(".lb-strip-item.active"));
        Assert.NotNull(cut.Find("button[title='Lompat ke pesan']"));
        Assert.NotNull(cut.Find("button[title='Balas (Reply)']"));
    }

    [Fact]
    public void ComposerMediaOverlay_AndPendingStrip_RenderVideoBadgeAndControls()
    {
        using var ctx = CreateUiContext();
        var items = new List<PendingAttachmentItem>
        {
            new(Guid.NewGuid(), "clip.mp4", 123456, "video/mp4", "blob:poster", "blob:video", 720, 1280, 5),
            new(Guid.NewGuid(), "pic.jpg", 4567, "image/jpeg", "blob:pic", null, 800, 600, null)
        };

        var strip = ctx.Render<ComposerPendingStrip>(p => p.Add(x => x.Items, items));
        Assert.Contains("pending-vid-badge", strip.Markup);
        Assert.Contains("0:05", strip.Markup);

        var overlay = ctx.Render<ComposerMediaOverlay>(p => p
            .Add(x => x.IsOpen, true)
            .Add(x => x.Items, items)
            .Add(x => x.SelectedIndex, 0)
            .Add(x => x.IsGroup, true));

        Assert.Contains("Pratinjau Media (2 dari maks 5 file)", overlay.Markup);
        Assert.Contains("blob:video", overlay.Markup);
        Assert.Contains("0:05", overlay.Markup);
        Assert.NotNull(overlay.Find(".co-send-btn"));
        Assert.NotNull(overlay.Find(".co-mention-hint"));
    }

    [Fact]
    public void MaxAttachmentRequestBytes_AllowsFive50MbFilesPlusPostersAndMultipartOverhead()
    {
        var minRequired = 5 * 50L * 1024 * 1024 + 5 * ChatEndpoints.MaxPosterBytes + 1024 * 1024;
        Assert.True(ChatEndpoints.MaxAttachmentRequestBytes >= minRequired);
    }

    [Fact]
    public async Task LightboxVideoPlayer_OnPlayerState_PreservesCurrentTimeLabel()
    {
        using var ctx = CreateUiContext();
        var cut = ctx.Render<LightboxVideoPlayer>(p => p
            .Add(x => x.StreamUrl, "/api/chat/attachments/1/download")
            .Add(x => x.InitialDurationSeconds, 18));

        Assert.Equal("0:00", cut.Find(".lb-vc-cur").TextContent);
        Assert.Equal("0:18", cut.Find(".lb-vc-dur").TextContent);

        await cut.InvokeAsync(() => cut.Instance.OnPlayerState(true, false, 1.0, 18, 7.4));
        Assert.Equal("0:07", cut.Find(".lb-vc-cur").TextContent);

        // Toggling mute/speed while paused must not reset the displayed current time to 0:00.
        await cut.InvokeAsync(() => cut.Instance.OnPlayerState(false, true, 1.5, 18, 7.4));
        Assert.Equal("0:07", cut.Find(".lb-vc-cur").TextContent);
        Assert.Equal("1.5x", cut.Find(".lb-speed-btn").TextContent);
    }

    private sealed class TestEnv(string root) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "IPop.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
    }

    private sealed class NoNasFileAccess : IFileAccessService
    {
        public Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Ok, string? Error)> SetCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearCredentialAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSharesAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid userId, string server, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> DownloadAsync(Guid userId, string server, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task RenameAsync(Guid userId, string server, string path, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task CreateFolderAsync(Guid userId, string server, string folderPath, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(Guid userId, string server, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyMoveAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoShareLink> CreateSharingLinkAsync(Guid userId, string server, string path, string? password, int? expiresInDays, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid userId, string server, string? path, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharingLinkAsync(Guid userId, string server, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<SynoStorageInfo> GetStorageInfoAsync(Guid userId, string server, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid userId, string username, string password, CancellationToken ct) => throw new NotSupportedException();
        public void DropSession(Guid userId, string server) => throw new NotSupportedException();
        public void DropAllSessions(Guid userId) => throw new NotSupportedException();
        public bool HasServiceAccount => false;
        public string? ServiceServer => null;
        public Task<Stream> DownloadAsServiceAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task UploadAsServiceAsync(string dir, string filename, Stream content, CancellationToken ct) => throw new NotSupportedException();
    }

    private static byte[] MakeJpegBytes(int w, int h, byte r = 40, byte g = 140, byte b = 90)
    {
        using var img = new Image<Rgba32>(w, h, new Rgba32(r, g, b));
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    private static byte[] MakePngBytes(int w, int h)
    {
        using var img = new Image<Rgba32>(w, h, new Rgba32(10, 20, 30));
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static DefaultHttpContext MakeFormHttpContext(string? userNik, Dictionary<string, string>? fields = null, byte[]? posterBytes = null, string posterName = "poster.jpg")
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();
        if (userNik is not null)
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", userNik)], "test"));

        using var multipart = new MultipartFormDataContent("testboundary");
        if (fields is not null)
            foreach (var kv in fields)
                multipart.Add(new StringContent(kv.Value), kv.Key);
        if (posterBytes is not null)
        {
            var part = new ByteArrayContent(posterBytes);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            multipart.Add(part, "poster", posterName);
        }

        var ms = new MemoryStream();
        multipart.CopyTo(ms, null, CancellationToken.None);
        ms.Position = 0;
        http.Request.Body = ms;
        http.Request.ContentType = multipart.Headers.ContentType!.ToString();
        http.Request.ContentLength = ms.Length;
        return http;
    }

    private static async Task<(int Status, string Body)> ExecResultAsync(IResult result, HttpContext http)
    {
        await result.ExecuteAsync(http);
        http.Response.Body.Position = 0;
        using var sr = new StreamReader(http.Response.Body);
        return (http.Response.StatusCode, await sr.ReadToEndAsync());
    }

    [Fact]
    public async Task BackfillVideoMetadata_Idempotent_AndPersistsToLocalStorage()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var u1 = t.AddUser("V1");
            var u2 = t.AddUser("V2");
            var svc = new ChatService(t.Verify());
            var dm = await svc.CreateDirectRoomAsync(u1.Id, u2.Id, default);

            var attId = Guid.NewGuid();
            var relDir = $"chat-files/{dm.Id:N}";
            Directory.CreateDirectory(Path.Combine(root, relDir));
            var relPath = $"{relDir}/legacy_clip.mov";
            await File.WriteAllBytesAsync(Path.Combine(root, relPath), [1, 2, 3, 4]);

            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, FileName = "IMG_0936.mov", FileSize = 4096, MimeType = "video/quicktime",
                SynologyServer = "local", SynologyPath = relPath, ThumbnailPath = null,
                Width = null, Height = null, DurationSeconds = null, CreatedAt = DateTime.UtcNow
            });
            await t.Db.SaveChangesAsync();
            await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [attId]), default);

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();

            // First backfill populates poster + dimensions + duration.
            var http1 = MakeFormHttpContext(u2.Nik, new() { ["width"] = "1280", ["height"] = "720", ["durationSeconds"] = "9.5" }, MakeJpegBytes(320, 180));
            var res1 = await ChatEndpoints.BackfillVideoMetadataAsync(attId, http1, t.Verify(), nas, env, default);
            var (status1, body1) = await ExecResultAsync(res1, http1);
            Assert.Equal(200, status1);
            using (var doc1 = JsonDocument.Parse(body1))
            {
                Assert.Equal($"/api/chat/attachments/{attId}/thumbnail", doc1.RootElement.GetProperty("thumbnailUrl").GetString());
                Assert.Equal(1280, doc1.RootElement.GetProperty("width").GetInt32());
                Assert.Equal(720, doc1.RootElement.GetProperty("height").GetInt32());
                Assert.Equal(9.5, doc1.RootElement.GetProperty("durationSeconds").GetDouble());
            }

            var saved = await t.Verify().ChatAttachments.SingleAsync(a => a.Id == attId);
            Assert.Equal($"{relDir}/legacy_clip.thumb.jpg", saved.ThumbnailPath);
            var thumbFull = Path.Combine(root, saved.ThumbnailPath!);
            Assert.True(File.Exists(thumbFull));
            var firstThumbBytes = await File.ReadAllBytesAsync(thumbFull);

            // Second backfill is strictly idempotent: does not overwrite poster or metadata.
            var http2 = MakeFormHttpContext(u1.Nik, new() { ["width"] = "640", ["height"] = "480", ["durationSeconds"] = "2.0" }, MakeJpegBytes(100, 100, 200, 10, 10));
            var res2 = await ChatEndpoints.BackfillVideoMetadataAsync(attId, http2, t.Verify(), nas, env, default);
            var (status2, body2) = await ExecResultAsync(res2, http2);
            Assert.Equal(200, status2);
            using (var doc2 = JsonDocument.Parse(body2))
            {
                Assert.Equal(1280, doc2.RootElement.GetProperty("width").GetInt32());
                Assert.Equal(9.5, doc2.RootElement.GetProperty("durationSeconds").GetDouble());
            }
            Assert.Equal(firstThumbBytes, await File.ReadAllBytesAsync(thumbFull));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BackfillVideoMetadata_FillsOnlyNullFields_WhenThumbnailAlreadyExists()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var u1 = t.AddUser("VP1");
            var u2 = t.AddUser("VP2");
            var dm = await new ChatService(t.Verify()).CreateDirectRoomAsync(u1.Id, u2.Id, default);
            var attId = Guid.NewGuid();
            var existingThumb = $"chat-files/{dm.Id:N}/existing.thumb.jpg";

            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, FileName = "clip.mp4", FileSize = 1024, MimeType = "video/mp4",
                SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/clip.mp4",
                ThumbnailPath = existingThumb, Width = 720, Height = null, DurationSeconds = null, CreatedAt = DateTime.UtcNow
            });
            await t.Db.SaveChangesAsync();
            await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [attId]), default);

            var http = MakeFormHttpContext(u1.Nik, new() { ["width"] = "1920", ["height"] = "1280", ["durationSeconds"] = "14.2" }, MakeJpegBytes(320, 240));
            var res = await ChatEndpoints.BackfillVideoMetadataAsync(attId, http, t.Verify(), new NoNasFileAccess(), new TestEnv(root), default);
            var (status, _) = await ExecResultAsync(res, http);
            Assert.Equal(200, status);

            var saved = await t.Verify().ChatAttachments.SingleAsync(a => a.Id == attId);
            Assert.Equal(existingThumb, saved.ThumbnailPath);
            Assert.Equal(720, saved.Width);
            Assert.Equal(1280, saved.Height);
            Assert.Equal(14.2, saved.DurationSeconds);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BackfillVideoMetadata_EnforcesMembershipAndDeletedMessageGuards()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-auth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var u1 = t.AddUser("VA1");
            var u2 = t.AddUser("VA2");
            var outsider = t.AddUser("VA3");
            var dm = await new ChatService(t.Verify()).CreateDirectRoomAsync(u1.Id, u2.Id, default);
            var attId = Guid.NewGuid();
            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, FileName = "priv.mov", FileSize = 100, MimeType = "video/quicktime",
                SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/priv.mov", CreatedAt = DateTime.UtcNow
            });
            await t.Db.SaveChangesAsync();
            var msg = await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [attId]), default);

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();

            // Unauthenticated -> 401
            var httpAnon = MakeFormHttpContext(null, new() { ["durationSeconds"] = "5" }, MakeJpegBytes(100, 100));
            var (sAnon, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpAnon, t.Verify(), nas, env, default), httpAnon);
            Assert.Equal(401, sAnon);

            // Non-member -> 404
            var httpOut = MakeFormHttpContext(outsider.Nik, new() { ["durationSeconds"] = "5" }, MakeJpegBytes(100, 100));
            var (sOut, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpOut, t.Verify(), nas, env, default), httpOut);
            Assert.Equal(404, sOut);

            // Deleted message -> 404 even for member
            await new ChatService(t.Verify()).DeleteMessageAsync(u1.Id, msg.Message!.Id, false, default);
            var httpDel = MakeFormHttpContext(u1.Nik, new() { ["durationSeconds"] = "5" }, MakeJpegBytes(100, 100));
            var (sDel, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpDel, t.Verify(), nas, env, default), httpDel);
            Assert.Equal(404, sDel);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BackfillVideoMetadata_RejectsNonVideoAndInvalidOrOversizedPosters_AndIgnoresOutOfBoundsNumbers()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var u1 = t.AddUser("VV1");
            var u2 = t.AddUser("VV2");
            var dm = await new ChatService(t.Verify()).CreateDirectRoomAsync(u1.Id, u2.Id, default);
            var pdfId = Guid.NewGuid();
            var vidId = Guid.NewGuid();

            t.Db.ChatAttachments.AddRange(
                new IPop.Core.Entities.ChatAttachment { Id = pdfId, FileName = "doc.pdf", FileSize = 100, MimeType = "application/pdf", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/doc.pdf", CreatedAt = DateTime.UtcNow },
                new IPop.Core.Entities.ChatAttachment { Id = vidId, FileName = "clip.mp4", FileSize = 100, MimeType = "video/mp4", SynologyServer = "local", SynologyPath = $"chat-files/{dm.Id:N}/clip.mp4", CreatedAt = DateTime.UtcNow }
            );
            await t.Db.SaveChangesAsync();
            await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [pdfId, vidId]), default);

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();

            // Non-video attachment -> 422
            var httpPdf = MakeFormHttpContext(u1.Nik, null, MakeJpegBytes(100, 100));
            var (sPdf, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(pdfId, httpPdf, t.Verify(), nas, env, default), httpPdf);
            Assert.Equal(422, sPdf);

            // Corrupt poster -> 422
            var httpBad = MakeFormHttpContext(u1.Nik, null, "not-a-jpeg"u8.ToArray());
            var (sBad, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(vidId, httpBad, t.Verify(), nas, env, default), httpBad);
            Assert.Equal(422, sBad);

            // Oversized (> 2MB) poster -> 422
            var httpBig = MakeFormHttpContext(u1.Nik, null, new byte[ChatEndpoints.MaxPosterBytes + 1]);
            var (sBig, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(vidId, httpBig, t.Verify(), nas, env, default), httpBig);
            Assert.Equal(422, sBig);

            // Decompression bomb (> 40 MP) -> 422
            var httpMp = MakeFormHttpContext(u1.Nik, null, MakePngBytes(7000, 6000));
            var (sMp, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(vidId, httpMp, t.Verify(), nas, env, default), httpMp);
            Assert.Equal(422, sMp);

            // Out-of-bounds width/height/duration are ignored cleanly; valid poster still succeeds with poster dims
            var httpBounds = MakeFormHttpContext(u1.Nik, new() { ["width"] = "99999", ["height"] = "0", ["durationSeconds"] = "999999" }, MakeJpegBytes(240, 160));
            var (sBounds, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(vidId, httpBounds, t.Verify(), nas, env, default), httpBounds);
            Assert.Equal(200, sBounds);
            var saved = await t.Verify().ChatAttachments.SingleAsync(a => a.Id == vidId);
            Assert.Equal(240, saved.Width);
            Assert.Equal(160, saved.Height);
            Assert.Null(saved.DurationSeconds);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ForwardMessage_AndChatStateUpdate_PreserveVideoMetadata()
    {
        using var t = new TestDb();
        var u1 = t.AddUser("VF1");
        var u2 = t.AddUser("VF2");
        var u3 = t.AddUser("VF3");
        var svc = new ChatService(t.Verify());
        var dm1 = await svc.CreateDirectRoomAsync(u1.Id, u2.Id, default);
        var dm2 = await svc.CreateDirectRoomAsync(u1.Id, u3.Id, default);

        var vidId = Guid.NewGuid();
        t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
        {
            Id = vidId, FileName = "fwd.mov", FileSize = 2000, MimeType = "video/quicktime",
            SynologyServer = "local", SynologyPath = $"chat-files/{dm1.Id:N}/fwd.mov",
            ThumbnailPath = $"chat-files/{dm1.Id:N}/fwd.thumb.jpg",
            Width = 720, Height = 1280, DurationSeconds = 6.5, CreatedAt = DateTime.UtcNow
        });
        await t.Db.SaveChangesAsync();

        var sent = await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(dm1.Id, "(attachment)", Guid.NewGuid(), null, null, [vidId]), default);
        var fwd = await new ChatService(t.Verify()).ForwardMessageAsync(u1.Id, sent.Message!.Id, dm2.Id, Guid.NewGuid(), default);
        Assert.True(fwd.Success);
        var fwdAtt = Assert.Single(fwd.Message!.Attachments);
        Assert.Equal(720, fwdAtt.Width);
        Assert.Equal(1280, fwdAtt.Height);
        Assert.Equal(6.5, fwdAtt.DurationSeconds);
        Assert.NotNull(fwdAtt.ThumbnailUrl);

        using var ctx = CreateUiContext();
        var chatState = ctx.Services.GetRequiredService<ChatState>();
        var legacyAtt = new AttachmentDto(Guid.NewGuid(), "old.mov", 500, "video/quicktime", null);
        chatState.ActiveMessages.Add(new MessageDto(
            Guid.NewGuid(), dm1.Id, u1.Id, "U1", "VF1", "text", "(attachment)",
            DateTime.UtcNow, null, false, null, null, null, null, 0, null, [legacyAtt], [], [], false, Guid.NewGuid()));

        AttachmentDto? notified = null;
        chatState.AttachmentMetadataUpdated += a => notified = a;
        chatState.UpdateAttachmentMetadata(legacyAtt with { ThumbnailUrl = $"/api/chat/attachments/{legacyAtt.Id}/thumbnail", Width = 640, Height = 360, DurationSeconds = 11.2 });

        var updated = Assert.Single(chatState.ActiveMessages[0].Attachments);
        Assert.Equal($"/api/chat/attachments/{legacyAtt.Id}/thumbnail", updated.ThumbnailUrl);
        Assert.Equal(640, updated.Width);
        Assert.Equal(360, updated.Height);
        Assert.Equal(11.2, updated.DurationSeconds);
        Assert.NotNull(notified);
    }

    [Fact]
    public async Task BackfillVideoMetadata_RejectsMemberWhoLeftRoom()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-left-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var u1 = t.AddUser("VL1");
            var u2 = t.AddUser("VL2");
            var room = t.AddRoom("group", "Team");
            t.AddMember(room.Id, u1.Id, "admin");
            var u2Member = t.AddMember(room.Id, u2.Id, "member");

            var attId = Guid.NewGuid();
            var relDir = $"chat-files/{room.Id:N}";
            Directory.CreateDirectory(Path.Combine(root, relDir));
            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = attId, FileName = "clip.mp4", FileSize = 512, MimeType = "video/mp4",
                SynologyServer = "local", SynologyPath = $"{relDir}/clip.mp4", CreatedAt = DateTime.UtcNow
            });
            await t.Db.SaveChangesAsync();
            await new ChatService(t.Verify()).SendMessageAsync(u1.Id, new SendMessageRequest(room.Id, "(attachment)", Guid.NewGuid(), null, null, [attId]), default);

            u2Member.LeftAt = DateTime.UtcNow;
            await t.Db.SaveChangesAsync();

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();
            var httpLeft = MakeFormHttpContext(u2.Nik, new() { ["durationSeconds"] = "5" }, MakeJpegBytes(100, 100));
            var (sLeft, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpLeft, t.Verify(), nas, env, default), httpLeft);
            Assert.Equal(404, sLeft);

            var httpActive = MakeFormHttpContext(u1.Nik, new() { ["durationSeconds"] = "5" }, MakeJpegBytes(100, 100));
            var (sActive, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpActive, t.Verify(), nas, env, default), httpActive);
            Assert.Equal(200, sActive);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BackfillVideoMetadata_RejectsCrossRoomPendingAttachment()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-xroom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var t = new TestDb();
            var uA = t.AddUser("VXA");
            var uB = t.AddUser("VXB");
            var uLeft = t.AddUser("VXL");
            var roomA = t.AddRoom("group", "Room A");
            var roomB = t.AddRoom("group", "Room B");
            t.AddMember(roomA.Id, uA.Id);
            t.AddMember(roomA.Id, uLeft.Id, leftAt: DateTime.UtcNow);
            t.AddMember(roomB.Id, uB.Id);

            var pendingId = Guid.NewGuid();
            var relDir = $"chat-files/{roomA.Id:N}";
            Directory.CreateDirectory(Path.Combine(root, relDir));
            t.Db.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
            {
                Id = pendingId, MessageId = null, FileName = "pending.mov", FileSize = 1024, MimeType = "video/quicktime",
                SynologyServer = "local", SynologyPath = $"{relDir}/pending.mov", CreatedAt = DateTime.UtcNow
            });
            await t.Db.SaveChangesAsync();

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();

            var httpOther = MakeFormHttpContext(uB.Nik, new() { ["durationSeconds"] = "4" }, MakeJpegBytes(120, 90));
            var (sOther, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(pendingId, httpOther, t.Verify(), nas, env, default), httpOther);
            Assert.Equal(404, sOther);

            var httpLeft = MakeFormHttpContext(uLeft.Nik, new() { ["durationSeconds"] = "4" }, MakeJpegBytes(120, 90));
            var (sLeft, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(pendingId, httpLeft, t.Verify(), nas, env, default), httpLeft);
            Assert.Equal(404, sLeft);

            var httpOwner = MakeFormHttpContext(uA.Nik, new() { ["durationSeconds"] = "4" }, MakeJpegBytes(120, 90));
            var (sOwner, _) = await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(pendingId, httpOwner, t.Verify(), nas, env, default), httpOwner);
            Assert.Equal(200, sOwner);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BackfillVideoMetadata_ConcurrentRequests_AreSafeAndIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipop-vid-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "race.db");
            var connStr = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 10 }.ToString();
            var opts = new DbContextOptionsBuilder<IPopDbContext>().UseSqlite(connStr).Options;

            Guid attId;
            string u1Nik = "VR1", u2Nik = "VR2";
            using (var setup = new IPopDbContext(opts))
            {
                await setup.Database.EnsureCreatedAsync();
                await setup.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=10000;");
                var now = DateTime.UtcNow;
                var u1 = new User { Id = Guid.NewGuid(), Nik = u1Nik, Name = "User VR1", Email = "vr1@t.co", IsActive = true, CreatedAt = now, UpdatedAt = now };
                var u2 = new User { Id = Guid.NewGuid(), Nik = u2Nik, Name = "User VR2", Email = "vr2@t.co", IsActive = true, CreatedAt = now, UpdatedAt = now };
                setup.Users.AddRange(u1, u2);
                await setup.SaveChangesAsync();

                var dm = await new ChatService(setup).CreateDirectRoomAsync(u1.Id, u2.Id, default);
                attId = Guid.NewGuid();
                var relDir = $"chat-files/{dm.Id:N}";
                Directory.CreateDirectory(Path.Combine(root, relDir));
                setup.ChatAttachments.Add(new IPop.Core.Entities.ChatAttachment
                {
                    Id = attId, FileName = "race.mp4", FileSize = 2048, MimeType = "video/mp4",
                    SynologyServer = "local", SynologyPath = $"{relDir}/race.mp4", CreatedAt = now
                });
                await setup.SaveChangesAsync();
                await new ChatService(setup).SendMessageAsync(u1.Id, new SendMessageRequest(dm.Id, "(attachment)", Guid.NewGuid(), null, null, [attId]), default);
            }

            var env = new TestEnv(root);
            var nas = new NoNasFileAccess();
            var httpA = MakeFormHttpContext(u1Nik, new() { ["width"] = "640", ["height"] = "360", ["durationSeconds"] = "8.5" }, MakeJpegBytes(320, 180, 10, 200, 10));
            var httpB = MakeFormHttpContext(u2Nik, new() { ["width"] = "640", ["height"] = "360", ["durationSeconds"] = "8.5" }, MakeJpegBytes(320, 180, 200, 10, 10));

            using var dbA = new IPopDbContext(opts);
            using var dbB = new IPopDbContext(opts);
            var results = await Task.WhenAll(
                Task.Run(async () => await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpA, dbA, nas, env, default), httpA)),
                Task.Run(async () => await ExecResultAsync(await ChatEndpoints.BackfillVideoMetadataAsync(attId, httpB, dbB, nas, env, default), httpB)));

            Assert.Equal(200, results[0].Status);
            Assert.Equal(200, results[1].Status);
            Assert.Equal(results[0].Body, results[1].Body);

            using var verify = new IPopDbContext(opts);
            var saved = await verify.ChatAttachments.SingleAsync(a => a.Id == attId);
            Assert.NotNull(saved.ThumbnailPath);
            Assert.True(File.Exists(Path.Combine(root, saved.ThumbnailPath!)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task ChatAttachment_LazyVideoMeta_DoesNotLoopObserve_AndAbortsOnDispose()
    {
        using var ctx = CreateUiContext();
        var vid = new AttachmentDto(Guid.NewGuid(), "legacy.mov", 1024, "video/quicktime", null);
        var cut = ctx.Render<IPop.Web.Components.ChatAttachment>(p => p.Add(x => x.Attachment, vid));

        Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "ipopVideoGallery.observeLazyVideo");

        // ApplyCachedLazyVideoMetaAsync must NOT reset lazyObservedFor and re-trigger observeLazyVideo.
        await cut.InvokeAsync(() => cut.Instance.ApplyCachedLazyVideoMetaAsync(new IPop.Web.Components.ChatAttachment.LazyVideoMetaDto
        {
            Width = 640, Height = 360, DurationSeconds = 4.0, PosterUrl = "blob:cached", PosterSize = 42
        }));
        Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "ipopVideoGallery.observeLazyVideo");

        // ApplyLazyVideoMetaAsync without auth (POST skipped/failed) must also NOT loop or revoke owned blob.
        var vid2 = new AttachmentDto(Guid.NewGuid(), "legacy2.mov", 1024, "video/quicktime", null);
        var cut2 = ctx.Render<IPop.Web.Components.ChatAttachment>(p => p.Add(x => x.Attachment, vid2));
        await cut2.InvokeAsync(() => cut2.Instance.ApplyLazyVideoMetaAsync(new IPop.Web.Components.ChatAttachment.LazyVideoMetaDto
        {
            Width = 720, Height = 1280, DurationSeconds = 7.0, PosterUrl = "blob:fresh", PosterBase64 = "YWJj", PosterSize = 55
        }));
        Assert.Equal(2, ctx.JSInterop.Invocations.Count(i => i.Identifier == "ipopVideoGallery.observeLazyVideo"));

        // Disposing component causes PrepareLazyVideoStreamAsync to return "aborted" (never "failed") and never revokes lazyQueue blob.
        cut2.Instance.Dispose();
        var prep = await cut2.Instance.PrepareLazyVideoStreamAsync();
        Assert.Equal("aborted", prep.Status);
        Assert.Null(prep.Url);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.revokeBlob");
    }
}
