using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using IPop.Web.Components;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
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
}
