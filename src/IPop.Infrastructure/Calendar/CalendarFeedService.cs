using IPop.Application.Calendar;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Calendar;

/// Who is reading the news part of the feed. A caller that already loaded these (the Dashboard) passes them in,
/// so one request does not read the same user, roles, department and memberships twice.
public sealed record CalendarNewsViewer(string Nik, string? DepartmentCode, IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> ProjectIds, bool CanManageNews);

/// Shared calendar aggregation, including module and news-target visibility.
public static class CalendarFeedService
{
    /// A mirrored MDaemon/Google event: Source "ext-mdaemon" | "ext-google", subtitle "MDaemon · Calendar · Read-only"
    /// ("Google · Holidays in Indonesia · Free · Read-only" when it is shown as free upstream).
    /// holidayKeys: <see cref="External.ExternalCalendarSync.CalendarKey"/> of the account's holiday calendars (by Google id such as
    /// "...#holiday@group.v.calendar.google.com"); the calendar's name is checked too, so an item of a "Holidays in …" calendar is flagged
    /// <see cref="CalendarFeedItem.IsHoliday"/> either way.
    public static CalendarFeedItem ConnectedItem(CalendarEvent e, IReadOnlySet<string>? holidayKeys = null)
    {
        var provider = e.Source == CalendarSources.Google ? ExternalCalendarProviders.Google : ExternalCalendarProviders.Mdaemon;
        var calendar = e.ExternalCalendarName ?? "Calendar";
        return new CalendarFeedItem($"event:{e.Id}", "ext-" + provider, provider, e.Title, e.StartAt, e.EndAt, e.AllDay,
            null, $"{ExternalCalendarProviders.Label(provider)} · {calendar} · {(e.IsFree ? "Free · " : "")}Read-only", e.Id, null, null, false, e.Location, null, e.Visibility,
            ExtKey: $"ext:{e.ExternalAccountId}:{calendar}",
            IsHoliday: HolidayCalendars.IsHoliday(null, e.ExternalCalendarName)
                || (holidayKeys is { Count: > 0 } && e.ExternalId is { } xid && holidayKeys.Any(k => xid.StartsWith(k + ":", StringComparison.Ordinal))));
    }

