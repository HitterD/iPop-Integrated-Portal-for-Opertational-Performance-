using IPop.Application.Files;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;

namespace IPop.Api.Endpoints;

/// Pictures in the meeting chat, deleting a message, and the chat in a meeting's details. The files are stored the way the
/// Chat module stores its own; who may see them is decided here, by the meeting and not by a chat room.
public static class MeetingChatEndpoints
{
    /// Five pictures, the text and the multipart lines around them.
    internal const long MaxRequestBytes = MeetingChat.MaxImages * MeetingChat.MaxImageBytes + 1024 * 1024;

    public static void MapMeetingChat(this RouteGroupBuilder g)
    {
        // multipart: id (chosen by the client, so sending again never doubles), text?, 1–5 files. One message or nothing.
        g.MapPost("/{key}/chat/images", (string key, HttpContext http, IPopDbContext db, IMeetingChatService chat, IFileAccessService files,
                IWebHostEnvironment env, IConfiguration cfg, CancellationToken ct, [FromServices] ChatFileCache? cache = null) =>
                SendAsync(key, http, db, chat, files, env, cfg, cache, ct))
            .DisableAntiforgery().RequireRateLimiting(ChatEndpoints.UploadRateLimitPolicy).WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        g.MapGet("/chat/images/{id:guid}", (Guid id, bool? download, HttpContext http, IPopDbContext db, IFileAccessService files,
            IWebHostEnvironment env, CancellationToken ct, [FromServices] ChatFileCache? cache = null) =>
            FileAsync(id, thumbnail: false, download == true, http, db, files, env, cache, ct));
        g.MapGet("/chat/images/{id:guid}/thumbnail", (Guid id, HttpContext http, IPopDbContext db, IFileAccessService files,
            IWebHostEnvironment env, CancellationToken ct, [FromServices] ChatFileCache? cache = null) =>
            FileAsync(id, thumbnail: true, false, http, db, files, env, cache, ct));

        g.MapDelete("/chat/messages/{id:guid}", (Guid id, HttpContext http, IPopDbContext db, IMeetingChatService chat, CancellationToken ct) =>
            DeleteAsync(id, http, db, chat, ct));

        g.MapGet("/meetings/{id:guid}/chat", async (Guid id, HttpContext http, IPopDbContext db, IMeetingChatService chat, CancellationToken ct) =>
            await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me ? Results.Unauthorized()
                : await chat.MeetingHistoryAsync(me, id, ct) is { } h ? Results.Ok(h) : NotFound());
        g.MapGet("/meetings/{id:guid}/chat/summary", async (Guid id, HttpContext http, IPopDbContext db, IMeetingChatService chat, CancellationToken ct) =>
            await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me ? Results.Unauthorized()
                : await chat.SummaryAsync(me, id, ct) is { } s ? Results.Ok(s) : NotFound());
    }

