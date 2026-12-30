using IPop.Api.Presence;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

/// Kalender terpadu: satu feed dari semua modul (event pribadi, rapat, event ruang chat,
/// tugas & milestone & hari libur proyek, email terjadwal, berita/memo) plus CRUD event.
/// Setiap sumber dibatasi hak akses pemanggil — tidak ada data milik orang lain yang bocor.
public static partial class CalendarEndpoints
{
    public static IEndpointRouteBuilder MapCalendar(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/calendar").RequireAuthorization().AddEndpointFilter(IPop.Api.Notifications.OutsideCalendarFilter.Filter);

        // GET /api/calendar/feed?from=&to= — item dari semua sumber yang boleh dilihat.
        g.MapGet("/feed", async (DateTime? from, DateTime? to, HttpContext http, IPopDbContext db, IPermissionEvaluator perms, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var f = AsUtc(from ?? DateTime.UtcNow.Date.AddDays(-7));
            var t = AsUtc(to ?? DateTime.UtcNow.Date.AddDays(42));
            if (t <= f || (t - f).TotalDays > 400) return Results.Json(new { code = "invalid_range", message = "Range must be 1–400 days." }, statusCode: 422);
            var access = await FeedAccess.ForAsync(perms, userId.Value, ct);
            return Results.Ok(await BuildFeedAsync(db, userId.Value, f, t, access, ct));
        });

        // GET /api/calendar/events/{id} — detail event (pemilik atau peserta rapatnya).
        g.MapGet("/events/{id:guid}", async (Guid id, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var dto = await LoadDetailAsync(db, id, userId.Value, ct);
            return dto is null ? Results.NotFound() : Results.Ok(dto);
        });

        // GET /api/calendar/meetings/{meetingId}/event — the calendar row that opens this meeting for me
        // (my own row, else the organizer's), so Calls, chat cards and reminders can open it on the calendar.
        g.MapGet("/meetings/{meetingId:guid}/event", async (Guid meetingId, HttpContext http, IPopDbContext db, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            var id = await db.CalendarEvents.AsNoTracking().Where(e => e.MeetingId == meetingId)
                .OrderBy(e => e.OwnerId == userId ? 0 : 1).ThenBy(e => e.CreatedAt).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);
            if (id is null || await LoadDetailAsync(db, id.Value, userId.Value, ct) is not { } d) return Results.NotFound();
            return Results.Ok(new { eventId = d.Id, startAt = d.StartAt });
        });

        // POST /api/calendar/series/preview — each date of a repeating room booking: free, or booked by (title or "Booked").
        g.MapPost("/series/preview", (SeriesPreviewRequest req, HttpContext http, IPopDbContext db, CancellationToken ct) =>
            PreviewAsync(req, http, db, ct));

        g.MapPost("/events", async (SaveEventRequest req, HttpContext http, IPopDbContext db,
            INotificationGatewayService? notifs, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            // ownerId (or ownerNik from old callers) = a delegate creating on someone else's calendar (they become the owner/organizer).
            var (ownerId, actedBy, denied) = await CalendarDelegateEndpoints.ResolveOwnerAsync(db, userId.Value, req.OwnerId?.ToString() ?? req.OwnerNik, DelegateLevel.Edit, ct);
            if (denied is not null) return denied;
            if (!string.IsNullOrWhiteSpace(req.Recurrence))
            {
                var rule = CalendarRecurrence.Parse(req.Recurrence);
                var zone = await ZoneOfAsync(db, ownerId, ct);
                if (rule is null || rule.Expand(req.StartAt.ToUniversalTime(), zone).Count == 0)
                    return Results.Json(new { code = "invalid_recurrence", message = "Choose a valid repeat rule, count (1–100), or an end date on or after the first matching occurrence." }, statusCode: 422);
            }
            var issue = new SaveIssue();
            var (result, ev, invited) = await CreateSeriesAsync(db, ownerId, req, ct, actedBy, issue);
            if (result != SaveResult.Ok) return ErrorFor(result, issue);
            var log = MeetingEndpoints.NotifyLog(http);
            var gone = await GroupEventAccess.RecheckCreatedAsync(db, ev!.MeetingId, ct);
            await NotifyChangedAsync(db, realtime, ev!.MeetingId, gone.Append(ownerId).Append(userId.Value), ct);
            await IPop.Api.MeetingRooms.MeetingRingSignal.RingAsync(http, ev!.MeetingId, ownerId, invited.Except(gone).ToList(), ct);
            await NotifyInvitedAsync(db, notifs, ev!, ownerId, invited.Except(gone).ToList(), log, ct, actedBy);
            if (actedBy is { } by) await CalendarDelegateEndpoints.NotifyOwnerOfChangeAsync(db, notifs, log, ownerId, by, "added", ev!.Title, ct);
            return Results.Ok(await LoadDetailAsync(db, ev!.Id, userId.Value, ct));
        }).RefreshesLeavePresence();   // a Cuti event shows as presence "leave" at once (#206)

