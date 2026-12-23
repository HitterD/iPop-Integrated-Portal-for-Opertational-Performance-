using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace IPop.Tests;

/// Sticker storage that cannot be written or read answers like the attachment upload does (503 storage_unavailable), logs no path or
/// name, and leaves neither a row nor half a file. The disk really fails: a file sits where the folder has to be made.
public class StickerStorageFailureTests : IDisposable
{
    private const string Name = "Slip Gaji Budi Hartono";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipop-stickerfail-" + Guid.NewGuid().ToString("N"));
    private readonly ChatNikPrivacyWorld _w = new();
    private readonly ChatLogCapture _log = new();

    public StickerStorageFailureTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _w.Dispose();
        try { Directory.Delete(_root, true); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // NAS down too: the local fallback is the one that fails
    public async Task Upload_to_an_unwritable_disk_answers_503_and_stores_nothing(bool nasDown)
    {
        Block("chat-files");
        var (app, client) = await Start(nasDown
            ? ChatLogNas.Fake(upload: (dir, file) => new SynoException($"Synology HTTP 500 at {dir}/{file}", 1800))
            : ChatLogNas.Fake(hasAccount: false));
        await using var running = app;

        var res = await client.SendAsync(Upload());

        await AssertRefused(res);
    }

    [Fact]
    public async Task Sticker_from_attachment_on_an_unwritable_disk_answers_the_same_503()
    {
        var a = Attachment();
        Block("chat-files/stickers");
        var (app, client) = await Start(ChatLogNas.Fake(hasAccount: false));
        await using var running = app;

        var res = await client.SendAsync(ChatNikPrivacyWorld.Req(HttpMethod.Post, $"/api/chat/stickers/from-attachment/{a.Id}", ChatNikPrivacyWorld.MeNik));

        await AssertRefused(res);
    }

    /// A proxy that answers 200 with an HTML page makes the NAS upload throw JsonException, not SynoException.
    [Fact]
    public async Task NAS_upload_that_fails_in_an_unexpected_way_falls_back_to_local_disk()
    {
        var (app, client) = await Start(ChatLogNas.Fake(upload: (dir, file) => new JsonException($"'<' is an invalid start of a value. {dir}/{Name}")));
        await using var running = app;

        var res = await client.SendAsync(Upload());

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var row = Assert.Single(_w.T.Verify().ChatStickers);
        Assert.Equal("local", row.StorageServer);
        Assert.True(File.Exists(Path.Combine(_root, row.StoragePath)));
        Assert.Contains(_log.Chat(), l => l.Contains("JsonException"));
        foreach (var (_, text) in _log.Lines) Assert.DoesNotContain(Name, text);
    }

    [Fact]
    public async Task Upload_to_a_working_disk_still_stores_the_sticker()
    {
        var (app, client) = await Start(ChatLogNas.Fake(hasAccount: false));
        await using var running = app;

        var res = await client.SendAsync(Upload());

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var row = Assert.Single(_w.T.Verify().ChatStickers);
        Assert.True(File.Exists(Path.Combine(_root, row.StoragePath)));
    }

    [Fact]
    public async Task Unreadable_local_sticker_image_answers_503_and_is_not_cached()
    {
        var (app, client) = await Start(ChatLogNas.Fake(hasAccount: false));
        await using var running = app;
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Upload())).StatusCode);
        var row = Assert.Single(_w.T.Verify().ChatStickers);
        var full = Path.Combine(_root, row.StoragePath);
        using var held = OperatingSystem.IsWindows() ? new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(full, UnixFileMode.None);

        var res = await client.GetAsync($"/api/chat/stickers/{row.Id}/image");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Contains("storage_unavailable", await res.Content.ReadAsStringAsync());
        Assert.DoesNotContain("immutable", res.Headers.CacheControl?.ToString() ?? "");
        Assert.Contains(_log.Chat(), l => l.Contains("(disk)"));
    }

    [Fact]
    public async Task A_write_that_breaks_halfway_leaves_no_file()
    {
        var full = Path.Combine(_root, "chat-files", "stickers", "half.webp");

        await Assert.ThrowsAsync<IOException>(() => StickerEndpoints.WriteLocalAsync(full, new BreaksHalfway(), default));

        Assert.False(File.Exists(full));
    }

    [Fact]
    public void The_editor_words_a_storage_failure_like_the_attachment_upload() =>
        Assert.Equal("The file server is not reachable right now. Try again in a moment.",
            IPop.Web.Components.Chat.StickerEditor.ErrorText("storage_unavailable"));

    private sealed class BreaksHalfway : MemoryStream
    {
        private bool _sent;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_sent) throw new IOException("There is not enough space on the disk.");
            _sent = true;
            buffer.Span[0] = 1;
            return new(1);
        }

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct) => Copy(destination, ct);

        private async Task Copy(Stream destination, CancellationToken ct)
        {
            var buffer = new byte[1];
            int read;
            while ((read = await ReadAsync(buffer, ct)) > 0) await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private async Task AssertRefused(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("storage_unavailable", body.GetProperty("code").GetString());
        Assert.Equal("Could not store the file. Try again in a moment.", body.GetProperty("message").GetString());
        var db = _w.T.Verify();
        Assert.Empty(db.ChatStickers);
        Assert.Empty(db.UserStickers);
        Assert.Contains(_log.Chat(), l => l.Contains("(disk)"));
        foreach (var (_, text) in _log.Lines)
        {
            Assert.DoesNotContain(Name, text);
            Assert.DoesNotContain(_root, text);   // the disk error quotes the full path
        }
    }

    private Task<(WebApplication App, HttpClient Client)> Start(IFileAccessService nas) => _w.StartAsync(
        app => app.MapStickers(),
        b =>
        {
            b.Environment.ContentRootPath = _root;
            b.Logging.AddProvider(_log).SetMinimumLevel(LogLevel.Trace).AddFilter("Microsoft", LogLevel.Warning);
            b.Services.AddSingleton(nas);
            b.Services.AddScoped<IStickerService>(sp => new StickerService(sp.GetRequiredService<IPopDbContext>()));
        });

    /// Puts a file where a folder has to be, so creating it fails like a broken or read-only disk.
    private void Block(string relative)
    {
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "x");
    }

    private static byte[] Png()
    {
        using var image = new Image<Rgba32>(8, 8);
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static HttpRequestMessage Upload()
    {
        var part = new ByteArrayContent(Png());
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var request = ChatNikPrivacyWorld.Req(HttpMethod.Post, "/api/chat/stickers", ChatNikPrivacyWorld.MeNik);
        request.Content = new MultipartFormDataContent { { part, "file", $"{Name}.png" } };
        return request;
    }

    /// A readable picture of a group message, on this server's disk.
    private ChatAttachment Attachment()
    {
        var relative = $"chat-files/{_w.Group.Id:N}/{Guid.NewGuid():N}_{Name}.png";
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, Png());
        var message = _w.T.AddMessage(_w.Group.Id, _w.Me.Id, "(attachment)");
        var row = new ChatAttachment
        {
            Id = Guid.NewGuid(), MessageId = message.Id, FileName = $"{Name}.png", FileSize = 1, MimeType = "image/png",
            SynologyServer = "local", SynologyPath = relative, CreatedAt = DateTime.UtcNow,
        };
        _w.T.Db.ChatAttachments.Add(row);
        _w.T.Db.SaveChanges();
        return row;
    }
}