    private static IResult Refuse(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult NotFound() => Refuse(404, "not_found", "Not found.");

    public static async Task<IResult> DeleteAsync(Guid id, HttpContext http, IPopDbContext db, IMeetingChatService chat, CancellationToken ct)
    {
        if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
        return await chat.DeleteAsync(me, id, ct) switch
        {
            null => Results.NoContent(),
            "forbidden" => Refuse(403, "forbidden", "Only the sender or the meeting organizer can delete this message."),
            _ => NotFound(),
        };
    }

    public static async Task<IResult> SendAsync(string key, HttpContext http, IPopDbContext db, IMeetingChatService chat, IFileAccessService files,
        IWebHostEnvironment env, IConfiguration cfg, ChatFileCache? cache, CancellationToken ct)
    {
        if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
        if (!http.Request.HasFormContentType) return Refuse(422, "file_required", "Choose a picture first.");
        if (http.Request.ContentLength > MaxRequestBytes) return Refuse(413, "file_too_large", "Pictures can be at most 10 MB each, five at a time.");
        // Before reading up to 50 MB from someone who is not in the meeting.
        var (meeting, denied) = await chat.MaySendAsync(me, key, ct);
        if (meeting is not { } meetingId) return MeetingRoomEndpoints.ChatSendResponse(new(null, denied));

        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions { MultipartBodyLengthLimit = MaxRequestBytes }));
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return Refuse(413, "file_too_large", "Pictures can be at most 10 MB each, five at a time."); }
        if (!Guid.TryParse(form["id"], out var messageId) || messageId == Guid.Empty) return Refuse(422, "id_required", "id is required.");
        if (form.Files.Count == 0) return Refuse(422, "file_required", "Choose a picture first.");
        if (form.Files.Count > MeetingChat.MaxImages) return Refuse(422, "too_many_images", $"Send at most {MeetingChat.MaxImages} pictures at a time.");
        var text = form["text"].ToString().ReplaceLineEndings("\n");
        if (text.Trim().Length > MeetingChat.MaxLength) return MeetingRoomEndpoints.ChatSendResponse(new(null, "too_long"));
        if (await chat.SentAsync(me, meetingId, messageId, ct) is { } already) return Results.Ok(already);

        // Every file is checked before the first one is stored. A damaged picture is left out; the rest still goes.
        var broken = new List<string>();
        var pictures = new List<(IFormFile File, string Name, string Mime, byte[] Thumb, int Width, int Height)>();
        foreach (var file in form.Files)
        {
            var name = ChatEndpoints.SanitizeFileName(file.FileName);
            if (file.Length > MeetingChat.MaxImageBytes) return Refuse(422, "file_too_large", $"'{name}' is larger than 10 MB.");
            await using var content = file.OpenReadStream();
            if (Inspect(content) is not { } format)
            {
                if (!StartsAsPicture(content)) return Refuse(422, "not_supported", $"'{name}' is not a JPG, PNG, WebP or GIF picture.");
                broken.Add(name);
                continue;
            }
            content.Position = 0;
            var (made, thumb, w, h) = Thumbnail(content);
            if (made == ChatEndpoints.ThumbResult.TooManyPixels)
                return Refuse(422, "image_too_large", $"'{name}' is larger than {ChatEndpoints.MaxImageMegapixels} megapixels. Send a smaller picture.");
            if (made != ChatEndpoints.ThumbResult.Ok || thumb is null) { broken.Add(name); continue; }
            var (width, height) = format.Turned ? (h!.Value, w!.Value) : (w!.Value, h!.Value);
            pictures.Add((file, NameFor(name, format.Extensions), format.Mime, thumb, width, height));
        }

        if (pictures.Count == 0)
        {
            if (text.Trim().Length == 0) return Refuse(422, "not_supported", $"'{broken[0]}' cannot be opened as a picture.");
            var alone = await chat.SendAsync(me, key, text, ct, messageId);
            return MeetingRoomEndpoints.ChatSendResponse(WithRefused(alone, broken));
        }

        // A file server that takes a file and then says nothing would leave the sender on "Sending" for the gateway's 30 minutes.
        var patience = TimeSpan.FromSeconds(cfg.GetValue("MeetingRooms:ChatUploadTimeoutSeconds", 60));
        var folder = $"/{(cfg["Synology:ChatFolder"] ?? "/home/chat").Trim().Trim('/')}/meetings/{meetingId}";
        var stored = new List<MeetingChatStoredImage>();
        var tried = new List<(Guid Id, string Path, string Thumbnail)>();   // written down before the upload: it can stop halfway
        var local = !files.HasServiceAccount;
        var saved = false;
        try
        {
            foreach (var p in pictures)
            {
                var id = Guid.NewGuid();
                var unique = $"{id:N}{Path.GetExtension(p.Name)}";
                var place = local ? $"chat-files/{meetingId:N}" : folder;   // as StoreAttachmentBytesAsync does
                tried.Add((id, $"{place}/{unique}", $"{place}/{id:N}.thumb.jpg"));
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(patience);
                (string Server, string StoredPath, string? ThumbnailPath, IResult? Error) s;
                try { s = await ChatEndpoints.StoreAttachmentBytesAsync(http, files, env, meetingId, folder, unique, id, p.File, $"{id:N}.thumb.jpg", p.Thumb, isImage: true, deadline.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Silent(); }
                if (s.Error is not null) return s.Error;
                // A thumbnail that timed out is swallowed inside: a silent file server must not count as sent.
                if (deadline.IsCancellationRequested && !ct.IsCancellationRequested) return Silent();
                stored.Add(new(id, p.Name, p.File.Length, p.Mime, s.Server, s.StoredPath, s.ThumbnailPath, p.Width, p.Height));
                if (cache is not null && s.Server != "local" && s.ThumbnailPath is { } kept && kept != s.StoredPath)
                    await cache.KeepAsync(s.Server, kept, p.Thumb, ct);
            }
            var result = await chat.SendImagesAsync(me, key, meetingId, messageId, text, stored, ct);
            // A second try that arrived while the first was still saving gets the first one's message: these copies go.
            saved = result.Message?.Images?.Any(i => i.Id == stored[0].Id) == true;
            return MeetingRoomEndpoints.ChatSendResponse(WithRefused(result, broken));
        }
        finally
        {
            if (!saved) await DiscardAsync(http, db, files, cache, env, meetingId, local ? "local" : files.ServiceServer!, tried, [.. stored.Select(x => x.Id)]);
        }
    }

    private static IResult Silent() => Refuse(503, "storage_unavailable", "The file server is not reachable right now. Try again in a moment.");

    private static MeetingChatResult WithRefused(MeetingChatResult result, List<string> broken) =>
        broken.Count == 0 || result.Message is not { } m ? result : result with { Message = m with { Refused = broken } };

    /// The first bytes say JPG, PNG, WebP or GIF: a picture that is damaged, not some other kind of file.
    private static bool StartsAsPicture(Stream content)
    {
        content.Position = 0;
        Span<byte> head = stackalloc byte[12];
        head = head[..content.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)];
        return head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) || head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47])
            || head.StartsWith("GIF8"u8) || (head.Length == 12 && head.StartsWith("RIFF"u8) && head[8..].SequenceEqual("WEBP"u8));
    }

    /// Cancelled, refused or failed: nothing was sent, so nothing stays in storage, the picture whose upload was cut off included.
    /// What cannot be removed now is written down as a picture without a message: the clean-up tries until it is gone.
    private static async Task DiscardAsync(HttpContext http, IPopDbContext db, IFileAccessService files, ChatFileCache? cache, IWebHostEnvironment env,
        Guid meetingId, string server, List<(Guid Id, string Path, string Thumbnail)> tried, HashSet<Guid> complete)
    {
        var log = http.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger("MeetingChat");
        db.ChangeTracker.Clear();   // a message that failed to save must not be saved with the rows below
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var i in tried)
        {
            try
            {
                // The answer to a commit can be lost: never remove the file of a picture that was saved after all.
                if (await db.MeetingChatImages.AsNoTracking().AnyAsync(x => x.Id == i.Id)) continue;
                var gone = false;
                try { gone = await MeetingChatCleanup.DeleteFilesAsync(i.Id, server, i.Path, i.Thumbnail, files, cache, env.ContentRootPath, log, wait.Token); }
                catch (OperationCanceledException) { }
                if (gone && complete.Contains(i.Id)) continue;   // an upload cut off just now can still finish on the file server: look again later
                db.MeetingChatImages.Add(new MeetingChatImage
                {
                    Id = i.Id, MessageId = Guid.Empty, MeetingId = meetingId, FileName = "unsent", MimeType = "", StorageServer = server,
                    StoragePath = i.Path, ThumbnailPath = i.Thumbnail, CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }
            catch (Exception e) { log?.LogWarning("Meeting chat: unsent picture {ImageId} left in storage ({Error})", i.Id, e.GetType().Name); }
        }
    }

    /// The real format, from the bytes. Null for anything but JPG, PNG, WebP and GIF (SVG has no such signature).
    /// Turned: the camera's rotation mark swaps width and height on screen.
    internal static (string Mime, string[] Extensions, bool Turned)? Inspect(Stream content)
    {
        try
        {
            var info = Image.Identify(content);
            (string, string[])? kind = info.Metadata.DecodedImageFormat?.DefaultMimeType switch
            {
                "image/jpeg" => ("image/jpeg", [".jpg", ".jpeg"]),
                "image/png" => ("image/png", [".png"]),
                "image/webp" => ("image/webp", [".webp"]),
                "image/gif" => ("image/gif", [".gif"]),
                _ => null,
            };
            if (kind is not { } k) return null;
            var turned = info.Metadata.ExifProfile?.TryGetValue(ExifTag.Orientation, out var o) == true && o.Value is >= 5 and <= 8;
            return (k.Item1, k.Item2, turned);
        }
        // A damaged file makes the decoder throw almost anything (null reference, index out of range, …).
        catch (Exception) { return null; }
    }

    private static (ChatEndpoints.ThumbResult Made, byte[]? Thumb, int? Width, int? Height) Thumbnail(Stream content)
    {
        try
        {
            var made = ChatEndpoints.TryCreateThumbnail(content, ChatEndpoints.ImageThumbMaxEdge, out var thumb, out var width, out var height);
            return (made, thumb, width, height);
        }
        catch (Exception) { return (ChatEndpoints.ThumbResult.Failed, null, null, null); }   // as in Inspect
    }

    /// Keeps the name but never an extension that says something else than the content.
    private static string NameFor(string name, string[] extensions) =>
        extensions.Contains(Path.GetExtension(name).ToLowerInvariant()) ? name : Path.GetFileNameWithoutExtension(name) + extensions[0];

    /// GET …/chat/images/{id}[/thumbnail]: checked on every request. The browser may keep a copy but has to ask before using it,
    /// so a deleted picture, or one of a meeting someone was taken off, is refused from then on.
    public static async Task<IResult> FileAsync(Guid id, bool thumbnail, bool download, HttpContext http, IPopDbContext db, IFileAccessService files,
        IWebHostEnvironment env, ChatFileCache? cache, CancellationToken ct)
    {
        if (await MeetingRoomEndpoints.UserIdAsync(http, db, ct) is not { } me) return Results.Unauthorized();
        var found = await db.MeetingChatImages.AsNoTracking().Where(i => i.Id == id && db.MeetingChatMessages.Any(m => m.Id == i.MessageId && m.DeletedAt == null))
            .Join(db.Meetings, i => i.MeetingId, m => m.Id, (i, m) => new { Image = i, Meeting = new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, null) })
            .FirstOrDefaultAsync(ct);
        if (found is null || !RoomAccess.MayEnter(await RoomAccess.RoleAsync(db, found.Meeting, me, ct))) return NotFound();

        var image = found.Image;
        var path = thumbnail && image.ThumbnailPath is { } t ? t : image.StoragePath;
        var mime = path == image.StoragePath ? image.MimeType : "image/jpeg";
        var tag = $"\"{id:N}{(path == image.StoragePath ? "" : "-t")}\"";
        http.Response.Headers.CacheControl = "private, no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ETag = tag;
        if (http.Request.Headers.IfNoneMatch.ToString() == tag) return Results.StatusCode(304);
        var name = download ? image.FileName : null;
        if (image.StorageServer == "local")
            return ChatEndpoints.TryLocalFile(env.ContentRootPath, image.StorageServer, path, out var local) ? Results.File(local, mime, name) : NotFound();
        try
        {
            Task<Stream> Nas(CancellationToken c) => ChatEndpoints.DownloadAttachmentAsync(files, path, c);
            var stream = cache is null ? await Nas(ct)
                : await cache.OpenAsync(image.StorageServer, path, path == image.StoragePath ? image.FileSize : null, Nas, ct);
            return Results.File(stream, mime, name);
        }
        catch (SynoException) { return Refuse(502, "storage_unavailable", "The file server is not reachable right now. Try again in a moment."); }
    }
}
