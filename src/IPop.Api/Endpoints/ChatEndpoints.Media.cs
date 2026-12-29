using System.Collections.Concurrent;
using System.Globalization;
using IPop.Api.Chat;
using IPop.Api.Rbac;
using IPop.Application.Chat;
using IPop.Application.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;

namespace IPop.Api.Endpoints;

public static partial class ChatEndpoints
{
    public const string UploadRateLimitPolicy = "chat-upload";
    public const int MaxImageMegapixels = 40;
    internal const int ImageThumbMaxEdge = 960;
    internal const int VideoPosterMaxEdge = 1280;
    internal const long MaxPosterBytes = 2L * 1024 * 1024;
    internal const long MaxAttachmentRequestBytes = 5 * 50L * 1024 * 1024 + 5 * MaxPosterBytes + 2L * 1024 * 1024;
    private const string FallbackMime = "application/octet-stream";

    internal enum ThumbResult { Ok, TooManyPixels, Failed }

    private sealed class GateEntry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private static readonly ConcurrentDictionary<Guid, GateEntry> ThumbGates = new();

    private static GateEntry AcquireGate(Guid id)
    {
        while (true)
        {
            var entry = ThumbGates.GetOrAdd(id, static _ => new GateEntry());
            lock (entry)
            {
                if (entry.RefCount < 0) continue;
                entry.RefCount++;
                return entry;
            }
        }
    }

