using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Hall;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// Pictures, deleting, and the chat in the meeting's details, during and after it. Everyone who reads or deletes needs a
/// role in that meeting (<see cref="RoomAccess.RoleAsync"/>); Admin has no bypass.
public sealed partial class MeetingChatService
{
    /// Deleting waits this long for the file server; the clean-up finishes what is left.
    private static readonly TimeSpan DeleteWait = TimeSpan.FromSeconds(10);

    public async Task<(Guid? MeetingId, string? Error)> MaySendAsync(Guid userId, string key, CancellationToken ct)
    {
        var gate = await GateAsync(userId, key, ct);
        return gate.Error is null ? (gate.MeetingId, null) : (null, gate.Error);
    }

    public async Task<MeetingChatMessageDto?> SentAsync(Guid userId, Guid meetingId, Guid id, CancellationToken ct) =>
        (await LinesAsync(db.MeetingChatMessages.AsNoTracking().Where(m => m.Id == id && m.UserId == userId && m.MeetingId == meetingId), ct)).FirstOrDefault();

    public async Task<MeetingChatResult> SendImagesAsync(Guid userId, string key, Guid meetingId, Guid id, string? text,
        IReadOnlyList<MeetingChatStoredImage> images, CancellationToken ct)
    {
        var body = text?.ReplaceLineEndings("\n").Trim() ?? "";   // a multipart form sends CRLF
        if (images.Count == 0) return new(null, "empty");
        if (body.Length > MeetingChat.MaxLength) return new(null, "too_long");
        // Again: the upload may have taken minutes, and the person can have been taken off the meeting since.
        var gate = await GateAsync(userId, key, ct);
        if (gate.Error is { } error) return new(null, error);
        return gate.MeetingId != meetingId ? new(null, "no_booking") : await SaveAsync(userId, key, meetingId, id, body, images, gate.Now, ct);
    }

    public async Task<MeetingChatSummaryDto?> SummaryAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var (meeting, role) = await MeetingAsync(userId, meetingId, ct);
        if (meeting is null || !RoomAccess.MayEnter(role)) return null;
        var lines = db.MeetingChatMessages.AsNoTracking().Where(m => m.MeetingId == meetingId && m.Kind == MeetingChat.KindText && m.DeletedAt == null);
        return new(await lines.CountAsync(ct), await db.MeetingChatImages.CountAsync(i => lines.Any(m => m.Id == i.MessageId), ct),
            await KeptUntilAsync(meeting, ct));
    }

    public async Task<MeetingChatHistoryDto?> MeetingHistoryAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var (meeting, role) = await MeetingAsync(userId, meetingId, ct);
        if (meeting is null || !RoomAccess.MayEnter(role)) return null;
        return new(await NewestAsync(meetingId, MeetingChat.DetailLimit, ct), await KeptUntilAsync(meeting, ct), role == "organizer");
    }

    public async Task<string?> DeleteAsync(Guid userId, Guid messageId, CancellationToken ct)
    {
        var row = await db.MeetingChatMessages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == messageId && m.Kind == MeetingChat.KindText, ct);
        if (row is null) return "not_found";
        var (meeting, role) = await MeetingAsync(userId, row.MeetingId, ct);
        if (meeting is null || !RoomAccess.MayEnter(role)) return "not_found";
        if (row.UserId != userId && role != "organizer") return "forbidden";
        if (row.DeletedAt is null)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            // The text is wiped, not hidden. A server without this feature shows the stored sentence.
            await db.MeetingChatMessages.Where(m => m.Id == messageId && m.DeletedAt == null).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.DeletedAt, now).SetProperty(m => m.Text, MeetingChat.DeletedText), ct);
            if (now < meeting.EndAt + RoomAccess.MaxOverrun)   // nobody is in the room of a meeting long over
            {
                try
                {
                    await liveKit.SendDataAsync(media.Room(row.RoomKey, row.MeetingId),
                        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { id = messageId }, Json), MeetingChat.DeletedTopic, CancellationToken.None);
                }
                catch (Exception e) { log?.LogDebug(e, "Meeting room {Room}: chat deletion not relayed", row.RoomKey); }
            }
        }
        // Gone for everyone from here on; the files must follow even if the caller goes away.
        using var wait = new CancellationTokenSource(DeleteWait);
        try { await MeetingChatCleanup.DeleteImagesAsync(db, db.MeetingChatImages.Where(i => i.MessageId == messageId), files, cache, env?.ContentRootPath, log, wait.Token); }
        catch (Exception e) { log?.LogWarning("Meeting chat: pictures of message {MessageId} not removed yet ({Error}); the clean-up tries again", messageId, e.GetType().Name); }
        return null;
    }

    private async Task<(Booking? Meeting, string Role)> MeetingAsync(Guid userId, Guid meetingId, CancellationToken ct)
    {
        var b = await db.Meetings.AsNoTracking().Where(m => m.Id == meetingId)
            .Select(m => new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, null)).FirstOrDefaultAsync(ct);
        return b is null ? (null, "outsider") : (b, await RoomAccess.RoleAsync(db, b, userId, ct));
    }

    private async Task<DateTime> KeptUntilAsync(Booking meeting, CancellationToken ct)
    {
        var end = meeting.EndAt.AddDays(MeetingChat.KeepDays);
        var later = await db.MeetingChatMessages.Where(m => m.MeetingId == meeting.MeetingId).MaxAsync(m => m.KeepUntil, ct);
        return later > end ? later.Value : end;
    }
}