        // PUT /api/calendar/events/{id}?scope=this|following|all — "following"/"all" apply to a repeating series.
        g.MapPut("/events/{id:guid}", async (Guid id, string? scope, System.Text.Json.JsonElement body, HttpContext http, IPopDbContext db,
            INotificationGatewayService? notifs, IRealtime realtime, CancellationToken ct) =>
        {
            if (ReadUpdate(body, http) is not { } req) return Results.BadRequest();
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            if (scope is "following" or "all" && await ExternalOwnerAsync(db, id, ct) is not null) return Error(SaveResult.External);
            if (scope is "following" or "all")
            {
                var (sOwner, sActed) = await CalendarDelegateEndpoints.ActorForEventAsync(db, id, userId.Value, ct);
                var invitations = new Dictionary<Guid, List<Guid>>();
                var seriesIssue = new SaveIssue();
                var (sr, firstId, touched) = await UpdateSeriesAsync(db, id, sOwner, req, scope, ct, sActed, invitations, seriesIssue);
                if (sr != SaveResult.Ok) return ErrorFor(sr, seriesIssue);
                await MeetingNeeds.RemovedFromEventAsync(db, MeetingEndpoints.NeedsOf(http), realtime, id, touched, MeetingEndpoints.NotifyLog(http));
                await MeetingNeeds.MovedEventAsync(db, realtime, id, MeetingEndpoints.NotifyLog(http));
                await MeetingEndpoints.NotifySeriesChangedAsync(db, realtime, touched.Append(sOwner).Append(userId.Value), ct);
                await IPop.Infrastructure.MeetingRooms.MeetingRemovals.RefreshInboxesAsync(db, realtime, touched, ct);
                var seriesLog = MeetingEndpoints.NotifyLog(http);
                var notified = new HashSet<Guid>();
                foreach (var invitation in invitations)
                {
                    var occurrence = await db.CalendarEvents.AsNoTracking().FirstAsync(e => e.Id == invitation.Key, ct);
                    await NotifyInvitedAsync(db, notifs, occurrence, sOwner, invitation.Value.Where(notified.Add).ToList(), seriesLog, ct, sActed);
                }
                var changed = await db.CalendarEvents.AsNoTracking().FirstAsync(e => e.Id == firstId, ct);
                if (sActed is { } seriesActor) await CalendarDelegateEndpoints.NotifyOwnerOfChangeAsync(db, notifs, seriesLog, sOwner, seriesActor, "changed", changed.Title, ct);
                return Results.Ok(await LoadDetailAsync(db, firstId, userId.Value, ct));
            }
            if (await SetExternalVisibilityAsync(db, id, userId.Value, req.Visibility, ct) is { } extResult)
            {
                if (extResult != SaveResult.Ok) return Error(extResult);
                await MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, [userId.Value], ct);
                return Results.Ok(await LoadDetailAsync(db, id, userId.Value, ct));
            }
            // Attendees an edit removes must also drop the event from their calendar.
            var beforeMeeting = await db.CalendarEvents.AsNoTracking().Where(e => e.Id == id).Select(e => e.MeetingId).FirstOrDefaultAsync(ct);
            var before = beforeMeeting is { } bm
                ? await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == bm).Select(a => a.UserId).ToListAsync(ct)
                : [];
            var (ownerId, actedBy) = await CalendarDelegateEndpoints.ActorForEventAsync(db, id, userId.Value, ct);
            var issue = new SaveIssue();
            var (result, ev, invited) = await UpdateEventAsync(db, id, ownerId, req, ct, actedBy, issue);
            if (result != SaveResult.Ok) return ErrorFor(result, issue);
            var log = MeetingEndpoints.NotifyLog(http);
            if (beforeMeeting is null) invited = invited.Except(await GroupEventAccess.RecheckCreatedAsync(db, ev!.MeetingId, ct)).ToList();   // just became a group event
            await MeetingNeeds.RemovedFromEventAsync(db, MeetingEndpoints.NeedsOf(http), realtime, id, before, log);
            await MeetingNeeds.MovedEventAsync(db, realtime, id, log);
            await NotifyChangedAsync(db, realtime, ev!.MeetingId, before.Append(ownerId).Append(userId.Value), ct);
            await IPop.Infrastructure.MeetingRooms.MeetingRemovals.RefreshInboxesAsync(db, realtime, before, ct);
            await IPop.Api.MeetingRooms.MeetingRingSignal.RingAsync(http, ev!.MeetingId, ownerId, invited, ct);
            await NotifyInvitedAsync(db, notifs, ev!, ownerId, invited, log, ct, actedBy);
            if (actedBy is { } by) await CalendarDelegateEndpoints.NotifyOwnerOfChangeAsync(db, notifs, log, ownerId, by, "changed", ev!.Title, ct);
            return Results.Ok(await LoadDetailAsync(db, id, userId.Value, ct));
        }).RefreshesLeavePresence();

        g.MapDelete("/events/{id:guid}", async (Guid id, string? scope, HttpContext http, IPopDbContext db,
            INotificationGatewayService? notifs, IRealtime realtime, CancellationToken ct) =>
        {
            var userId = await GetUserIdAsync(http, db, ct);
            if (userId is null) return Results.Unauthorized();
            if (await ExternalOwnerAsync(db, id, ct) is not null) return Error(SaveResult.External);
            var events = await MeetingNeeds.EventsOfSeriesAsync(db, id, ct);
            if (scope is "following" or "all")
            {
                var (sOwner, sActed) = await CalendarDelegateEndpoints.ActorForEventAsync(db, id, userId.Value, ct);
                var (sr, sTitle, sPeople, count) = await DeleteSeriesAsync(db, id, sOwner, scope, ct, sActed);
                if (sr != SaveResult.Ok) return Error(sr);
                await MeetingNeeds.CancelledAsync(db, MeetingEndpoints.NeedsOf(http), realtime, events, MeetingEndpoints.NotifyLog(http));
                await MeetingEndpoints.NotifySeriesChangedAsync(db, realtime, sPeople.Append(sOwner).Append(userId.Value), ct);
                await MeetingEndpoints.PublishBestEffortAsync(notifs, MeetingEndpoints.NotifyLog(http), "meeting.cancelled",
                    $"Meetings cancelled: {sTitle}", $"{count} upcoming \"{sTitle}\" meetings have been cancelled.",
                    sPeople.Where(a => a != userId.Value).ToList(), "high", "/calendar", sOwner);
                if (sActed is { } seriesActor) await CalendarDelegateEndpoints.NotifyOwnerOfChangeAsync(db, notifs, MeetingEndpoints.NotifyLog(http), sOwner, seriesActor, "deleted", sTitle, ct);
                return Results.NoContent();
            }
            var meetingId = await db.CalendarEvents.AsNoTracking().Where(e => e.Id == id).Select(e => e.MeetingId).FirstOrDefaultAsync(ct);
            var (ownerId, actedBy) = await CalendarDelegateEndpoints.ActorForEventAsync(db, id, userId.Value, ct);
            var (result, title, attendees) = await DeleteEventAsync(db, id, ownerId, ct);
            if (result != SaveResult.Ok) return Error(result);
            var log = MeetingEndpoints.NotifyLog(http);
            await MeetingNeeds.CancelledAsync(db, MeetingEndpoints.NeedsOf(http), realtime, events, log);
            await NotifyChangedAsync(db, realtime, meetingId, attendees.Append(ownerId).Append(userId.Value), ct);
            await MeetingEndpoints.PublishBestEffortAsync(notifs, log, "meeting.cancelled",
                $"Meeting cancelled: {title}", $"\"{title}\" has been cancelled.", attendees.Where(a => a != userId.Value).ToList(), "high", "/calendar", ownerId);
            if (actedBy is { } by) await CalendarDelegateEndpoints.NotifyOwnerOfChangeAsync(db, notifs, log, ownerId, by, meetingId is null ? "deleted" : "cancelled", title, ct);
            return Results.NoContent();
        }).RefreshesLeavePresence();

        app.MapCalendarEventTypes();   // Admin → Event types (#206), mapped here so Program.cs stays as it is
        return app;
    }

    /// Live refresh after a calendar write. A meeting-backed event fans out meetingChanged +
    /// calendarChanged to the organizer and attendees; a personal event only to its owner.
    /// Events are private (owner + invitees): there is no company-wide visibility to broadcast.
    public static Task NotifyChangedAsync(IPopDbContext db, IRealtime realtime, Guid? meetingId, IEnumerable<Guid> alsoNotify, CancellationToken ct)
        => meetingId is { } mid
            ? MeetingEndpoints.NotifyMeetingChangedAsync(db, realtime, mid, alsoNotify, ct)
            : MeetingEndpoints.NotifyCalendarChangedAsync(db, realtime, alsoNotify, ct);

    // ── Feed ──────────────────────────────────────────────────────────────────

    /// Which module sources the caller may read (mirrors each module's own read permission).
    public sealed record FeedAccess(bool Projects, bool Mail, bool Chat, bool News, bool Tickets = true, bool Notes = true)
    {
        public static readonly FeedAccess All = new(true, true, true, true, true, true);

        public static async Task<FeedAccess> ForAsync(IPermissionEvaluator perms, Guid userId, CancellationToken ct)
        {
            var access = await IPop.Application.Calendar.CalendarFeedAccess.ForAsync(perms, userId, ct);
            return new(access.Projects, access.Mail, access.Chat, access.News, access.Tickets, access.Notes);
        }
    }

    public static async Task<List<CalendarFeedItem>> BuildFeedAsync(IPopDbContext db, Guid userId, DateTime from, DateTime to, FeedAccess access, CancellationToken ct)
    {
        var items = await IPop.Infrastructure.Calendar.CalendarFeedService.BuildAsync(db, userId, from, to,
            new IPop.Application.Calendar.CalendarFeedAccess(access.Projects, access.Mail, access.Chat, access.News, access.Tickets, access.Notes), ct);
        return items.Select(i => new CalendarFeedItem(i.Id, i.Source, i.Kind, i.Title, i.StartAt, i.EndAt, i.AllDay,
            i.Url, i.Subtitle, i.EventId, i.MeetingId, i.Rsvp, i.CanEdit, i.Location, i.Link, i.Visibility, i.MeetingKind, i.RoomKey, i.ExtKey, i.IsHoliday,
            i.Type)).ToList();
    }

    // ── Event CRUD ────────────────────────────────────────────────────────────

    /// NothingToSave: a series whose overrides skip every date.
    /// InvalidEventType: an unknown or disabled Admin event type; EventTypePersonal: an event type with people, a group or a meeting kind (#206).
    public enum SaveResult { Ok, NotFound, Forbidden, InvalidTitle, InvalidRange, NotRoomMember, Cancelled, External, RoomBooked, InvalidKind, RoomRequired,
        InvalidRoomRange, NothingToSave, InvalidEventType, EventTypePersonal }

    /// Details of a refused save for the HTTP answer. Reason: the RoomBookingRules code of InvalidRoomRange.
    /// Date: the local date of the occurrence that failed in a series (room_booked / invalid_range).
    public sealed class SaveIssue
    {
        public string? Reason { get; set; }
        public DateOnly? Date { get; set; }
    }

    /// A mirrored event (iDesk, MDaemon, Google): times and details come from the other system; only Normal/Private
    /// is the owner's to pick. Null = not a mirrored event (the normal update runs).
    public static async Task<SaveResult?> SetExternalVisibilityAsync(IPopDbContext db, Guid id, Guid userId, string? visibility, CancellationToken ct)
    {
        if (await ExternalOwnerAsync(db, id, ct) is not { } owner) return null;
        if (owner != userId) return SaveResult.Forbidden;
        if (!CalendarVisibility.IsEventLevel(visibility)) return SaveResult.External;
        await db.CalendarEvents.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Visibility, visibility!), ct);
        return SaveResult.Ok;
    }

    /// The owner of an event mirrored from another system (iDesk, MDaemon, Google), or null for events made in iPop.
    private static Task<Guid?> ExternalOwnerAsync(IPopDbContext db, Guid id, CancellationToken ct) =>
        db.CalendarEvents.AsNoTracking().Where(e => e.Id == id && e.Source != null).Select(e => (Guid?)e.OwnerId).FirstOrDefaultAsync(ct);

    private static IResult Error(SaveResult r) => ErrorFor(r, null);

    /// The HTTP answer for a refused save; <paramref name="issue"/> adds reason/date where known.
    public static IResult ErrorFor(SaveResult r, SaveIssue? issue) => r switch
    {
        SaveResult.InvalidRoomRange when issue?.Date is { } d =>
            Results.Json(new { code = "invalid_range", reason = issue.Reason, message = IPop.Application.MeetingRooms.RoomBookingRules.Message(issue.Reason),
                date = d.ToString("yyyy-MM-dd") }, statusCode: 400),
        SaveResult.InvalidRoomRange => MeetingRoomEndpoints.RangeError(issue?.Reason),
        SaveResult.RoomBooked when issue?.Date is { } d =>
            Results.Json(new { code = "room_booked", message = $"That meeting room is already booked on {d:d MMM yyyy}.", date = d.ToString("yyyy-MM-dd") },
                statusCode: 409),
        SaveResult.NotFound => Results.NotFound(),
        SaveResult.Forbidden => Results.Json(new { code = "forbidden", message = "Only the organizer or their delegate can change this event." }, statusCode: 403),
        SaveResult.NotRoomMember => Results.Json(new { code = "forbidden", message = "You are not a member of that group." }, statusCode: 403),
        SaveResult.InvalidTitle => Results.Json(new { code = "invalid_title", message = "Title is required (max 200 characters)." }, statusCode: 422),
        SaveResult.InvalidRange => Results.Json(new { code = "invalid_range", message = "End must be after start." }, statusCode: 422),
        SaveResult.Cancelled => Results.Json(new { code = "cancelled", message = "This meeting was cancelled." }, statusCode: 409),
        SaveResult.External => Results.Json(new { code = "external", message = "This comes from another calendar (iDesk or Outlook Calendar). Change or cancel it there." }, statusCode: 409),
        SaveResult.RoomBooked => Results.Json(new { code = "room_booked", message = "That meeting room is already booked at this time." }, statusCode: 409),
        SaveResult.NothingToSave => Results.Json(new { code = "nothing_to_save", message = "Every date is skipped. Keep at least one." }, statusCode: 400),
        SaveResult.InvalidKind => MeetingKindRules.KindError(MeetingKindRules.KindResult.InvalidKind),
        SaveResult.RoomRequired => MeetingKindRules.KindError(MeetingKindRules.KindResult.RoomRequired),
        SaveResult.InvalidEventType => Results.Json(new { code = "invalid_event_type", message = "That event type is not available any more. Pick another kind." }, statusCode: 422),
        SaveResult.EventTypePersonal => Results.Json(new { code = "event_type_personal", message = "Event types from Admin are just for you: remove the participants and chat group, or pick another kind." }, statusCode: 422),
        _ => Results.StatusCode(500),
    };

    private static (SaveResult, string Title, DateTime Start, DateTime End) Normalize(SaveEventRequest req)
    {
        var title = req.Title?.Trim() ?? "";
        if (title.Length is 0 or > 200) return (SaveResult.InvalidTitle, "", default, default);
        var start = AsUtc(req.StartAt);
        var end = AsUtc(req.EndAt);
        if (req.AllDay)
        {
            // All-day: tanggal saja, akhir eksklusif (minimal satu hari).
            start = DateTime.SpecifyKind(req.StartAt.Date, DateTimeKind.Utc);
            end = DateTime.SpecifyKind(req.EndAt.Date, DateTimeKind.Utc);
            if (end <= start) end = start.AddDays(1);
        }
        if (end <= start) return (SaveResult.InvalidRange, "", default, default);
        return (SaveResult.Ok, title, start, end);
    }

    private static string? Clean(string? s, int max)
    {
        var v = s?.Trim();
        return string.IsNullOrEmpty(v) ? null : v.Length > max ? v[..max] : v;
    }

    private static void ApplyDetails(CalendarEvent ev, SaveEventRequest req, string title, DateTime start, DateTime end)
    {
        // An explicit voice kind owns the place and link ("Online · iPop Meeting", no external link).
        if (req.Kind == MeetingKind.Voice) req = req with { Location = MeetingKind.OnlineLocation, Link = null };
        var reminder = req.ReminderMinutes is > 0 and <= 10080 ? req.ReminderMinutes : null;
        if (ev.StartAt != start || ev.ReminderMinutes != reminder) ev.ReminderSentAt = null;
        ev.Title = title; ev.StartAt = start; ev.EndAt = end; ev.AllDay = req.AllDay;
        ev.Location = IPop.Application.Hall.HallBooking.Normalize(Clean(req.Location, 300));
        ev.Link = Clean(req.Link, 1000);
        ev.Notes = Clean(req.Notes, 4000);
        ev.ReminderMinutes = reminder;
        if (CalendarVisibility.IsEventLevel(req.Visibility)) ev.Visibility = req.Visibility!;
        if (!string.IsNullOrWhiteSpace(req.Type)) ev.Type = req.Type.Trim().ToLowerInvariant() is "rapat" or "kerja" or "pribadi" ? req.Type.Trim().ToLowerInvariant() : ev.Type;
    }

    /// Validates <see cref="SaveEventRequest.Kind"/> against the place (v3 §1); Ok when the request can be saved.
    private static SaveResult CheckKind(SaveEventRequest req)
    {
        var place = IPop.Application.Hall.HallBooking.Normalize(Clean(req.Location, 300));
        return MeetingKindRules.ResolveKind(req.Kind, place, Clean(req.Link, 1000), hasAttendees: true).Result switch
        {
            MeetingKindRules.KindResult.InvalidKind => SaveResult.InvalidKind,
            MeetingKindRules.KindResult.RoomRequired => SaveResult.RoomRequired,
            _ => SaveResult.Ok,
        };
    }

    /// The kind a new meeting row gets from its (already applied) place.
    private static string? NewMeetingKind(SaveEventRequest req, string? location, string? link) =>
        MeetingKindRules.ResolveKind(req.Kind, location, link, hasAttendees: true).Kind;

    /// Creates a personal event, or — with attendees or a chat group — a Meeting (RSVP + reminders)
    /// linked to the organizer's calendar row. Returns the users newly invited.
    /// <paramref name="actedBy"/> = a delegate creating it on <paramref name="userId"/>'s behalf.
    public static async Task<(SaveResult, CalendarEvent?, IReadOnlyList<Guid>)> CreateEventAsync(IPopDbContext db, Guid userId, SaveEventRequest req, CancellationToken ct,
        Guid? actedBy = null, SaveIssue? issue = null, DateTime? limitsFrom = null)
    {
        var (tr, type) = await CalendarEventTypeEndpoints.CheckForSaveAsync(db, req, null, ct);
        if (tr != SaveResult.Ok) return (tr, null, []);
        if (type is { AutoAllDay: true }) req = req with { AllDay = true };
        var (r, title, start, end) = Normalize(req);
        if (r != SaveResult.Ok) return (r, null, []);
        if (CheckKind(req) is var kr && kr != SaveResult.Ok) return (kr, null, []);
        // SJA Hall meeting rooms ("SJA Hall - Toraja" style locations) are booked once at a time, and a booking is always a meeting
        // (with or without invitees) so the Meeting Rooms card and "Join room" can see it.
        var hallRoom = req.Kind != MeetingKind.Voice && IPop.Application.Hall.HallBooking.RoomKey(req.Location) is not null;
        // limitsFrom: a later date of a series is checked as if booked on its first date (60 days count from the first date).
        if (hallRoom && await MeetingKindRules.RoomRangeAsync(db, userId, start, end, false, ct, seriesFirstUtc: limitsFrom) is { } bad)
        {
            if (issue is not null) issue.Reason = bad;
            return (SaveResult.InvalidRoomRange, null, []);
        }
        if (hallRoom && await IPop.Infrastructure.Hall.HallBookings.ConflictAsync(db, req.Location, start, end, null, ct) is not null)
            return (SaveResult.RoomBooked, null, []);
        var ev = new CalendarEvent
        {
            Id = Guid.NewGuid(), Title = title, OwnerId = userId, RoomId = req.RoomId, CreatedAt = DateTime.UtcNow, Type = "kerja",
            Visibility = await CalendarSharingEndpoints.DefaultEventVisibilityAsync(db, userId, ct), CreatedById = actedBy,
            CustomTypeId = type?.Id,
        };
        ApplyDetails(ev, req, title, start, end);

        IReadOnlyList<Guid> invited = [];
        // An explicit kind makes a meeting too (a voice call or an in-person meeting without invitees yet).
        if (req.RoomId is not null || req.HasAttendees || hallRoom || req.Kind is not null)
        {
            var (ok, ids, direct) = await ResolveAttendeesAsync(db, userId, req, ct);
            if (!ok) return (SaveResult.NotRoomMember, null, []);
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(), Title = title, StartAt = start, EndAt = end, OrganizerId = userId, Status = "aktif",
                RoomId = req.RoomId, Location = ev.Location, Link = ev.Link, Agenda = ev.Notes,
                ReminderMinutes = ev.ReminderMinutes, Visibility = ev.Visibility, CreatedAt = DateTime.UtcNow, SentById = actedBy,
                Kind = NewMeetingKind(req, ev.Location, ev.Link), TimeZone = BookerZone(req, actedBy),
            };
            await MeetingEndpoints.SyncRoomPasswordAsync(db, meeting, ct);
            db.Meetings.Add(meeting);
            foreach (var uid in ids)
                db.MeetingAttendees.Add(new MeetingAttendee
                {
                    Id = Guid.NewGuid(), MeetingId = meeting.Id, UserId = uid, Required = true,
                    RsvpStatus = uid == userId ? "accept" : "pending", RespondedAt = uid == userId ? DateTime.UtcNow : null, FromGroup = !direct.Contains(uid),
                });
            AddReminders(db, meeting.Id, start, ev.ReminderMinutes, ids);
            ev.MeetingId = meeting.Id;
            ev.Type = "rapat";
            invited = ids.Where(id => id != userId).ToList();
        }
        db.CalendarEvents.Add(ev);
        await db.SaveChangesAsync(ct);
        return (SaveResult.Ok, ev, invited);
    }

    /// <paramref name="actedBy"/> = a delegate editing on <paramref name="userId"/>'s behalf.
    public static async Task<(SaveResult, CalendarEvent?, IReadOnlyList<Guid>)> UpdateEventAsync(IPopDbContext db, Guid id, Guid userId, SaveEventRequest req, CancellationToken ct,
        Guid? actedBy = null, SaveIssue? issue = null, DateTime? seriesFirstUtc = null)
    {
        var ev = await db.CalendarEvents.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (ev is null) return (SaveResult.NotFound, null, []);
        if (ev.OwnerId != userId) return (SaveResult.Forbidden, null, []);
        if (ev.Source is not null) return (SaveResult.External, null, []);   // mirrored: details come from the other system
        // A PUT without "customTypeId" keeps the event's type; an explicit null clears it (#206 review).
        if (req.CustomTypeIdOmitted) req = req with { CustomTypeId = ev.CustomTypeId, CustomTypeIdOmitted = false };
        var (tr, type) = await CalendarEventTypeEndpoints.CheckForSaveAsync(db, req, ev, ct);
        if (tr != SaveResult.Ok) return (tr, null, []);
        if (type is { AutoAllDay: true }) req = req with { AllDay = true };
        var (r, title, start, end) = Normalize(req);
        if (r != SaveResult.Ok) return (r, null, []);
        if (CheckKind(req) is var kr && kr != SaveResult.Ok) return (kr, null, []);

        IReadOnlyList<Guid> invited = [];
        if (ev.MeetingId is { } meetingId)
        {
            var m = await db.Meetings.Include(x => x.Attendees).FirstOrDefaultAsync(x => x.Id == meetingId, ct);
            if (m is null) return (SaveResult.NotFound, null, []);
            if (m.OrganizerId != userId) return (SaveResult.Forbidden, null, []);
            if (m.Status == MeetingStatus.Cancelled) return (SaveResult.Cancelled, null, []);
            // The meeting update takes keys (user id or NIK): ids go as they are, NIKs from old callers too.
            List<string>? niks = null;
            if (m.RoomId is null && (req.AttendeeIds is not null || req.AttendeeNiks is not null))
                niks = [.. (req.AttendeeIds ?? []).Select(i => i.ToString()), .. req.AttendeeNiks ?? []];
            // No kind in the form = the place decides (MeetingKind.Infer); "event" stays event.
            var upd = new MeetingEndpoints.UpdateMeetingRequest(title, start, end, req.Location, req.Link, req.Notes, niks, req.ReminderMinutes ?? 0, req.Kind);
            var (res, added, _) = await MeetingEndpoints.ApplyUpdateAsync(db, meetingId, userId, upd, ct, issue: issue, seriesFirstUtc: seriesFirstUtc);
            if (res == MeetingEndpoints.UpdateResult.RoomBooked) return (SaveResult.RoomBooked, null, []);
            if (res == MeetingEndpoints.UpdateResult.InvalidRoomRange) return (SaveResult.InvalidRoomRange, null, []);
            if (res == MeetingEndpoints.UpdateResult.InvalidKind) return (SaveResult.InvalidKind, null, []);
            if (res == MeetingEndpoints.UpdateResult.RoomRequired) return (SaveResult.RoomRequired, null, []);
            if (res != MeetingEndpoints.UpdateResult.Applied) return (SaveResult.InvalidRange, null, []);
            invited = added;
            ev = await db.CalendarEvents.FirstAsync(e => e.Id == id, ct);
            ApplyDetails(ev, req, title, start, end);
            ev.UpdatedById = actedBy;
            if (CalendarVisibility.IsEventLevel(req.Visibility)) m.Visibility = req.Visibility!;
            m.TimeZone = BookerZone(req, actedBy) ?? m.TimeZone;
        }
        else
        {
            var hallRoom = req.Kind != MeetingKind.Voice && IPop.Application.Hall.HallBooking.RoomKey(req.Location) is not null;
            if (hallRoom && await MeetingKindRules.RoomRangeAsync(db, userId, start, end, false, ct, seriesFirstUtc: seriesFirstUtc) is { } bad)
            {
                if (issue is not null) issue.Reason = bad;
                return (SaveResult.InvalidRoomRange, null, []);
            }
            if (hallRoom && await IPop.Infrastructure.Hall.HallBookings.ConflictAsync(db, req.Location, start, end, null, ct) is not null)
                return (SaveResult.RoomBooked, null, []);
            ApplyDetails(ev, req, title, start, end);
            ev.UpdatedById = actedBy;
            ev.CustomTypeId = type?.Id;
            // Menambah peserta/grup ke event pribadi menjadikannya rapat.
            if (req.RoomId is not null || req.HasAttendees || hallRoom || req.Kind is not null)
            {
                var (ok, ids, direct) = await ResolveAttendeesAsync(db, userId, req, ct);
                if (!ok) return (SaveResult.NotRoomMember, null, []);
                var meeting = new Meeting
                {
                    Id = Guid.NewGuid(), Title = title, StartAt = start, EndAt = end, OrganizerId = userId, Status = "aktif",
                    RoomId = req.RoomId, Location = ev.Location, Link = ev.Link, Agenda = ev.Notes,
                    ReminderMinutes = ev.ReminderMinutes, Visibility = ev.Visibility, CreatedAt = DateTime.UtcNow, SentById = actedBy,
                    Kind = NewMeetingKind(req, ev.Location, ev.Link), TimeZone = BookerZone(req, actedBy),
                };
                await MeetingEndpoints.SyncRoomPasswordAsync(db, meeting, ct);
                db.Meetings.Add(meeting);
                foreach (var uid in ids)
                    db.MeetingAttendees.Add(new MeetingAttendee
                    {
                        Id = Guid.NewGuid(), MeetingId = meeting.Id, UserId = uid, Required = true,
                        RsvpStatus = uid == userId ? "accept" : "pending", RespondedAt = uid == userId ? DateTime.UtcNow : null, FromGroup = !direct.Contains(uid),
                    });
                AddReminders(db, meeting.Id, start, ev.ReminderMinutes, ids);
                ev.MeetingId = meeting.Id;
                ev.RoomId = req.RoomId;
                ev.Type = "rapat";
                invited = ids.Where(x => x != userId).ToList();
            }
        }
        await db.SaveChangesAsync(ct);
        return (SaveResult.Ok, ev, invited);
    }

    /// Owner deletes: a personal event is removed; a meeting is cancelled (attendees returned for notification).
    public static async Task<(SaveResult, string Title, IReadOnlyList<Guid> Attendees)> DeleteEventAsync(IPopDbContext db, Guid id, Guid userId, CancellationToken ct)
    {
        var ev = await db.CalendarEvents.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (ev is null) return (SaveResult.NotFound, "", []);
        if (ev.OwnerId != userId) return (SaveResult.Forbidden, "", []);
        if (ev.Source is not null) return (SaveResult.External, "", []);
        IReadOnlyList<Guid> attendees = [];
        if (ev.MeetingId is { } meetingId)
        {
            var m = await db.Meetings.Include(x => x.Attendees).FirstOrDefaultAsync(x => x.Id == meetingId, ct);
            if (m is not null)
            {
                if (m.OrganizerId != userId) return (SaveResult.Forbidden, "", []);
                m.Status = MeetingStatus.Cancelled;
                attendees = m.Attendees.Where(a => a.UserId != userId).Select(a => a.UserId).ToList();
                await IPop.Infrastructure.Meetings.CalendarNotifications.StageMeetingDeletedAsync(db, meetingId, m.Attendees.Select(a => a.UserId).Append(userId).Distinct().ToList(), ct);
                db.MeetingReminders.RemoveRange(await db.MeetingReminders.Where(x => x.MeetingId == meetingId && x.SentAt == null).ToListAsync(ct));
            }
            db.CalendarEvents.RemoveRange(await db.CalendarEvents.Where(e => e.MeetingId == meetingId).ToListAsync(ct));
        }
        else
        {
            await IPop.Infrastructure.Meetings.CalendarNotifications.StageEventDeletedAsync(db, id, userId, ct);
            db.CalendarEvents.Remove(ev);
        }
        await IPop.Infrastructure.Notifications.TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        return (SaveResult.Ok, ev.Title, attendees);
    }

    /// The booker's browser zone: only the clock a room invitation is written in, never the times or the rules. Unknown ids are
    /// ignored; a delegate's zone is not the organizer's (their saved zone is used then).
    private static string? BookerZone(SaveEventRequest req, Guid? actedBy) =>
        actedBy is null ? IPop.Application.MeetingRooms.RoomBookingRules.KnownZone(req.TimeZone) : null;

    /// Direct: those of Ids who are in it by themselves (the organizer, a direct invitation), not only through the chat group.
    private static async Task<(bool Ok, List<Guid> Ids, HashSet<Guid> Direct)> ResolveAttendeesAsync(IPopDbContext db, Guid userId, SaveEventRequest req, CancellationToken ct)
    {
        List<Guid> ids = [userId], group = [];
        if (req.RoomId is { } roomId)
        {
            group = await db.ChatRoomMembers.AsNoTracking()
                .Where(m => m.RoomId == roomId && m.LeftAt == null).Select(m => m.UserId).ToListAsync(ct);
            if (!group.Contains(userId)) return (false, [], []);
        }
        if (req.AttendeeIds is { Count: > 0 })
            ids.AddRange(await db.Users.AsNoTracking().Where(u => req.AttendeeIds.Contains(u.Id) && u.IsActive).Select(u => u.Id).ToListAsync(ct));
        if (req.AttendeeNiks is { Count: > 0 })   // old callers: NIKs (a user id here works too)
            ids.AddRange(await CalendarPersonKey.IdsAsync(db, req.AttendeeNiks, activeOnly: true, ct));
        return (true, ids.Concat(group).Distinct().ToList(), ids.ToHashSet());
    }

    private static void AddReminders(IPopDbContext db, Guid meetingId, DateTime start, int? minutes, IEnumerable<Guid> userIds)
    {
        if (minutes is not > 0) return;
        var sendAt = start.AddMinutes(-minutes.Value);
        if (sendAt <= DateTime.UtcNow) return;
        foreach (var uid in userIds)
            db.MeetingReminders.Add(new MeetingReminder { Id = Guid.NewGuid(), MeetingId = meetingId, UserId = uid, SendAt = sendAt });
    }

    /// Awaited (not `_ =`): the publish shares the request's DbContext with the LoadDetailAsync
    /// that follows, and a concurrent second operation on it threw after a successful save,
    /// so the client saw a 500 for an event that had in fact been created.
    internal static async Task NotifyInvitedAsync(IPopDbContext db, INotificationGatewayService? notifs, CalendarEvent ev, Guid organizerId,
        IReadOnlyList<Guid> invited, ILogger? log, CancellationToken ct, Guid? sentBy = null)
    {
        if (notifs is null || invited.Count == 0) return;
        var organizer = await db.Users.AsNoTracking().Where(u => u.Id == organizerId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? "Someone";
        var sender = sentBy is { } sb ? await db.Users.AsNoTracking().Where(u => u.Id == sb).Select(u => u.Name).FirstOrDefaultAsync(ct) : null;
        var who = sender is null ? organizer : $"{organizer} (sent by {sender} on their behalf)";
        // A hall-room meeting adds its password for the invitees (v2 §1.4).
        var place = ev.MeetingId is { } mid
            ? await db.Meetings.AsNoTracking().Where(m => m.Id == mid).Select(m => new { m.Location, m.RoomPassword }).FirstOrDefaultAsync(ct)
            : null;
        await MeetingEndpoints.PublishBestEffortAsync(notifs, log, "meeting.invited", $"Meeting invite: {ev.Title}",
            MeetingEndpoints.InviteMessage(who, ev.Title, ev.StartAt, place?.Location, place?.RoomPassword),
            invited.Where(i => i != sentBy).ToList(), "normal", $"/calendar?event={ev.Id}&date={ev.StartAt.ToLocalTime():yyyy-MM-dd}",
            organizerId);
        await CalendarDelegateEndpoints.ForwardInvitesAsync(db, notifs, log, ev.MeetingId, invited, ev.Title, ev.StartAt, organizer, sentBy, ct);
    }

    public static async Task<CalendarEventDetailDto?> LoadDetailAsync(IPopDbContext db, Guid id, Guid viewerId, CancellationToken ct)
    {
        var ev = await db.CalendarEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
        if (ev is null) return null;
        // NIK and position are admin-only (office rule 2026-12-17): others get Nik only for themselves and work with UserId.
        var admin = await IPop.Infrastructure.Search.PeopleViewer.CanSeeNikAsync(db, viewerId, ct);
        List<CalendarPersonDto> people = [];
        string? status = null, roomName = null, meetingKind = null, roomKey = null;
        var visibility = ev.Visibility;
        Guid? sentById = null;
        if (ev.MeetingId is { } mid)
        {
            people = (await db.MeetingAttendees.AsNoTracking().Where(a => a.MeetingId == mid)
                .OrderBy(a => a.User.Name)
                .Select(a => new CalendarPersonDto(a.UserId, a.User.Nik, a.User.Name, a.RsvpStatus,
                    a.RespondedById != null ? db.Users.Where(u => u.Id == a.RespondedById).Select(u => u.Name).FirstOrDefault() : null))
                .ToListAsync(ct))
                .Select(p => p with { Nik = CalendarPersonKey.NikFor(admin, viewerId, p.UserId, p.Nik) }).ToList();
            var meta = await db.Meetings.AsNoTracking().Where(m => m.Id == mid)
                .Select(m => new { m.Status, m.Visibility, m.SentById, m.Kind, m.Location }).FirstOrDefaultAsync(ct);
            status = meta?.Status;
            if (meta is not null)
            {
                visibility = meta.Visibility; sentById = meta.SentById;
                meetingKind = MeetingKindRules.KindOf(meta.Kind, meta.Location, people.Count > 0);
                roomKey = MeetingKindRules.RoomKeyOf(meta.Kind, meta.Location, people.Count > 0);
            }
        }
        // The details are the ORGANIZER's to share: someone given "See all details" or more by the event's owner opens
        // it; Private only for an "Act on my behalf" assistant. An invitee's grant used to count too, so one attendee
        // sharing their calendar with an 800-person department exposed the organizer's notes, link and attendee list
        // to all of them. Only an invitee's "Act on my behalf" assistant still opens it, to answer for them.
        string? delegateLevel = null;
        Guid? delegateFor = null;
        if (ev.OwnerId != viewerId)
        {
            var principals = people.Select(p => p.UserId).Append(ev.OwnerId).Where(id => id != viewerId).Distinct().ToList();
            var levels = (await CalendarAccess.LevelsAsync(db, viewerId, principals, ct))
                .Where(l => l.Key == ev.OwnerId || l.Value == DelegateLevel.Full)
                .ToDictionary(l => l.Key, l => l.Value);
            var allowed = levels.Where(l => CalendarAccess.Shown(visibility, l.Value, invited: false, self: false).Detail).ToList();
            var pick = allowed.Where(l => l.Key == ev.OwnerId).Concat(allowed.OrderByDescending(l => DelegateLevel.Rank(l.Value)))
                .Select(l => (KeyValuePair<Guid, string>?)l).FirstOrDefault();
            if (pick is { } p2) { delegateLevel = p2.Value; delegateFor = p2.Key; }
        }
        if (ev.OwnerId != viewerId && delegateFor is null && people.All(p => p.UserId != viewerId)) return null;
        if (ev.RoomId is { } rid) roomName = await db.ChatRooms.AsNoTracking().Where(r => r.Id == rid).Select(r => r.Name).FirstOrDefaultAsync(ct);
        var nameIds = new[] { ev.OwnerId, ev.CreatedById, ev.UpdatedById, sentById, delegateFor }.OfType<Guid>().Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => nameIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => new { u.Name, u.Nik }, ct);
        string? NameOf(Guid? id) => id is { } x ? names.GetValueOrDefault(x)?.Name : null;
        string? NikOf(Guid id) => CalendarPersonKey.NikFor(admin, viewerId, id, names.GetValueOrDefault(id)?.Nik);
        var canEdit = ev.Source is null && (ev.OwnerId == viewerId || (delegateFor == ev.OwnerId && DelegateLevel.CanEdit(delegateLevel)));
        var external = ev.Source is null ? null
            : CalendarSources.IsConnected(ev.Source)
                ? new ExternalDto(ev.Source, null, [], ev.OwnerId == viewerId,
                    $"{ExternalCalendarProviders.Label(ev.Source)} · {ev.ExternalCalendarName ?? "Calendar"}", ev.IsFree)
                : new ExternalDto(ev.Source, IPop.Infrastructure.Tickets.HttpIdeskClient.PublicLink(ev.ExternalUrl),
                    IPop.Infrastructure.Tickets.IdeskCalendarSync.People(ev.ExternalPeople)
                        .Select(p => new ExternalPersonDto(p.Name, p.UserId, p.Booker, p.UserId == viewerId)).ToList(),
                    ev.OwnerId == viewerId);
        var type = ev.CustomTypeId is { } tid
            ? IPop.Infrastructure.Calendar.CalendarFeedService.TagOf(await db.CalendarEventTypes.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid, ct))
            : null;
        return new CalendarEventDetailDto(ev.Id, ev.Title, ev.StartAt, ev.EndAt, ev.AllDay, ev.Location, ev.Link, ev.Notes,
            ev.ReminderMinutes, ev.RoomId, roomName, ev.MeetingId, status, NameOf(ev.OwnerId) ?? "", canEdit, people, visibility,
            NikOf(ev.OwnerId), NameOf(ev.CreatedById), NameOf(sentById), NameOf(ev.UpdatedById), delegateLevel,
            delegateFor is { } df ? NikOf(df) : null, NameOf(delegateFor),
            ev.SeriesId, ev.Recurrence, CalendarRecurrence.Parse(ev.Recurrence)?.Describe(ev.StartAt.ToLocalTime()), external,
            meetingKind, roomKey, ev.CustomTypeId, type, ev.OwnerId, delegateFor);
    }

    /// The PUT body as a <see cref="SaveEventRequest"/>, noting whether "customTypeId" was sent at all (absent keeps the type).
    internal static SaveEventRequest? ReadUpdate(System.Text.Json.JsonElement body, HttpContext http)
    {
        if (body.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        var opts = http.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions
            ?? new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        SaveEventRequest? req;
        try { req = System.Text.Json.JsonSerializer.Deserialize<SaveEventRequest>(body, opts); }
        catch (System.Text.Json.JsonException) { return null; }
        if (req is null) return null;
        var sent = body.EnumerateObject().Any(p => string.Equals(p.Name, nameof(SaveEventRequest.CustomTypeId), StringComparison.OrdinalIgnoreCase));
        return req with { CustomTypeIdOmitted = !sent };
    }

    private static DateTime AsUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
    };

    private static async Task<Guid?> GetUserIdAsync(HttpContext http, IPopDbContext db, CancellationToken ct)
    {
        // The access token already carries the user id (sub); only tokens without it fall back to the NIK lookup.
        if (IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } fromToken) return fromToken;
        var nik = http.User.FindFirst("nik")?.Value ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(nik)) return null;
        return await db.Users.Where(u => u.Nik == nik).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    /// One calendar entry from any module. Source = filter group (personal/meetings/chat/projects/mail/news);
    /// Kind = sub-type for icon/colour. Url = where clicking goes (null → open the event drawer).
    public record CalendarFeedItem(string Id, string Source, string Kind, string Title, DateTime StartAt, DateTime EndAt, bool AllDay,
        string? Url, string? Subtitle, Guid? EventId, Guid? MeetingId, string? Rsvp, bool CanEdit, string? Location, string? Link,
        string? Visibility = null, string? MeetingKind = null, string? RoomKey = null, string? ExtKey = null, bool IsHoliday = false,
        IPop.Application.Calendar.EventTypeTag? Type = null);
    /// Kind (v3 §1): voice | room | inperson, or null = infer from the place (a personal event stays personal).
    public record SaveEventRequest(string? Title, DateTime StartAt, DateTime EndAt, bool AllDay = false, string? Location = null,
        string? Link = null, string? Notes = null, int? ReminderMinutes = null, IReadOnlyList<Guid>? AttendeeIds = null,
        Guid? RoomId = null, string? Type = null, IReadOnlyList<string>? AttendeeNiks = null, string? Visibility = null,
        string? OwnerNik = null, string? Recurrence = null, string? Kind = null, IReadOnlyList<OccurrenceOverride>? Overrides = null,
        Guid? CustomTypeId = null, Guid? OwnerId = null, string? TimeZone = null)
    {
        public bool HasAttendees => AttendeeIds is { Count: > 0 } || AttendeeNiks is { Count: > 0 };
        /// PUT only: the body had no "customTypeId" at all, so the event keeps the type it has (an explicit null clears it).
        [System.Text.Json.Serialization.JsonIgnore] public bool CustomTypeIdOmitted { get; init; }
    }
    /// v3 §3, per date of a new series (the occurrence's local date): Skip = do not create it; RoomKey = book that date in this
    /// hall room instead (same time, title, people). Dates not in the series are ignored.
    public record OccurrenceOverride(DateOnly Date, bool Skip, string? RoomKey = null);
    /// POST /api/calendar/series/preview. ExceptSeriesId: the series being edited does not count as a clash.
    public record SeriesPreviewRequest(string RoomKey, DateTime StartAt, DateTime EndAt, string Recurrence, Guid? ExceptSeriesId = null);
    /// One date of a previewed room series. BookedBy: null when free, else the clashing booking's title for the caller or
    /// "Booked". Reason: null (free) | "booked". FreeRooms: keys of the other rooms free at that time.
    public record SeriesOccurrenceDto(DateOnly Date, DateTime StartAt, DateTime EndAt, bool Free, string? BookedBy, IReadOnlyList<string> FreeRooms,
        string? Reason = null);
    public record SeriesPreviewDto(int Total, int Booked, IReadOnlyList<SeriesOccurrenceDto> Occurrences);
    /// RespondedBy = the delegate who answered on this person's behalf. Nik: admin-only (or the viewer's own); the key is UserId.
    public record CalendarPersonDto(Guid UserId, string? Nik, string Name, string Rsvp, string? RespondedBy = null);
    /// OwnerNik / DelegateForNik: admin-only (or the viewer's own NIK); everyone else works with OwnerId / DelegateForId.
    public record CalendarEventDetailDto(Guid Id, string Title, DateTime StartAt, DateTime EndAt, bool AllDay, string? Location,
        string? Link, string? Notes, int? ReminderMinutes, Guid? RoomId, string? RoomName, Guid? MeetingId, string? MeetingStatus,
        string OwnerName, bool CanEdit, IReadOnlyList<CalendarPersonDto> Attendees, string Visibility = CalendarVisibility.Busy,
        string? OwnerNik = null, string? CreatedBy = null, string? SentBy = null, string? UpdatedBy = null, string? DelegateLevel = null,
        string? DelegateForNik = null, string? DelegateForName = null, Guid? SeriesId = null, string? Recurrence = null, string? RecurrenceText = null,
        ExternalDto? External = null, string? MeetingKind = null, string? RoomKey = null, Guid? CustomTypeId = null,
        IPop.Application.Calendar.EventTypeTag? Type = null, Guid? OwnerId = null, Guid? DelegateForId = null);
    /// An entry mirrored from iDesk: where to manage it and who is in it (names; user id when they use iPop).
    /// CanSetPrivacy = the owner may still switch it between Normal and Private. IsFree = "Show as Free" upstream:
    /// on the owner's calendar but never busy for anyone else.
    /// Label: "MDaemon · Calendar" / "Google · Personal" for connected calendars (#110), null for iDesk.
    public record ExternalDto(string Source, string? Url, IReadOnlyList<ExternalPersonDto> People, bool CanSetPrivacy, string? Label = null, bool IsFree = false);
    public record ExternalPersonDto(string Name, Guid? UserId, bool Booker, bool Me);
}