    /// Keys of the user's connected calendars that are holiday calendars, found by Google id or name (only when a mirrored event exists).
    private static async Task<HashSet<string>> HolidayKeysAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var json = await db.ExternalCalendarAccounts.AsNoTracking().Where(a => a.UserId == userId).Select(a => a.CalendarsJson).ToListAsync(ct);
        return json.SelectMany(External.ExternalCalendarSync.ParseCalendars)
            .Where(c => c.Selected && HolidayCalendars.IsHoliday(c.Id, c.Name))
            .Select(c => External.ExternalCalendarSync.CalendarKey(c.Id)).ToHashSet();
    }

    public static async Task<List<CalendarFeedItem>> BuildAsync(IPopDbContext db, Guid userId, DateTime from, DateTime to, CalendarFeedAccess access, CancellationToken ct,
        CalendarNewsViewer? viewer = null)
    {
        var items = new List<CalendarFeedItem>();
        // Tanggal all-day disimpan sebagai tengah malam UTC; beri kelonggaran sehari agar zona waktu lokal tidak memotongnya.
        var dayFrom = from.Date.AddDays(-1);
        var dayTo = to.Date.AddDays(1);

        // 1) Event pribadi (tanpa rapat).
        var personal = await db.CalendarEvents.AsNoTracking().Include(e => e.CustomType)
            .Where(e => e.OwnerId == userId && e.MeetingId == null && e.StartAt < to && e.EndAt > from)
            .ToListAsync(ct);
        var holidayKeys = personal.Any(e => e.Source is CalendarSources.Mdaemon or CalendarSources.Google)
            ? await HolidayKeysAsync(db, userId, ct) : [];
        items.AddRange(personal.Select(e => e.Source switch
        {
            // Mirrored from iDesk: read-only here, managed there.
            CalendarSources.IdeskZoom => new CalendarFeedItem($"event:{e.Id}", "idesk", "idesk-zoom", e.Title, e.StartAt, e.EndAt, e.AllDay,
                null, e.Location, e.Id, null, null, false, e.Location, e.Link, e.Visibility),
            CalendarSources.IdeskVisit => new CalendarFeedItem($"event:{e.Id}", "idesk", "idesk-visit", e.Title, e.StartAt, e.EndAt, e.AllDay,
                null, "ICT visit", e.Id, null, null, false, e.Location, null, e.Visibility),
            // Imported from a connected calendar (#110): read-only, its own colour and toggle per account calendar.
            CalendarSources.Mdaemon or CalendarSources.Google => ConnectedItem(e, holidayKeys),
            _ => new CalendarFeedItem($"event:{e.Id}", "personal", e.Type == "rapat" ? "meeting" : "event", e.Title, e.StartAt, e.EndAt, e.AllDay,
                null, null, e.Id, null, null, true, e.Location, e.Link, e.Visibility, Type: TagOf(e.CustomType)),
        }));

        // 2) Rapat yang saya ikuti/selenggarakan (termasuk event ruang chat), kecuali dibatalkan.
        var meetings = await db.Meetings.AsNoTracking()
            .Where(m => m.Status != MeetingStatus.Cancelled && m.StartAt < to && m.EndAt > from
                && (m.OrganizerId == userId || m.Attendees.Any(a => a.UserId == userId && a.RsvpStatus != "decline")))
            .Select(m => new
            {
                m.Id, m.Title, m.StartAt, m.EndAt, m.Location, m.Link, m.RoomId, m.OrganizerId, m.Visibility, m.Kind,
                HasAttendees = m.Attendees.Any(),
                OrganizerName = m.Organizer.Name,
                Rsvp = m.Attendees.Where(a => a.UserId == userId).Select(a => a.RsvpStatus).FirstOrDefault(),
                EventId = db.CalendarEvents.Where(e => e.MeetingId == m.Id).OrderBy(e => e.CreatedAt).Select(e => (Guid?)e.Id).FirstOrDefault(),
                AllDay = db.CalendarEvents.Where(e => e.MeetingId == m.Id).Select(e => e.AllDay).FirstOrDefault(),
                RoomName = db.ChatRooms.Where(r => r.Id == m.RoomId).Select(r => r.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);
        foreach (var m in meetings)
        {
            var isRoom = m.RoomId is not null;
            if (isRoom && !access.Chat) continue;
            var kind = MeetingKind.Of(m.Kind, m.Location, m.HasAttendees);
            items.Add(new CalendarFeedItem(
                $"meeting:{m.Id}", isRoom ? "chat" : "meetings", "meeting", m.Title, m.StartAt, m.EndAt, m.AllDay,
                m.EventId is null ? (isRoom ? $"/chat/{m.RoomId}" : $"/calls?tab=scheduled&meeting={m.Id}") : null,
                isRoom ? m.RoomName : $"Organizer: {m.OrganizerName}",
                m.EventId, m.Id, m.Rsvp ?? (m.OrganizerId == userId ? "accept" : null), m.OrganizerId == userId, m.Location, m.Link, m.Visibility,
                kind, kind == MeetingKind.Room ? IPop.Application.Hall.HallBooking.RoomKey(m.Location) : null));
        }

        // 3) Proyek saya: tugas saya yang belum selesai, milestone, hari libur/off proyek.
        if (access.Projects)
        {
            var myProjects = db.ProjectMembers.Where(pm => pm.UserId == userId).Select(pm => pm.ProjectId)
                .Union(db.Projects.Where(p => p.OwnerId == userId).Select(p => p.Id));

            var tasks = await db.ProjectTasks.AsNoTracking()
                .Where(x => x.DueDate != null && x.DueDate >= dayFrom && x.DueDate < dayTo
                    && x.Status != "done" && !x.IsTemplate && x.Project.IsActive
                    && x.Assignees.Any(a => a.UserId == userId))
                .Select(x => new { x.Id, x.Title, x.DueDate, x.ProjectId, ProjectName = x.Project.Name, x.Priority, x.Status })
                .ToListAsync(ct);
            var today = DateTime.UtcNow.Date;
            // A due date with a time of day shows at that time (30 min); a plain date stays all-day.
            items.AddRange(tasks.Select(x => new CalendarFeedItem(
                $"task:{x.Id}", "projects", x.DueDate!.Value.Date < today ? "task-overdue" : "task", x.Title,
                x.DueDate!.Value.TimeOfDay == TimeSpan.Zero ? x.DueDate!.Value.Date : x.DueDate!.Value.AddMinutes(-30),
                x.DueDate!.Value.TimeOfDay == TimeSpan.Zero ? x.DueDate!.Value.Date.AddDays(1) : x.DueDate!.Value,
                x.DueDate!.Value.TimeOfDay == TimeSpan.Zero,
                $"/projects/{x.ProjectId}?task={x.Id}", $"{x.ProjectName} · due", null, null, null, false, null, null)));

            var milestones = await db.ProjectMilestones.AsNoTracking()
                .Where(ms => ms.DueDate >= dayFrom && ms.DueDate < dayTo && ms.Project.IsActive && myProjects.Contains(ms.ProjectId))
                .Select(ms => new { ms.Id, ms.Title, ms.DueDate, ms.AchievedAt, ms.ProjectId, ProjectName = ms.Project.Name })
                .ToListAsync(ct);
            items.AddRange(milestones.Select(ms => new CalendarFeedItem(
                $"milestone:{ms.Id}", "projects", ms.AchievedAt is null ? "milestone" : "milestone-done", ms.Title,
                ms.DueDate.Date, ms.DueDate.Date.AddDays(1), true,
                $"/projects/{ms.ProjectId}", $"{ms.ProjectName} · milestone", null, null, null, false, null, null)));

            var offDays = await db.WorkCalendarEntries.AsNoTracking()
                .Where(w => w.Kind != "workday" && w.Date >= dayFrom && w.Date < dayTo && w.Project.IsActive && myProjects.Contains(w.ProjectId))
                .Select(w => new { w.Id, w.Date, w.Kind, w.Title, w.ProjectId, ProjectName = w.Project.Name })
                .ToListAsync(ct);
            items.AddRange(offDays.Select(w => new CalendarFeedItem(
                $"workday:{w.Id}", "projects", w.Kind, w.Title ?? (w.Kind == "holiday" ? "Holiday" : "Team off day"),
                w.Date.Date, w.Date.Date.AddDays(1), true,
                $"/projects/{w.ProjectId}", w.ProjectName, null, null, null, false, null, null)));
        }

        // 4) Email terjadwal saya.
        if (access.Mail)
        {
            var mails = await db.Mails.AsNoTracking()
                .Where(m => m.SenderId == userId && m.Status == "scheduled" && m.CancelledAt == null
                    && m.ScheduledAt != null && m.ScheduledAt >= from && m.ScheduledAt < to)
                .Select(m => new { m.Id, m.Subject, m.ScheduledAt })
                .ToListAsync(ct);
            items.AddRange(mails.Select(m => new CalendarFeedItem(
                $"mail:{m.Id}", "mail", "scheduled-mail", string.IsNullOrWhiteSpace(m.Subject) ? "(no subject)" : m.Subject,
                m.ScheduledAt!.Value, m.ScheduledAt!.Value.AddMinutes(15), false,
                $"/mail?mailId={m.Id}", "Scheduled send", null, null, null, false, null, null)));
        }

        // 5) Berita/memo: terbit dalam rentang (sesuai target pembaca), batas konfirmasi baca saya,
        //    dan — bagi pengelola berita — jadwal terbit yang akan datang.
        if (access.News)
        {
            viewer ??= await NewsViewerAsync(db, userId, ct);
            var visible = VisibleNews(db, viewer);
            var canManage = viewer.CanManageNews;
            var now = DateTime.UtcNow;
            var posts = await visible
                .Where(p => p.Status == "published")
                .Where(p => (p.PublishAt ?? p.PublishedAt) >= from && (p.PublishAt ?? p.PublishedAt) < to)
                .Where(p => canManage || p.PublishAt == null || p.PublishAt <= now)
                .Select(p => new { p.Id, p.Title, p.Type, At = (p.PublishAt ?? p.PublishedAt)!.Value })
                .ToListAsync(ct);
            items.AddRange(posts.Select(p => new CalendarFeedItem(
                $"news:{p.Id}", "news", p.At > now ? "news-scheduled" : p.Type, p.Title, p.At, p.At.AddMinutes(30), false,
                $"/news/{p.Id}", p.At > now ? $"Scheduled {TypeLabel(p.Type)}" : TypeLabel(p.Type), null, null, null, false, null, null)));

            var acked = db.NewsAcknowledgements.Where(a => a.UserId == userId).Select(a => a.NewsPostId);
            var ackDue = await visible
                .Where(p => p.Status == "published" && p.RequiresAcknowledgement && p.AckDueAt != null
                    && p.AckDueAt >= from && p.AckDueAt < to && (p.PublishAt == null || p.PublishAt <= now) && !acked.Contains(p.Id))
                .Select(p => new { p.Id, p.Title, p.AckDueAt })
                .ToListAsync(ct);
            items.AddRange(ackDue.Select(p => new CalendarFeedItem(
                $"ack:{p.Id}", "news", "ack-due", $"Confirm read: {p.Title}", p.AckDueAt!.Value, p.AckDueAt!.Value.AddMinutes(15), false,
                $"/news/{p.Id}", "Acknowledgement due", null, null, null, false, null, null)));
        }

        // 6) National holidays, cuti bersama and company days off — everyone (or everyone of that site) sees them, unless an admin hid them.
        var site = await Holidays.HolidayQueries.SiteOfAsync(db, userId, ct);
        var holidays = await Holidays.HolidayQueries.VisibleTo(db, site)
            .Where(h => h.Date >= dayFrom && h.Date < dayTo).ToListAsync(ct);
        items.AddRange(holidays.Select(h => new CalendarFeedItem(
            $"holiday:{h.Id}", "holidays", Holidays.HolidayQueries.FeedKind(h.Kind), h.Title,
            h.Date.Date, h.Date.Date.AddDays(1), true, null, Holidays.HolidayQueries.Label(h.Kind),
            null, null, null, false, null, null, IsHoliday: true)));

        // 7) My open iDesk tickets with a target date (SLA) or a scheduled visit.
        if (access.Tickets)
        {
            var tickets = await db.Tickets.AsNoTracking()
                .Where(x => x.UserId == userId && x.RemovedAt == null && x.Status != "CLOSED" && x.Status != "CANCELLED" && x.Status != "RESOLVED"
                    && x.SlaTarget != null && x.SlaTarget >= from && x.SlaTarget < to)
                .Select(x => new { x.Id, x.Title, x.TicketNumber, x.SlaTarget })
                .ToListAsync(ct);
            items.AddRange(tickets.Select(x => new CalendarFeedItem(
                $"ticket:{x.Id}", "tickets", "ticket-due", x.Title, x.SlaTarget!.Value.AddMinutes(-30), x.SlaTarget!.Value, false,
                $"/tickets/{x.Id}", x.TicketNumber is null ? "Ticket due" : $"Ticket {x.TicketNumber} due", null, null, null, false, null, null)));
        }

        // 8) To-dos in Notes that are mine (a person and a due date). Only while I can still open the note; they are all-day items that
        //    open the note. Never part of anyone else's free/busy: they are reminders, not time blocked.
        if (access.Notes)
        {
            var dueFrom = DateOnly.FromDateTime(dayFrom);
            var dueTo = DateOnly.FromDateTime(dayTo);
            var todos = new List<(Guid PageId, string ItemKey, DateOnly Due, string Text)>();
            var pageTitles = new Dictionary<Guid, string>();
            const int batchSize = 300;
            for (var skip = 0; todos.Count < batchSize && skip < batchSize * 10; skip += batchSize)
            {
                var batch = await db.NoteTodoDues.AsNoTracking()
                    .Where(x => x.AssigneeId == userId && !x.Done && x.Due >= dueFrom && x.Due < dueTo
                        && db.NotePages.Any(p => p.Id == x.PageId && p.DeletedAt == null))
                    .OrderBy(x => x.Due).ThenBy(x => x.PageId).ThenBy(x => x.ItemKey)
                    .Skip(skip).Take(batchSize)
                    .Select(x => new { x.PageId, x.ItemKey, x.Due, x.Text }).ToListAsync(ct);
                if (batch.Count == 0) break;

                var openable = await IPop.Infrastructure.Notes.NoteVisibility.OpenableAsync(db, userId, batch.Select(t => t.PageId).Distinct().ToList(), ct);
                if (openable.Count > 0)
                {
                    var missing = openable.Where(id => !pageTitles.ContainsKey(id)).ToList();
                    if (missing.Count > 0)
                    {
                        var fetched = await db.NotePages.AsNoTracking().Where(p => missing.Contains(p.Id))
                            .Select(p => new { p.Id, p.Title }).ToListAsync(ct);
                        foreach (var f in fetched) pageTitles[f.Id] = f.Title;
                    }
                    foreach (var t in batch)
                    {
                        if (!openable.Contains(t.PageId)) continue;
                        todos.Add((t.PageId, t.ItemKey, t.Due, t.Text));
                        if (todos.Count >= batchSize) break;
                    }
                }
                if (batch.Count < batchSize) break;
            }
            items.AddRange(todos.Select(t =>
            {
                var day = DateTime.SpecifyKind(t.Due.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
                var page = pageTitles.GetValueOrDefault(t.PageId);
                return new CalendarFeedItem($"note:{t.PageId}:{t.ItemKey}", "notes", "note-todo", string.IsNullOrWhiteSpace(t.Text) ? "To-do" : t.Text,
                    day, day.AddDays(1), true, $"/notes/{t.PageId}", string.IsNullOrWhiteSpace(page) ? "To-do in Notes" : $"To-do in {page}",
                    null, null, null, false, null, null);
            }));
        }

        return items.OrderBy(i => i.StartAt).ThenBy(i => i.Title).ToList();
    }

    /// The Admin event type (#206) of an event as the feed and the sharing views send it; null for a plain event.
    public static EventTypeTag? TagOf(CalendarEventType? t) =>
        t is null ? null : new EventTypeTag(t.Slug, t.Name, t.Icon, t.Color, t.CountsAsBusy);

    private static string TypeLabel(string type) => type switch
    {
        "memo" => "Memo",
        "announcement" => "Announcement",
        "condolence" or "duka" => "Condolence",
        _ => "News",
    };

    /// Same targeting rules as the News reader feed: untargeted = everyone; otherwise all / user NIK /
    /// department code / role name / project membership.
    private static IQueryable<NewsPost> VisibleNews(IPopDbContext db, CalendarNewsViewer viewer)
    {
        var nik = viewer.Nik;
        var deptCode = viewer.DepartmentCode;
        var roles = viewer.Roles.ToList();
        var projects = viewer.ProjectIds.ToList();
        return db.NewsPosts.AsNoTracking().Where(p =>
            !db.NewsTargets.Any(t => t.NewsPostId == p.Id) ||
            db.NewsTargets.Any(t => t.NewsPostId == p.Id && (
                t.Kind == "all" ||
                (t.Kind == "user" && t.Value == nik) ||
                (t.Kind == "department" && deptCode != null && t.Value == deptCode) ||
                (t.Kind == "role" && roles.Contains(t.Value!)) ||
                (t.Kind == "project" && projects.Contains(t.Value!)))));
    }

    /// For a caller that already read the user's NIK, department, roles and project memberships.
    public static async Task<CalendarNewsViewer> NewsViewerAsync(IPopDbContext db, Guid userId, string nik, string? deptCode,
        IReadOnlyCollection<string> roles, IReadOnlyCollection<string> projectIds, CancellationToken ct)
    {
        var canManage = roles.Contains("Admin") || await CanPublishNewsAsync(db, userId, ct);
        return new CalendarNewsViewer(nik, deptCode, roles, projectIds, canManage);
    }

    private static Task<bool> CanPublishNewsAsync(IPopDbContext db, Guid userId, CancellationToken ct) =>
        (from ur in db.UserRoles join rp in db.RolePermissions on ur.RoleId equals rp.RoleId
         where ur.UserId == userId && rp.Permission.Code == "news.publish" select rp).AnyAsync(ct);

    private static async Task<CalendarNewsViewer> NewsViewerAsync(IPopDbContext db, Guid userId, CancellationToken ct)
    {
        var viewer = await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);
        var roles = await db.UserRoles.AsNoTracking().Where(ur => ur.UserId == userId).Select(ur => ur.Role.Name).ToListAsync(ct);
        var deptCode = viewer.DepartmentId is null ? null
            : await db.Departments.AsNoTracking().Where(d => d.Id == viewer.DepartmentId).Select(d => d.Code).FirstOrDefaultAsync(ct);
        var projects = (await db.ProjectMembers.AsNoTracking().Where(pm => pm.UserId == userId).Select(pm => pm.ProjectId).ToListAsync(ct))
            .Select(id => id.ToString("D")).ToList();
        var canManage = roles.Contains("Admin") || await CanPublishNewsAsync(db, userId, ct);
        return new CalendarNewsViewer(viewer.Nik, deptCode, roles, projects, canManage);
    }

}
