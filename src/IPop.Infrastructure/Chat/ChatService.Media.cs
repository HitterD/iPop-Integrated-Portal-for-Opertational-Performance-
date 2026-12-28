using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Chat;

public sealed partial class ChatService
{
    private static readonly HashSet<string> VisualMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".svg", ".avif",
        ".mp4", ".m4v", ".webm", ".mov", ".avi", ".mkv", ".wmv", ".flv", ".3gp", ".mpeg", ".mpg", ".ogv"
    };

    /// Visual media only (image/* excluding heic/heif + video/*), ordered newest-first,
    /// carrying message + sender context for the room media gallery lightbox & filmstrip.
    public async Task<IReadOnlyList<RoomMediaItemDto>> GetRoomMediaAsync(
        Guid roomId, Guid userId, CancellationToken ct, int take = 300)
    {
        var isMember = await db.ChatRoomMembers.AsNoTracking()
            .AnyAsync(m => m.RoomId == roomId && m.UserId == userId && m.LeftAt == null, ct);
        if (!isMember) return [];

        var settings = await db.ChatRoomUserSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.RoomId == roomId && s.UserId == userId, ct);

        var msgQuery = db.ChatMessages.AsNoTracking()
            .Where(m => m.RoomId == roomId && !m.IsDeleted);
        if (settings?.ClearedAt is not null)
            msgQuery = msgQuery.Where(m => m.CreatedAt > settings.ClearedAt.Value);

        var limit = Math.Clamp(take, 1, 500);
        var rows = await (
            from a in db.ChatAttachments.AsNoTracking()
            join m in msgQuery on a.MessageId equals m.Id
            join u in db.Users.AsNoTracking() on m.SenderId equals u.Id into users
            from sender in users.DefaultIfEmpty()
            where a.MimeType.StartsWith("image/")
                || a.MimeType.StartsWith("video/")
                || a.MimeType == ""
                || a.MimeType == "application/octet-stream"
            orderby m.CreatedAt descending, a.CreatedAt descending
            select new
            {
                a.Id,
                a.FileName,
                a.FileSize,
                a.MimeType,
                a.ThumbnailPath,
                a.Width,
                a.Height,
                a.DurationSeconds,
                MessageId = m.Id,
                m.SenderId,
                SenderName = sender != null ? sender.Name : "Unknown",
                SenderNik = sender != null ? sender.Nik : "Unknown",
                SenderPhotoPath = sender != null ? sender.PhotoPath : null,
                MessageCreatedAt = m.CreatedAt,
                Caption = m.Content
            }
        ).Take(limit * 2).ToListAsync(ct);

        return rows
            .Where(r => IsVisualMedia(r.MimeType, r.FileName))
            .Take(limit)
            .Select(r => new RoomMediaItemDto(
                new AttachmentDto(
                    r.Id,
                    r.FileName,
                    r.FileSize,
                    r.MimeType,
                    r.ThumbnailPath != null ? $"/api/chat/attachments/{r.Id}/thumbnail" : null,
                    r.Width,
                    r.Height,
                    r.DurationSeconds),
                r.MessageId,
                r.SenderId,
                r.SenderName,
                r.SenderNik,
                !string.IsNullOrWhiteSpace(r.SenderPhotoPath) ? $"/api/photos/{r.SenderPhotoPath}" : null,
                r.MessageCreatedAt,
                string.IsNullOrWhiteSpace(r.Caption) || r.Caption.Trim() == "(attachment)" || PollVotes.IsPollLike(r.Caption) ? null : r.Caption))   // a poll's JSON (voters) is never a caption
            .ToList();
    }

    internal static bool IsVisualMedia(string? mimeType, string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "");
        if (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase))
            return false;

        var mime = mimeType?.Trim() ?? "";
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return !mime.Equals("image/heic", StringComparison.OrdinalIgnoreCase)
                && !mime.Equals("image/heif", StringComparison.OrdinalIgnoreCase);
        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return true;

        return (string.IsNullOrEmpty(mime) || mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrEmpty(ext)
            && VisualMediaExtensions.Contains(ext);
    }

    /// Fills only null/missing video metadata fields so lazy backfill is strictly idempotent.
    public static bool ApplyMissingVideoMetadata(
        ChatAttachment attachment,
        string? thumbnailPath,
        int? width,
        int? height,
        double? durationSeconds)
    {
        var changed = false;
        if (string.IsNullOrEmpty(attachment.ThumbnailPath) && !string.IsNullOrWhiteSpace(thumbnailPath))
        {
            attachment.ThumbnailPath = thumbnailPath;
            changed = true;
        }
        if (attachment.Width is null or <= 0 && width is >= 1 and <= 16384)
        {
            attachment.Width = width;
            changed = true;
        }
        if (attachment.Height is null or <= 0 && height is >= 1 and <= 16384)
        {
            attachment.Height = height;
            changed = true;
        }
        if (attachment.DurationSeconds is null && durationSeconds is { } dur && double.IsFinite(dur) && dur >= 0 && dur <= 86400)
        {
            attachment.DurationSeconds = dur;
            changed = true;
        }
        return changed;
    }

    /// Persists missing video metadata fields atomically via conditional DB updates (WHERE field IS NULL).
    public static async Task<bool> PersistVideoMetadataAsync(
        IPopDbContext db,
        ChatAttachment attachment,
        string? thumbnailPath,
        int? width,
        int? height,
        double? durationSeconds,
        CancellationToken ct)
    {
        var validThumb = string.IsNullOrEmpty(attachment.ThumbnailPath) && !string.IsNullOrWhiteSpace(thumbnailPath)
            ? thumbnailPath : null;
        var validWidth = attachment.Width is null or <= 0 && width is >= 1 and <= 16384
            ? width : null;
        var validHeight = attachment.Height is null or <= 0 && height is >= 1 and <= 16384
            ? height : null;
        var validDur = attachment.DurationSeconds is null && durationSeconds is { } dur && double.IsFinite(dur) && dur >= 0 && dur <= 86400
            ? durationSeconds : null;

        if (validThumb is null && validWidth is null && validHeight is null && validDur is null)
            return false;

        var rows = 0;
        var id = attachment.Id;
        if (validThumb is not null)
        {
            rows += await db.ChatAttachments
                .Where(a => a.Id == id && (a.ThumbnailPath == null || a.ThumbnailPath == ""))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ThumbnailPath, validThumb), ct);
        }
        if (validWidth is not null)
        {
            rows += await db.ChatAttachments
                .Where(a => a.Id == id && (a.Width == null || a.Width <= 0))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Width, validWidth), ct);
        }
        if (validHeight is not null)
        {
            rows += await db.ChatAttachments
                .Where(a => a.Id == id && (a.Height == null || a.Height <= 0))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Height, validHeight), ct);
        }
        if (validDur is not null)
        {
            rows += await db.ChatAttachments
                .Where(a => a.Id == id && a.DurationSeconds == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.DurationSeconds, validDur), ct);
        }

        await db.Entry(attachment).ReloadAsync(ct);
        return rows > 0;
    }
}