    private static void ReleaseGate(Guid id, GateEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore) entry.Semaphore.Release();
        lock (entry)
        {
            entry.RefCount--;
            if (entry.RefCount == 0)
            {
                entry.RefCount = -1;
                ThumbGates.TryRemove(KeyValuePair.Create(id, entry));
                entry.Semaphore.Dispose();
            }
        }
    }

    private static void MapAttachmentEndpoints(RouteGroupBuilder g)
    {
        // GET /api/chat/rooms/{roomId}/media?take=300 — visual media (image/* + video/*) with message context
        g.MapGet("/rooms/{roomId:guid}/media", async (Guid roomId, int? take,
            HttpContext http, IChatService svc, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            var items = await svc.GetRoomMediaAsync(roomId, userId.Value, ct, Math.Clamp(take ?? 300, 1, 500));
            return Results.Ok(items);
        });

        // POST /api/chat/attachments/upload — multipart: roomId, file(s), optional poster_{i}, width_{i}, height_{i}, duration_{i}
        g.MapPost("/attachments/upload", async (HttpContext http,
            IPopDbContext db, IFileAccessService fileSvc, IWebHostEnvironment env, IConfiguration cfg, CancellationToken ct,
            [Microsoft.AspNetCore.Mvc.FromServices] ChatFileCache? cache = null) =>
        {
            var userId = await GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();
            if (http.Request.ContentLength > MaxAttachmentRequestBytes)
                return Results.Json(new { code = "file_too_large", message = "Attachments are limited to 5 files of 50 MB each." }, statusCode: 413);

            http.Features.Set<Microsoft.AspNetCore.Http.Features.IFormFeature>(new Microsoft.AspNetCore.Http.Features.FormFeature(http.Request,
                new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = MaxAttachmentRequestBytes }));

            Task<bool> IsMemberAsync(Guid room) => db.ChatRoomMembers.AsNoTracking()
                .AnyAsync(m => m.RoomId == room && m.UserId == userId.Value && m.LeftAt == null, ct);
            IResult NotMember() =>
                Results.Json(new { code = "room_not_found", message = "Room does not exist or you are not a member." }, statusCode: 404);

            Guid? queryRoom = Guid.TryParse(http.Request.Query["roomId"], out var qr) ? qr : null;
            if (queryRoom is { } early && !await IsMemberAsync(early)) return NotMember();

            var form = await http.Request.ReadFormAsync(ct);
            if (!Guid.TryParse(form["roomId"].ToString(), out var roomId))
                return Results.Json(new { code = "room_id_required", message = "roomId is required." }, statusCode: 422);
            if (queryRoom is { } q && q != roomId)
                return Results.Json(new { code = "room_id_mismatch", message = "roomId differs between query and form." }, statusCode: 422);
            if (queryRoom is null && !await IsMemberAsync(roomId)) return NotMember();

            var files = form.Files.Where(f => !f.Name.StartsWith("poster_", StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count == 0)
                return Results.Json(new { code = "file_required", message = "At least one file is required." }, statusCode: 422);
            if (files.Count > 5)
                return Results.Json(new { code = "too_many_attachments", message = "Maximum 5 files per upload." }, statusCode: 422);

            const long maxFileSize = 50L * 1024 * 1024;
            foreach (var file in files)
            {
                if (file.Length > maxFileSize)
                    return Results.Json(new { code = "file_too_large", message = $"File '{file.FileName}' exceeds the 50MB limit." }, statusCode: 422);
            }

            var chatRoot = cfg["Synology:ChatFolder"]?.Trim().TrimEnd('/') ?? "/home/chat";
            if (!chatRoot.StartsWith('/')) chatRoot = "/" + chatRoot;
            var chatPath = $"{chatRoot}/{roomId}";
            var attachments = new List<AttachmentDto>();

            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var safeName = SanitizeFileName(file.FileName);
                var uniqueName = $"{Guid.NewGuid():N}_{safeName}";
                var mime = ResolveMime(safeName, file.ContentType);
                var isImage = IsImageMime(mime);
                var isVideo = IsVideoMime(mime);
                var isRaster = IsRasterImageMime(mime);
                var attachmentId = Guid.NewGuid();   // known up front so log lines can name the file without its name

                int? width = ParseBoundedInt(form[$"width_{i}"], 1, 16384);
                int? height = ParseBoundedInt(form[$"height_{i}"], 1, 16384);
                double? durationSeconds = isVideo ? ParseBoundedDouble(form[$"duration_{i}"], 0, 86400) : null;

                string? thumbName = null;
                byte[]? thumbBytes = null;

                if (isRaster)
                {
                    thumbName = $"{Path.GetFileNameWithoutExtension(uniqueName)}.thumb.jpg";
                    await using var probe = file.OpenReadStream();
                    switch (TryCreateThumbnail(probe, ImageThumbMaxEdge, out thumbBytes, out var imgW, out var imgH))
                    {
                        case ThumbResult.TooManyPixels:
                            return Results.Json(new { code = "image_too_large",
                                message = $"'{safeName}' is larger than {MaxImageMegapixels} megapixels. Send a smaller picture." }, statusCode: 422);
                        case ThumbResult.Ok:
                            width ??= imgW;
                            height ??= imgH;
                            break;
                        case ThumbResult.Failed:
                            http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("ChatEndpoints")
                                .LogInformation("No thumbnail for chat attachment {AttachmentId} (not decodable); the original is shown instead.", attachmentId);
                            break;
                    }
                }
                else if (isVideo)
                {
                    var poster = form.Files.GetFile($"poster_{i}");
                    if (poster is { Length: > 0 and <= MaxPosterBytes })
                    {
                        await using var posterStream = poster.OpenReadStream();
                        if (TryCreateThumbnail(posterStream, VideoPosterMaxEdge, out thumbBytes, out var pw, out var ph) == ThumbResult.Ok && thumbBytes is not null)
                        {
                            thumbName = $"{Path.GetFileNameWithoutExtension(uniqueName)}.thumb.jpg";
                            width ??= pw;
                            height ??= ph;
                        }
                    }
                }

                var storage = await StoreAttachmentBytesAsync(http, fileSvc, env, roomId, chatPath, uniqueName, attachmentId, file, thumbName, thumbBytes, isImage, ct);
                if (storage.Error is not null) return storage.Error;
                // The people in the room open it within seconds: their first look no longer waits for the NAS either.
                if (cache is not null && thumbBytes is not null && storage.Server != "local" && storage.ThumbnailPath is { } kept && kept != storage.StoredPath)
                    await cache.KeepAsync(storage.Server, kept, thumbBytes, ct);

                var attachment = new ChatAttachment
                {
                    Id = attachmentId,
                    MessageId = null,
                    FileName = safeName,
                    FileSize = file.Length,
                    MimeType = mime,
                    SynologyServer = storage.Server,
                    SynologyPath = storage.StoredPath,
                    ThumbnailPath = storage.ThumbnailPath,
                    Width = width,
                    Height = height,
                    DurationSeconds = durationSeconds,
                    CreatedAt = DateTime.UtcNow,
                };

                db.ChatAttachments.Add(attachment);
                attachments.Add(new AttachmentDto(
                    attachment.Id, attachment.FileName, attachment.FileSize,
                    attachment.MimeType,
                    attachment.ThumbnailPath != null ? $"/api/chat/attachments/{attachment.Id}/thumbnail" : null,
                    attachment.Width, attachment.Height, attachment.DurationSeconds));
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(attachments);
        }).RequirePermission("chat.send").DisableAntiforgery().RequireRateLimiting(UploadRateLimitPolicy)
          .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxAttachmentRequestBytes));

        // GET /api/chat/attachments/{id}/download?inline=true
        g.MapGet("/attachments/{id:guid}/download", async (Guid id, bool? inline,
            HttpContext http, IPopDbContext db, IFileAccessService fileSvc, IWebHostEnvironment env, CancellationToken ct,
            [Microsoft.AspNetCore.Mvc.FromServices] ChatFileCache? cache = null) =>
        {
            var userId = await GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();

            var attachment = await db.ChatAttachments.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (attachment is null || !await CanAccessAttachmentAsync(db, attachment, userId.Value, ct))
                return Results.Json(new { code = "not_found", message = "Attachment not found." }, statusCode: 404);

            var mime = await EnsureMimeAsync(db, attachment, ct);
            var name = inline == true ? null : attachment.FileName;

            if (TryLocalFile(env.ContentRootPath, attachment.SynologyServer, attachment.SynologyPath, out var localFile))
                return new LocalFileResult(CachedFile(http, Results.File(localFile, mime, name, enableRangeProcessing: true)), localFile);

            try
            {
                var stream = await OpenStoredAsync(IsVideoMime(mime) ? null : cache, fileSvc, attachment, attachment.SynologyPath, ct);
                return CachedFile(http, Results.File(stream, mime, name));
            }
            catch (SynoException ex) when (ex.IsAuthFailure)
            {
                return Results.Json(new { code = "synology_credential_required", message = ex.Message }, statusCode: 401);
            }
            catch (SynoException ex)
            {
                return Results.Json(new { code = "synology_error", message = ex.Message }, statusCode: 502);
            }
        });

        // GET /api/chat/attachments/{id}/thumbnail
        g.MapGet("/attachments/{id:guid}/thumbnail", async (Guid id,
            HttpContext http, IPopDbContext db, IFileAccessService fileSvc, IWebHostEnvironment env, CancellationToken ct,
            [Microsoft.AspNetCore.Mvc.FromServices] ChatFileCache? cache = null) =>
        {
            var userId = await GetUserIdAsync(http, db);
            if (userId is null) return Results.Unauthorized();

            var attachment = await db.ChatAttachments.FirstOrDefaultAsync(a => a.Id == id, ct);
            if (attachment is null || !await CanAccessAttachmentAsync(db, attachment, userId.Value, ct))
                return Results.Json(new { code = "not_found", message = "Attachment not found." }, statusCode: 404);

            var mime = await EnsureMimeAsync(db, attachment, ct);

            if (string.IsNullOrEmpty(attachment.ThumbnailPath))
            {
                if (!IsImageMime(mime))
                    return Results.Json(new { code = "no_thumbnail", message = "No thumbnail available for this attachment." }, statusCode: 404);

                if (!IsRasterImageMime(mime))
                {
                    attachment.ThumbnailPath = attachment.SynologyPath;
                    await db.SaveChangesAsync(ct);
                }
                else
                {
                    var generated = await TryBackfillThumbnailAsync(db, fileSvc, env, attachment, ct);
                    if (!generated)
                        return Results.Json(new { code = "no_thumbnail", message = "No thumbnail available for this attachment." }, statusCode: 404);
                }
            }

            var thumbMime = attachment.ThumbnailPath!.EndsWith(".thumb.jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : mime;
            if (TryLocalFile(env.ContentRootPath, attachment.SynologyServer, attachment.ThumbnailPath, out var localThumb))
                return new LocalFileResult(CachedFile(http, Results.File(localThumb, thumbMime, fileDownloadName: null, enableRangeProcessing: true)), localThumb);

            try
            {
                var stream = await OpenStoredAsync(cache, fileSvc, attachment, attachment.ThumbnailPath, ct);
                return CachedFile(http, Results.File(stream, thumbMime));
            }
            catch (SynoException ex) when (ex.IsAuthFailure)
            {
                return Results.Json(new { code = "synology_credential_required", message = ex.Message }, statusCode: 401);
            }
            catch (SynoException ex)
            {
                return Results.Json(new { code = "synology_error", message = ex.Message }, statusCode: 502);
            }
        });

        // POST /api/chat/attachments/{id:guid}/video-metadata — idempotent lazy client-side backfill for video poster/duration/dimensions
        g.MapPost("/attachments/{id:guid}/video-metadata", (Guid id,
            HttpContext http, IPopDbContext db, IFileAccessService fileSvc, IWebHostEnvironment env, CancellationToken ct) =>
            BackfillVideoMetadataAsync(id, http, db, fileSvc, env, ct))
          .DisableAntiforgery()
          .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxPosterBytes + 256 * 1024));
    }

    public sealed record VideoMetadataResponse(Guid Id, string? ThumbnailUrl, int? Width, int? Height, double? DurationSeconds);

    internal static async Task<IResult> BackfillVideoMetadataAsync(
        Guid id, HttpContext http, IPopDbContext db, IFileAccessService fileSvc, IWebHostEnvironment env, CancellationToken ct)
    {
        var userId = await GetUserIdAsync(http, db);
        if (userId is null) return Results.Unauthorized();

        var attachment = await db.ChatAttachments.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (attachment is null || !await CanAccessAttachmentAsync(db, attachment, userId.Value, ct))
            return Results.Json(new { code = "not_found", message = "Attachment not found." }, statusCode: 404);

        var mime = await EnsureMimeAsync(db, attachment, ct);
        if (!IsVideoMime(mime))
            return Results.Json(new { code = "not_video", message = "Attachment is not a video." }, statusCode: 422);

        if (!http.Request.HasFormContentType)
            return Results.Json(new { code = "invalid_form", message = "Multipart form data is required." }, statusCode: 422);

        http.Features.Set<Microsoft.AspNetCore.Http.Features.IFormFeature>(new Microsoft.AspNetCore.Http.Features.FormFeature(http.Request,
            new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = MaxPosterBytes + 256 * 1024 }));

        var form = await http.Request.ReadFormAsync(ct);
        var poster = form.Files.GetFile("poster") ?? form.Files.FirstOrDefault();
        var width = ParseBoundedInt(form["width"], 1, 16384);
        var height = ParseBoundedInt(form["height"], 1, 16384);
        var durationSeconds = ParseBoundedDouble(form["durationSeconds"], 0, 86400)
            ?? ParseBoundedDouble(form["duration"], 0, 86400);

        byte[]? thumbBytes = null;
        if (poster is not null)
        {
            if (poster.Length <= 0)
                return Results.Json(new { code = "invalid_poster", message = "Poster file is empty." }, statusCode: 422);
            if (poster.Length > MaxPosterBytes)
                return Results.Json(new { code = "poster_too_large", message = "Poster exceeds the 2 MB limit." }, statusCode: 422);

            await using var posterStream = poster.OpenReadStream();
            switch (TryCreateThumbnail(posterStream, VideoPosterMaxEdge, out thumbBytes, out var pw, out var ph))
            {
                case ThumbResult.TooManyPixels:
                    return Results.Json(new { code = "image_too_large", message = $"Poster exceeds {MaxImageMegapixels} megapixels." }, statusCode: 422);
                case ThumbResult.Failed:
                    return Results.Json(new { code = "invalid_poster", message = "Poster is not a valid image." }, statusCode: 422);
                case ThumbResult.Ok:
                    width ??= pw;
                    height ??= ph;
                    break;
            }
        }

        if (thumbBytes is null && string.IsNullOrEmpty(attachment.ThumbnailPath)
            && width is null && height is null && durationSeconds is null)
        {
            return Results.Json(new { code = "poster_required", message = "Poster or valid video metadata is required." }, statusCode: 422);
        }

        var gate = AcquireGate(id);
        var acquired = false;
        try
        {
            await gate.Semaphore.WaitAsync(ct);
            acquired = true;

            await db.Entry(attachment).ReloadAsync(ct);
            var needsThumb = string.IsNullOrEmpty(attachment.ThumbnailPath);
            var needsWidth = attachment.Width is null or <= 0;
            var needsHeight = attachment.Height is null or <= 0;
            var needsDuration = attachment.DurationSeconds is null;

            if (!needsThumb && !needsWidth && !needsHeight && !needsDuration)
                return Results.Ok(ToVideoMetadataResponse(attachment));

            string? storedThumbPath = null;
            if (needsThumb && thumbBytes is not null)
            {
                try
                {
                    // Re-check latest persisted path right before writing storage so concurrent nodes never overwrite.
                    var existingPath = await db.ChatAttachments.AsNoTracking()
                        .Where(a => a.Id == id)
                        .Select(a => a.ThumbnailPath)
                        .FirstOrDefaultAsync(ct);
                    if (string.IsNullOrEmpty(existingPath))
                        storedThumbPath = await SaveThumbnailBytesAsync(fileSvc, env, attachment, thumbBytes, ct);
                }
                catch (SynoException ex) when (ex.IsAuthFailure)
                {
                    return Results.Json(new { code = "synology_credential_required", message = ex.Message }, statusCode: 401);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("ChatEndpoints");
                    logger?.LogWarning("Failed to persist lazy video poster for attachment {AttachmentId}: {Error}", id, ChatLogText.Failure(ex));
                    return Results.Json(new { code = "storage_unavailable", message = "Could not store video thumbnail." }, statusCode: 503);
                }
            }

            await ChatService.PersistVideoMetadataAsync(db, attachment, storedThumbPath, width, height, durationSeconds, ct);
            return Results.Ok(ToVideoMetadataResponse(attachment));
        }
        finally
        {
            ReleaseGate(id, gate, acquired);
        }
    }

    private static VideoMetadataResponse ToVideoMetadataResponse(ChatAttachment a) => new(
        a.Id,
        a.ThumbnailPath != null ? $"/api/chat/attachments/{a.Id}/thumbnail" : null,
        a.Width,
        a.Height,
        a.DurationSeconds);

    internal static async Task<(string Server, string StoredPath, string? ThumbnailPath, IResult? Error)> StoreAttachmentBytesAsync(
        HttpContext http, IFileAccessService fileSvc, IWebHostEnvironment env, Guid roomId,
        string chatPath, string uniqueName, Guid attachmentId, IFormFile file,
        string? thumbName, byte[]? thumbBytes, bool isImage, CancellationToken ct)
    {
        if (fileSvc.HasServiceAccount)
        {
            try
            {
                await using (var upload = file.OpenReadStream())
                    await fileSvc.UploadAsServiceAsync(chatPath, uniqueName, upload, ct);
                var server = fileSvc.ServiceServer!;
                var storedPath = $"{chatPath}/{uniqueName}";
                string? thumbnailPath = null;

                if (thumbBytes is not null && thumbName is not null)
                {
                    try
                    {
                        await using var thumbStream = new MemoryStream(thumbBytes);
                        await fileSvc.UploadAsServiceAsync(chatPath, thumbName, thumbStream, ct);
                        thumbnailPath = $"{chatPath}/{thumbName}";
                    }
                    catch
                    {
                        thumbnailPath = isImage ? storedPath : null;
                    }
                }
                else if (isImage)
                {
                    thumbnailPath = storedPath;
                }

                return (server, storedPath, thumbnailPath, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("ChatEndpoints");
                logger?.LogWarning("Synology service-account upload failed for attachment {AttachmentId} in room {RoomId} to {Server}: {Error}",
                    attachmentId, roomId, fileSvc.ServiceServer, ChatLogText.Failure(ex));
                return ("", "", null, Results.Json(new { code = "storage_unavailable",
                    message = "The file server is not reachable right now. Try again in a moment." }, statusCode: 503));
            }
        }

        var log = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("ChatEndpoints");
        log?.LogWarning("No Synology service account configured (Synology:ServiceAccount:Username/Password) — chat attachment {AttachmentId} in room {RoomId} stored on local disk instead of the NAS.",
            attachmentId, roomId);

        // An I/O error here quotes the full path, which the framework would log if it escaped.
        try
        {
            var dir = Path.Combine(env.ContentRootPath, "chat-files", roomId.ToString("N"));
            Directory.CreateDirectory(dir);
            var full = Path.Combine(dir, uniqueName);
            await using (var fs = File.Create(full))
            await using (var src = file.OpenReadStream())
                await src.CopyToAsync(fs, ct);

            var localStoredPath = Path.Combine("chat-files", roomId.ToString("N"), uniqueName).Replace('\\', '/');
            string? localThumbPath = null;

            if (thumbBytes is not null && thumbName is not null)
            {
                var thumbFull = Path.Combine(dir, thumbName);
                await File.WriteAllBytesAsync(thumbFull, thumbBytes, ct);
                localThumbPath = Path.Combine("chat-files", roomId.ToString("N"), thumbName).Replace('\\', '/');
            }
            else if (isImage)
            {
                localThumbPath = localStoredPath;
            }

            return ("local", localStoredPath, localThumbPath, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.LogWarning("Chat attachment {AttachmentId} in room {RoomId}: local disk write failed: {Error}", attachmentId, roomId, ChatLogText.Failure(ex));
            return ("", "", null, Results.Json(new { code = "storage_unavailable",
                message = "Could not store the file. Try again in a moment." }, statusCode: 503));
        }
    }

    private static int? ParseBoundedInt(string? raw, int min, int max) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) && val >= min && val <= max ? val : null;

    private static double? ParseBoundedDouble(string? raw, double min, double max) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && double.IsFinite(val) && val >= min && val <= max ? val : null;

    internal static async Task<bool> CanAccessAttachmentAsync(IPopDbContext db, ChatAttachment attachment, Guid userId, CancellationToken ct)
    {
        if (attachment.MessageId is not null)
        {
            return await db.ChatMessages.AsNoTracking()
                .Where(m => m.Id == attachment.MessageId && !m.IsDeleted)
                .Join(db.ChatRoomMembers.AsNoTracking(), m => m.RoomId, rm => rm.RoomId, (m, rm) => rm)
                .AnyAsync(rm => rm.UserId == userId && rm.LeftAt == null, ct);
        }
        if (TryParseRoomIdFromChatPath(attachment.SynologyPath, out var pendingRoomId) ||
            (attachment.ThumbnailPath is not null && TryParseRoomIdFromChatPath(attachment.ThumbnailPath, out pendingRoomId)))
        {
            return await db.ChatRoomMembers.AsNoTracking()
                .AnyAsync(rm => rm.RoomId == pendingRoomId && rm.UserId == userId && rm.LeftAt == null, ct);
        }
        return false;
    }

    private static bool TryParseRoomIdFromChatPath(string? path, out Guid roomId)
    {
        roomId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Guid.TryParse(seg, out roomId)) return true;
        }
        return false;
    }

    internal static async Task<string> EnsureMimeAsync(IPopDbContext db, ChatAttachment attachment, CancellationToken ct)
    {
        var current = attachment.MimeType;
        var resolved = ResolveMime(attachment.FileName, current);
        if (!string.Equals(current, resolved, StringComparison.OrdinalIgnoreCase))
        {
            attachment.MimeType = resolved;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { }
        }
        return resolved;
    }

    internal static async Task<bool> TryBackfillThumbnailAsync(IPopDbContext db, IFileAccessService fileSvc,
        IWebHostEnvironment env, ChatAttachment attachment, CancellationToken ct)
    {
        var gate = AcquireGate(attachment.Id);
        var acquired = false;
        try
        {
            await gate.Semaphore.WaitAsync(ct);
            acquired = true;
            var made = await db.ChatAttachments.AsNoTracking().Where(a => a.Id == attachment.Id).Select(a => a.ThumbnailPath).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrEmpty(made)) { attachment.ThumbnailPath = made; return true; }
            return await BackfillThumbnailCoreAsync(db, fileSvc, env, attachment, ct);
        }
        finally
        {
            ReleaseGate(attachment.Id, gate, acquired);
        }
    }

    private static async Task<bool> BackfillThumbnailCoreAsync(IPopDbContext db, IFileAccessService fileSvc,
        IWebHostEnvironment env, ChatAttachment attachment, CancellationToken ct)
    {
        try
        {
            await using var source = new MemoryStream();
            if (TryLocalFile(env.ContentRootPath, attachment.SynologyServer, attachment.SynologyPath, out var localFile))
            {
                await using var fs = File.OpenRead(localFile);
                await fs.CopyToAsync(source, ct);
            }
            else
            {
                await using var remote = await DownloadAttachmentAsync(fileSvc, attachment.SynologyPath, ct);
                await remote.CopyToAsync(source, ct);
            }

            source.Position = 0;
            var maxEdge = IsVideoMime(await EnsureMimeAsync(db, attachment, ct)) ? VideoPosterMaxEdge : ImageThumbMaxEdge;
            if (TryCreateThumbnail(source, maxEdge, out var made, out _, out _) != ThumbResult.Ok || made is null) return false;
            var thumbPath = await SaveThumbnailBytesAsync(fileSvc, env, attachment, made, ct);
            var rows = await db.ChatAttachments
                .Where(a => a.Id == attachment.Id && (a.ThumbnailPath == null || a.ThumbnailPath == ""))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ThumbnailPath, thumbPath), ct);
            if (rows == 0)
            {
                var existing = await db.ChatAttachments.AsNoTracking()
                    .Where(a => a.Id == attachment.Id)
                    .Select(a => a.ThumbnailPath)
                    .FirstOrDefaultAsync(ct);
                attachment.ThumbnailPath = existing ?? thumbPath;
            }
            else
            {
                attachment.ThumbnailPath = thumbPath;
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (SynoException) { return false; }
        catch (ImageFormatException)
        {
            try
            {
                await db.ChatAttachments
                    .Where(a => a.Id == attachment.Id && (a.ThumbnailPath == null || a.ThumbnailPath == ""))
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ThumbnailPath, attachment.SynologyPath), ct);
                await db.Entry(attachment).ReloadAsync(ct);
                return !string.IsNullOrEmpty(attachment.ThumbnailPath);
            }
            catch { return false; }
        }
        catch { return false; }
    }

    private static async Task<string> SaveThumbnailBytesAsync(
        IFileAccessService fileSvc, IWebHostEnvironment env, ChatAttachment attachment, byte[] thumbBytes, CancellationToken ct)
    {
        var storedName = Path.GetFileNameWithoutExtension(attachment.SynologyPath);
        var thumbName = $"{storedName}.thumb.jpg";
        var dir = Path.GetDirectoryName(attachment.SynologyPath)?.Replace('\\', '/') ?? "";

        if (attachment.SynologyServer == "local")
        {
            var chatFilesRoot = Path.GetFullPath(Path.Combine(env.ContentRootPath, "chat-files"));
            var absDir = Path.GetFullPath(Path.Combine(env.ContentRootPath, dir));
            var prefix = chatFilesRoot.EndsWith(Path.DirectorySeparatorChar) ? chatFilesRoot : chatFilesRoot + Path.DirectorySeparatorChar;
            if (!absDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !absDir.Equals(chatFilesRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid local attachment path.");
            Directory.CreateDirectory(absDir);
            await File.WriteAllBytesAsync(Path.Combine(absDir, thumbName), thumbBytes, ct);
            return string.IsNullOrEmpty(dir) ? thumbName : $"{dir}/{thumbName}";
        }

        if (!fileSvc.HasServiceAccount)
            throw new SynoException("No Synology service account is configured on the server.", failure: NasFailure.NoCredential);

        await using var thumbStream = new MemoryStream(thumbBytes);
        await fileSvc.UploadAsServiceAsync(dir, thumbName, thumbStream, ct);
        return string.IsNullOrEmpty(dir) ? thumbName : $"{dir}/{thumbName}";
    }

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".jpe"] = "image/jpeg",
        [".png"] = "image/png", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".bmp"] = "image/bmp", [".tif"] = "image/tiff", [".tiff"] = "image/tiff",
        [".svg"] = "image/svg+xml", [".ico"] = "image/x-icon",
        [".heic"] = "image/heic", [".heif"] = "image/heif", [".avif"] = "image/avif",
        [".pdf"] = "application/pdf",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".dot"] = "application/msword",
        [".dotx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.template",
        [".rtf"] = "application/rtf",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".xlsm"] = "application/vnd.ms-excel.sheet.macroEnabled.12",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown",
        [".csv"] = "text/csv", [".tsv"] = "text/tab-separated-values",
        [".json"] = "application/json", [".xml"] = "application/xml",
        [".yml"] = "text/yaml", [".yaml"] = "text/yaml",
        [".html"] = "text/html", [".htm"] = "text/html", [".css"] = "text/css",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4", [".aac"] = "audio/aac", [".flac"] = "audio/flac",
        [".opus"] = "audio/opus", [".webm"] = "video/webm",
        [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo", [".mkv"] = "video/x-matroska",
        [".wmv"] = "video/x-ms-wmv", [".flv"] = "video/x-flv", [".3gp"] = "video/3gpp",
        [".mpeg"] = "video/mpeg", [".mpg"] = "video/mpeg", [".ogv"] = "video/ogg",
        [".zip"] = "application/zip", [".rar"] = "application/vnd.rar",
        [".7z"] = "application/x-7z-compressed", [".tar"] = "application/x-tar",
        [".gz"] = "application/gzip",
    };

    internal static string ResolveMime(string? fileName, string? headerContentType)
    {
        var header = headerContentType?.Trim();
        if (!string.IsNullOrEmpty(header))
        {
            var semi = header.IndexOf(';');
            if (semi >= 0) header = header[..semi].Trim();
        }

        var ext = Path.GetExtension(fileName ?? "");
        var fromExt = !string.IsNullOrEmpty(ext) && MimeByExtension.TryGetValue(ext, out var mapped) ? mapped : null;

        var headerIsUseful = !string.IsNullOrEmpty(header)
            && !header.Equals(FallbackMime, StringComparison.OrdinalIgnoreCase)
            && header.Contains('/');

        if (headerIsUseful && fromExt is not null && header!.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
            && fromExt.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            return fromExt;

        return headerIsUseful ? header! : fromExt ?? FallbackMime;
    }

    private static bool IsImageMime(string? contentType) =>
        contentType is not null && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool IsVideoMime(string? contentType) =>
        contentType is not null && contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    private static bool IsRasterImageMime(string? contentType) => contentType?.ToLowerInvariant() is
        "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp" or "image/tiff";

    internal static Task<Stream> DownloadAttachmentAsync(IFileAccessService fileSvc, string path, CancellationToken ct)
    {
        if (!fileSvc.HasServiceAccount)
            throw new SynoException("No Synology service account is configured on the server.", failure: NasFailure.NoCredential);
        return fileSvc.DownloadAsServiceAsync(path, ct);
    }

    /// A NAS file of an attachment the caller was just allowed to read, from the local copy when there is one.
    private static Task<Stream> OpenStoredAsync(ChatFileCache? cache, IFileAccessService fileSvc, ChatAttachment a, string path, CancellationToken ct) =>
        cache is null ? DownloadAttachmentAsync(fileSvc, path, ct)
            : cache.OpenAsync(a.SynologyServer, path, path == a.SynologyPath ? a.FileSize : null, c => DownloadAttachmentAsync(fileSvc, path, c), ct);

    private static IResult CachedFile(HttpContext http, IResult file)
    {
        http.Response.Headers.CacheControl = "private, max-age=604800, immutable";
        return file;
    }

    internal static bool TryLocalFile(string contentRoot, string server, string? relative, out string full)
    {
        full = "";
        if (server is not "local" || string.IsNullOrWhiteSpace(relative)) return false;
        var root = Path.GetFullPath(Path.Combine(contentRoot, "chat-files"));
        full = Path.GetFullPath(Path.Combine(contentRoot, relative));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            full = "";
            return false;
        }
        return true;
    }

    internal static string SanitizeFileName(string? name)
    {
        var raw = Path.GetFileName(name ?? "");
        if (string.IsNullOrWhiteSpace(raw)) return "file";
        var cleaned = string.Concat(raw.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }

    internal static ThumbResult TryCreateThumbnail(Stream input, int maxEdge, out byte[]? thumb) =>
        TryCreateThumbnail(input, maxEdge, out thumb, out _, out _);

    internal static ThumbResult TryCreateThumbnail(Stream input, int maxEdge, out byte[]? thumb, out int? width, out int? height)
    {
        thumb = null;
        width = null;
        height = null;
        try
        {
            var info = Image.Identify(input);
            if ((long)info.Width * info.Height > MaxImageMegapixels * 1_000_000L) return ThumbResult.TooManyPixels;
            width = info.Width;
            height = info.Height;
            input.Position = 0;
            var options = info.Width > maxEdge || info.Height > maxEdge
                ? new SixLabors.ImageSharp.Formats.DecoderOptions { TargetSize = new Size(maxEdge, maxEdge), MaxFrames = 1 }
                : new SixLabors.ImageSharp.Formats.DecoderOptions { MaxFrames = 1 };   // a still: never decode a whole animation
            using var image = Image.Load(options, input);
            if (image.Width > maxEdge || image.Height > maxEdge)
                image.Mutate(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(maxEdge, maxEdge) }));
            using var ms = new MemoryStream();
            image.SaveAsJpeg(ms, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 85 });
            thumb = ms.ToArray();
            return ThumbResult.Ok;
        }
        catch (Exception e) when (e is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
        {
            return ThumbResult.Failed;
        }
    }
}
