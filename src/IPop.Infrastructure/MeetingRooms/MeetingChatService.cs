using System.Text.Json;
using IPop.Application.Files;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.MeetingRooms;

/// In-meeting chat (meeting rooms v2 §3): messages go through the API (stored per booking, linked to a running server
/// recording) and are then relayed to the LiveKit room on topic <see cref="MeetingChat.Topic"/>.
public sealed partial class MeetingChatService(IPopDbContext db, ILiveKitRoomAdmin liveKit, MeetingChatRateLimiter limiter,
    RoomOccupancyTracker? occupancyTracker = null, ILogger<MeetingChatService>? log = null, MeetingRoomMedia? mediaRooms = null, TimeProvider? timeProvider = null,
    IFileAccessService? files = null, ChatFileCache? cache = null, IHostEnvironment? env = null) : IMeetingChatService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly RoomOccupancyTracker occupancy = occupancyTracker ?? new RoomOccupancyTracker();
    private readonly MeetingRoomMedia media = mediaRooms ?? MeetingRoomMedia.Default;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<MeetingChatResult> SendAsync(Guid userId, string key, string? text, CancellationToken ct, Guid? id = null)
    {
        var body = text?.Trim() ?? "";
        if (body.Length == 0) return new(null, "empty");
        if (body.Length > MeetingChat.MaxLength) return new(null, "too_long");
        var gate = await GateAsync(userId, key, ct);
        return gate.Error is { } error ? new(null, error) : await SaveAsync(userId, key, gate.MeetingId, id, body, [], gate.Now, ct);
    }

    /// Who may post now: allowed in the room's current booking AND inside its LiveKit room.
    private async Task<(Guid MeetingId, DateTime Now, string? Error)> GateAsync(Guid userId, string key, CancellationToken ct)
    {
        if (!IsRoom(key)) return (default, default, "unknown_room");
        if (!liveKit.IsConfigured) return (default, default, "media_unavailable");
        (Booking? Booking, IReadOnlyList<LiveKitParticipant> People) session;
        try { session = await BookingMediaSession.ObserveAsync(db, liveKit, occupancy, media, key, clock.GetUtcNow().UtcDateTime, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return (default, default, "media_unavailable"); }
        if (session.Booking is null) return (default, default, "no_booking");
        var now = clock.GetUtcNow().UtcDateTime;
        var access = await RoomAccess.ForAsync(db, key, userId, now, occupancy.Snapshot(key, now), ct);
        if (access.Current is null) return (default, default, "no_booking");
        if (access.Current.MeetingId != session.Booking.MeetingId) return (default, default, "not_in_room");
        if (session.People.All(p => p.Identity != userId.ToString())) return (default, default, "not_in_room");
        if (!RoomAccess.MayEnter(access.Role)) return (default, default, "forbidden");
        return (access.Current.MeetingId, now, null);
    }

    private async Task<MeetingChatResult> SaveAsync(Guid userId, string key, Guid meetingId, Guid? id, string body,
        IReadOnlyList<MeetingChatStoredImage> images, DateTime now, CancellationToken ct)
    {
        if (id is { } known && await SentAsync(userId, meetingId, known, ct) is { } sent) return new(sent, null);
        if (!limiter.TryAcquire(userId, now)) return new(null, "rate_limited");
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "";
        var rec = await db.MeetingRecordings.AsNoTracking().Where(r => r.RoomKey == key && r.MeetingId == meetingId && r.Status == MeetingRecordingStatus.Recording)
            .Select(r => new { r.Id, r.StartedAt }).FirstOrDefaultAsync(ct);
        var row = new MeetingChatMessage
        {
            Id = id is { } own && own != Guid.Empty ? own : Guid.NewGuid(), MeetingId = meetingId, RoomKey = key, UserId = userId, Kind = MeetingChat.KindText,
            Text = body, SentAt = now, RecordingId = rec?.Id, OffsetSeconds = rec is null ? null : Offset(now, rec.StartedAt),
        };
        var rows = images.Select((x, n) => new MeetingChatImage
        {
            Id = x.Id, MessageId = row.Id, MeetingId = meetingId, Position = n, FileName = x.FileName, FileSize = x.FileSize, MimeType = x.MimeType,
            StorageServer = x.Server, StoragePath = x.Path, ThumbnailPath = x.ThumbnailPath, Width = x.Width, Height = x.Height, CreatedAt = now,
        }).ToList();
        db.MeetingChatMessages.Add(row);
        db.MeetingChatImages.AddRange(rows);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) when (id is not null)
        {
            // The same message sent twice at once: the other one was saved.
            db.ChangeTracker.Clear();
            return await SentAsync(userId, meetingId, id.Value, ct) is { } first ? new(first, null) : new(null, "duplicate_id");
        }
        var dto = Dto(row, name, rows);
        await RelayAsync(liveKit, media.Room(key, meetingId), dto, log);
        return new(dto, null);
    }

    public async Task<(IReadOnlyList<MeetingChatMessageDto>? Messages, string? Error)> HistoryAsync(Guid userId, string key, CancellationToken ct)
    {
        if (!IsRoom(key)) return (null, "unknown_room");
        IReadOnlyList<LiveKitParticipant> inside = [];
        if (liveKit.IsConfigured)
        {
            try { inside = (await BookingMediaSession.ObserveAsync(db, liveKit, occupancy, media, key, DateTime.UtcNow, ct)).People; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return (null, "media_unavailable"); }
        }
        var access = await AccessAsync(key, userId, inside, DateTime.UtcNow, ct);
        if (access.Current is null) return (null, "no_booking");
        if (!RoomAccess.MayEnter(access.Role)) return (null, "forbidden");
        var meetingId = access.Current.MeetingId;
        // The newest 500, shown oldest first.
        return (await NewestAsync(meetingId, MeetingChat.HistoryLimit, ct), null);
    }

    public async Task<IReadOnlyList<MeetingChatMessageDto>?> RecordingChatAsync(Guid userId, bool admin, Guid recordingId, CancellationToken ct)
    {
        // Same rule as MeetingRecordingService.CanViewAsync: people who were in the room while it recorded, and Admins.
        // Someone taken off the meeting since keeps the video but reads no chat; pictures only show to the meeting's people.
        if (!await db.MeetingRecordings.AnyAsync(r => r.Id == recordingId && r.Status != MeetingRecordingStatus.Deleted
                && (admin || r.Viewers.Any(v => v.UserId == userId)), ct)) return null;
        var meetingId = await db.MeetingRecordings.AsNoTracking().Where(r => r.Id == recordingId).Select(r => r.MeetingId).FirstAsync(ct);
        if (meetingId is not { } id) return [];
        var role = await db.Meetings.AnyAsync(m => m.Id == id, ct) ? (await MeetingAsync(userId, id, ct)).Role : "outsider";
        if (role == "removed" && !admin) return [];
        var rows = await LinesAsync(db.MeetingChatMessages.AsNoTracking().Where(m => m.RecordingId == recordingId && m.MeetingId == id), ct,
            images: RoomAccess.MayEnter(role));
        return rows.OrderBy(m => m.OffsetSeconds).ThenBy(m => m.SentAt).ThenBy(m => m.Id).ToList();
    }

    /// Writes a system line ("X started recording", "Recording stopped") into the booking's chat, linked to the recording,
    /// and relays it like a text message. Best effort: the recording itself never fails because of its chat line.
    public static async Task PostSystemAsync(IPopDbContext db, ILiveKitRoomAdmin liveKit, MeetingRecording recording, string text,
        DateTime nowUtc, ILogger? log, CancellationToken ct, MeetingRoomMedia? mediaRooms = null)
    {
        if (recording.MeetingId is not { } meetingId) return;   // ad-hoc recording: there is no booking chat
        try
        {
            var row = new MeetingChatMessage
            {
                Id = Guid.NewGuid(), MeetingId = meetingId, RoomKey = recording.RoomKey, UserId = Guid.Empty, Kind = MeetingChat.KindSystem,
                Text = text, SentAt = nowUtc, RecordingId = recording.Id, OffsetSeconds = Offset(nowUtc, recording.StartedAt),
            };
            db.MeetingChatMessages.Add(row);
            await db.SaveChangesAsync(ct);
            await RelayAsync(liveKit, (mediaRooms ?? MeetingRoomMedia.Default).Room(recording.RoomKey, meetingId), Dto(row, "", []), log);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log?.LogWarning(e, "Meeting room {Room}: recording chat line failed", recording.RoomKey);
        }
    }

    /// LiveKit carries about 15 KB per packet, and a page drops anything over 16 KB.
    private const int MaxPayload = 14_000;

    /// Payload on topic ipop.chat: { id, userId, name, text, sentAt, kind } (UTF-8 JSON), plus { textIsNote, images } with
    /// pictures. Never a NIK. File names are left out when a long text leaves no room for them (history has them).
    public static byte[] Payload(MeetingChatMessageDto m)
    {
        if (m.Images is not { Count: > 0 } images)
            return JsonSerializer.SerializeToUtf8Bytes(new { id = m.Id, userId = m.UserId, name = m.Name, text = m.Text, sentAt = m.SentAt, kind = m.Kind }, Json);
        byte[] With(IReadOnlyList<MeetingChatImageDto> list) => JsonSerializer.SerializeToUtf8Bytes(
            new { id = m.Id, userId = m.UserId, name = m.Name, text = m.Text, sentAt = m.SentAt, kind = m.Kind, textIsNote = m.TextIsNote, images = list }, Json);
        var full = With(images);
        return full.Length <= MaxPayload ? full : With([.. images.Select(x => x with { Name = "" })]);
    }

    private static async Task RelayAsync(ILiveKitRoomAdmin liveKit, string key, MeetingChatMessageDto dto, ILogger? log)
    {
        // Saved is sent: the others get it also when the sender's request ended in between, so no request token here.
        // The message is stored; the sender renders it from the response and the others reload history on (re)join.
        try { await liveKit.SendDataAsync(key, Payload(dto), MeetingChat.Topic, CancellationToken.None); }
        catch (Exception e) { log?.LogWarning(e, "Meeting room {Room}: chat relay failed", key); }
    }

    private async Task<RoomAccessInfo> AccessAsync(string key, Guid userId, IReadOnlyList<LiveKitParticipant> inside, DateTime now, CancellationToken ct)
    {
        var occupied = occupancy.Observe(key, inside.Any(p => !p.Identity.StartsWith("EG_", StringComparison.Ordinal)), now);
        return await RoomAccess.ForAsync(db, key, userId, now, occupied, ct);
    }

    private async Task<List<MeetingChatMessageDto>> NewestAsync(Guid meetingId, int limit, CancellationToken ct)
    {
        var rows = await LinesAsync(db.MeetingChatMessages.AsNoTracking().Where(m => m.MeetingId == meetingId)
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.Id).Take(limit), ct);
        return [.. rows.OrderBy(m => m.SentAt).ThenBy(m => m.Id)];
    }

    private async Task<List<MeetingChatMessageDto>> LinesAsync(IQueryable<MeetingChatMessage> q, CancellationToken ct, bool images = true)
    {
        var rows = await q.Select(m => new { Row = m, Name = db.Users.Where(u => u.Id == m.UserId).Select(u => u.Name).FirstOrDefault() ?? "" }).ToListAsync(ct);
        var ids = q.Select(m => m.Id);
        var pictures = (await db.MeetingChatImages.AsNoTracking().Where(i => ids.Contains(i.MessageId)).ToListAsync(ct)).ToLookup(i => i.MessageId);
        return [.. rows.Select(r => Dto(r.Row, r.Name, pictures[r.Row.Id], images))];
    }

    private static MeetingChatMessageDto Dto(MeetingChatMessage m, string name, IEnumerable<MeetingChatImage> images, bool showImages = true)
    {
        if (m.DeletedAt is not null)
            return new(m.Id, m.UserId, name, MeetingChat.DeletedText, m.SentAt, m.Kind, m.OffsetSeconds, TextIsNote: true, Deleted: true);
        var list = images.OrderBy(i => i.Position).Select(i => new MeetingChatImageDto(i.Id, i.FileName, i.FileSize, i.MimeType, i.Width, i.Height)).ToList();
        var note = m.Text.Length == 0 && list.Count > 0;
        return new(m.Id, m.UserId, name, note ? MeetingChat.ImagesNote(list.Count) : m.Text, m.SentAt, m.Kind, m.OffsetSeconds,
            TextIsNote: note, Images: showImages && list.Count > 0 ? list : null, ImageCount: list.Count);
    }

    private static int Offset(DateTime at, DateTime startedAt) => Math.Max(0, (int)(at - startedAt).TotalSeconds);

    private static bool IsRoom(string key) => HallBooking.Rooms.Any(r => r.Key == key);
}
