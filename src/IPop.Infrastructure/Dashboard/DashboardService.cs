using IPop.Core.Entities;
using IPop.Application.Calls;
using IPop.Application.Calendar;
using IPop.Application.Rbac;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Rbac;
using IPop.Application.Dashboard;
using IPop.Application.Notifications;
using IPop.Core.Presence;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Dashboard;

/// Aggregates the v6 Dashboard in one call. Every list is capped small — the page is a
/// summary; each card links through to its module for the full view.
public sealed class DashboardService(IPopDbContext db, ILiveKitTokenService? liveKit = null, IPermissionEvaluator? permissions = null,
    DashboardSharedCache? shared = null, IPop.Infrastructure.Files.SynologySessionCache? nasSessions = null) : IDashboardService
{
    public async Task<DashboardDto?> GetAsync(Guid userId, CancellationToken ct = default)
    {
        // ~30 small reads on one pooled connection: otherwise each read takes a connection from the pool and gives it
        // back (a DISCARD ALL round trip per read), which under a login burst means ~30 pool waits per Dashboard.
        await db.Database.OpenConnectionAsync(ct);
        try { return await BuildAsync(userId, ct); }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    /// <summary>
    /// "n of m connected" counts only sites with a live session or a recent successful call in this API
    /// process (BIGIS #55 B11), not stored rows. Signed-in sites nobody has opened yet are "not checked".
    /// </summary>
    internal DashboardStatusItem NasDashboardStatus(
        IReadOnlyList<(string Server, bool IsInvalid, string? Username)> rows, Guid userId)
    {
        if (rows.Count == 0) return new("Synology NAS", "unknown", "Not connected");
        var cache = nasSessions ?? new IPop.Infrastructure.Files.SynologySessionCache();
        var states = rows.Select(r => IPop.Infrastructure.Files.NasSiteStatus
            .Compute(r.Server, true, r.IsInvalid, r.Username, userId, cache).State).ToList();
        var connected = states.Count(s => s == IPop.Application.Files.SiteStates.Connected);
        var notChecked = states.Count(s => s == IPop.Application.Files.SiteStates.Unchecked);
        var detail = $"{connected} of {rows.Count} connected" + (notChecked > 0 ? $", {notChecked} not checked yet" : "");
        return new("Synology NAS", states.Any(IPop.Application.Files.SiteStates.NeedsAttention) ? "warn" : "ok", detail);
    }

    private async Task<DashboardDto?> BuildAsync(Guid userId, CancellationToken ct)
    {
        var me = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (me is null) return null;

        // Roles are read once, first: projects, news targeting and the calendar's news part use them, and so does the
        // NIK rule (only an admin gets a NIK in the lists below).
        var roles = await db.UserRoles.AsNoTracking().Where(ur => ur.UserId == userId).Select(ur => ur.Role.Name).ToListAsync(ct);
        var isAdmin = roles.Contains("Admin");

        // Module read grants, the same ones the modules' own endpoints ask for: a module this person may not read shows nothing here.
        var perms = permissions ?? new PermissionEvaluator(db);
        var access = await CalendarFeedAccess.ForAsync(perms, userId, ct);

        var now = DateTime.UtcNow;
        var tz = ResolveTimeZone(me.TimeZoneId);
        var localToday = TimeZoneInfo.ConvertTimeFromUtc(now, tz).Date;
        var dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(localToday, tz);
        var dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(localToday.AddDays(1), tz);

        // ── Mail ──
        var mailCounts = await db.MailRecipients.AsNoTracking()
            .Where(r => r.UserId == userId && r.Folder == "inbox")
            .GroupBy(r => 1)
            .Select(g => new { Inbox = g.Count(), Unread = g.Count(r => !r.IsRead && !r.IsMuted) })
            .FirstOrDefaultAsync(ct);
        var mailUnread = mailCounts?.Unread ?? 0;
        var mailInbox = mailCounts?.Inbox ?? 0;

        // ── Chat ── (same unread rule as ChatBadgeProvider)
        // Everything from Chat below goes through myRooms: rooms I am in now, the rule of every Chat read.
        var myRooms = db.ChatRoomMembers.AsNoTracking().Where(m => access.Chat && m.UserId == userId && m.LeftAt == null).Select(m => m.RoomId);
        var settings = await db.ChatRoomUserSettings.AsNoTracking().Where(s => s.UserId == userId).ToListAsync(ct);
        var settingsByRoom = settings.ToDictionary(s => s.RoomId);
        var rooms = await db.ChatRooms.AsNoTracking()
            .Where(r => r.IsActive && myRooms.Contains(r.Id))
            .OrderByDescending(r => r.LastMessageAt)
            .Select(r => new { r.Id, r.Type, r.Name, r.AvatarColor, r.LastMessageAt })
            .ToListAsync(ct);
        rooms = rooms.Where(r => !(settingsByRoom.TryGetValue(r.Id, out var s) && s.IsArchived)).ToList();

        var roomIds = rooms.Select(r => r.Id).ToList();
        // Counted in SQL, per room, after each room's own read mark: this used to load every message from others in
        // all of the user's rooms (the whole chat history) on every Dashboard load and count them in memory.
        var unreadByRoom = (await (
                from m in db.ChatMessages.AsNoTracking()
                where roomIds.Contains(m.RoomId) && m.ThreadParentId == null && m.SenderId != userId && m.Type != "system"
                join st in db.ChatRoomUserSettings.AsNoTracking().Where(x => x.UserId == userId) on m.RoomId equals st.RoomId into sts
                from st in sts.DefaultIfEmpty()
                where st == null || st.LastReadMessageAt == null || m.CreatedAt > st.LastReadMessageAt
                group m by m.RoomId into g
                select new { RoomId = g.Key, N = g.Count() })
            .ToListAsync(ct))
            .ToDictionary(x => x.RoomId, x => x.N);
        int UnreadIn(Guid roomId)
        {
            settingsByRoom.TryGetValue(roomId, out var s);
            if (s is { IsMuted: true } && (s.MuteExpiresAt is null || s.MuteExpiresAt > now)) return 0;
            return unreadByRoom.GetValueOrDefault(roomId);
        }
        var chatUnread = roomIds.Sum(UnreadIn);

        var topRooms = rooms.Take(8).ToList(); // the page shows 4, and up to 8 on a tall, wide monitor
        var topIds = topRooms.Select(r => r.Id).ToList();
        // One index look-up (RoomId, CreatedAt) per room, as in Chat's room list: a GroupBy(...).First() here became
        // ROW_NUMBER() over every message these rooms ever had. topIds only holds rooms I am in now.
        var lastIds = db.ChatRooms.Where(r => topIds.Contains(r.Id))
            .Select(r => db.ChatMessages.Where(m => m.RoomId == r.Id && m.ThreadParentId == null && m.Type != "system")
                .OrderByDescending(m => m.CreatedAt).Select(m => (Guid?)m.Id).FirstOrDefault());
        var lastMsgs = await db.ChatMessages.AsNoTracking().Where(m => lastIds.Contains(m.Id))
            .Select(m => new { m.RoomId, m.Content, m.IsDeleted, m.CreatedAt })
            .ToListAsync(ct);
        var dmPeers = await db.ChatRoomMembers.AsNoTracking()
            .Where(m => topIds.Contains(m.RoomId) && m.UserId != userId)
            .Select(m => new { m.RoomId, m.UserId, m.User.Name, m.User.Nik })
            .ToListAsync(ct);
        var chats = topRooms.Select(r =>
        {
            var last = lastMsgs.FirstOrDefault(m => m.RoomId == r.Id);
            var peer = r.Type == "dm" ? dmPeers.FirstOrDefault(p => p.RoomId == r.Id) : null;
            var name = r.Type == "dm" ? peer?.Name ?? "Direct message" : PasscodeMask.Title(r.Name ?? "Group");
            var text = last is null ? null : last.IsDeleted ? "Message deleted" : ChatSnip(last.Content, 80);
            return new DashboardChatItem(r.Id, r.Type, name, text, last?.CreatedAt ?? r.LastMessageAt, UnreadIn(r.Id), r.AvatarColor,
                peer is null ? null : PeopleViewer.Nik(isAdmin, peer.Nik), peer?.UserId);
        }).ToList();

        // ── Tasks ──
        var openTasks = await db.ProjectTasks.AsNoTracking()
            .Where(t => access.Projects && t.Status != "done" && !t.IsTemplate && t.Project.IsActive
                && t.Assignees.Any(a => a.UserId == userId))
            .Select(t => new { t.Id, t.ProjectId, t.Title, ProjectName = t.Project.Name, t.DueDate, t.Status, t.StatusOptionId })
            .ToListAsync(ct);
        var sortedTasks = openTasks.OrderBy(t => t.DueDate ?? DateTime.MaxValue).ThenBy(t => t.Title).ToList();
        bool IsOverdue(DateTime? due) => due is { } d && d.Date < localToday;
        var overdue = sortedTasks.Count(t => IsOverdue(t.DueDate));
        var myTasks = sortedTasks.Take(5)
            .Select(t => new DashboardTaskItem(t.Id, t.ProjectId, t.Title, t.ProjectName, t.DueDate, IsOverdue(t.DueDate), t.Status, t.StatusOptionId))
            .ToList();

        // ── Who I am ── (roles are read at the top of the build)
        var deptCode = me.DepartmentId is null ? null
            : await db.Departments.AsNoTracking().Where(d => d.Id == me.DepartmentId).Select(d => d.Code).FirstOrDefaultAsync(ct);
        var memberOfIds = await db.ProjectMembers.AsNoTracking().Where(pm => pm.UserId == userId).Select(pm => pm.ProjectId).ToListAsync(ct);
        var myProjectIds = memberOfIds.Select(g => g.ToString("D")).ToHashSet();

        // ── Projects ──
        var projects = await db.Projects.AsNoTracking()
            .Where(p => access.Projects && p.IsActive && p.Status != "completed" && (isAdmin || p.OwnerId == userId || memberOfIds.Contains(p.Id)))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(4)
            .Select(p => new DashboardProjectItem(p.Id, p.Name, p.Status,
                p.Tasks.Count(t => !t.IsTemplate && t.ParentTaskId == null && t.Status == "done"),
                p.Tasks.Count(t => !t.IsTemplate && t.ParentTaskId == null),
                p.Progress))
            .ToListAsync(ct);

        // ── Meetings ──
        var myMeetings = db.Meetings.AsNoTracking()
            .Where(m => m.Status != IPop.Core.Entities.MeetingStatus.Cancelled && (m.OrganizerId == userId || m.Attendees.Any(a => a.UserId == userId && a.RsvpStatus != "decline")));
        var next = await myMeetings.Where(m => m.EndAt >= now && (access.Chat || m.RoomId == null)).OrderBy(m => m.StartAt)
            .Select(m => new { m.Id, m.Title, m.StartAt }).FirstOrDefaultAsync(ct);
        var canPostNews = isAdmin
            || await perms.IsAllowedAsync(userId, "news.publish", null, ct)
            || await perms.IsAllowedAsync(userId, "news.approve", null, ct);
        var newsViewer = access.News ? await CalendarFeedService.NewsViewerAsync(db, userId, me.Nik, deptCode, roles, myProjectIds, ct) : null;
        var feed = await CalendarFeedService.BuildAsync(db, userId, dayStartUtc, dayEndUtc, access, ct, newsViewer);
        // Month feeds pad date-only queries. Match wall-calendar dates for this daily agenda.
        var agenda = feed.Where(i => i.AllDay
                ? i.StartAt.Date <= localToday && i.EndAt.Date > localToday
                : i.StartAt < dayEndUtc && i.EndAt > dayStartUtc)
            .OrderBy(i => i.AllDay ? 0 : 1).ThenBy(i => i.StartAt).ThenBy(i => i.Title)
            .Select(i => new DashboardAgendaItem(
                i.Kind switch { "task-overdue" => "task", "ticket-due" => "ticket", "company-holiday" or "cuti-holiday" => "holiday", _ => i.Kind },
                ParseFeedEntityId(i.Id), i.Title,
                // A chat meeting's subtitle is the room name, typed by people.
                (i.Source == "chat" ? PasscodeMask.Title(i.Subtitle) : i.Subtitle) is { Length: > 0 } sub ? sub : "Calendar",
                i.AllDay ? null : i.StartAt, i.AllDay ? null : i.EndAt,
                !i.AllDay && i.EndAt < now,
                i.Kind == "task-overdue" || (!i.AllDay && (i.Source is "projects" or "tickets") && i.EndAt < now),
                i.Url ?? (i.EventId is { } eventId ? $"/calendar?event={eventId}" : $"/calendar?date={localToday:yyyy-MM-dd}"),
                i.MeetingId is { } meetingId ? $"meeting-{meetingId:N}" : null, i.AllDay, i.Source))
            .ToList();

        // ── News ──
        var visibleNews = await db.NewsPosts.AsNoTracking()
            .Where(n => n.Status == "published" && (n.PublishAt == null || n.PublishAt <= now))
            .OrderByDescending(n => n.PublishedAt)
            .Take(30)
            .Select(n => new
            {
                n.Id, n.Type, n.Title, n.PublishedAt, n.RequiresAcknowledgement,
                Acked = db.NewsAcknowledgements.Any(a => a.NewsPostId == n.Id && a.UserId == userId),
                Targets = n.Targets.Select(t => new { t.Kind, t.Value }).ToList(),
            })
            .ToListAsync(ct);
        bool Visible(IEnumerable<(string Kind, string? Value)> targets)
        {
            var list = targets.ToList();
            return list.Count == 0 || list.Any(t => t.Kind switch
            {
                "all" => true,
                "user" => t.Value == me.Nik,
                "department" => t.Value is not null && t.Value == deptCode,
                "role" => t.Value is not null && roles.Contains(t.Value),
                "project" => t.Value is not null && myProjectIds.Contains(t.Value),
                _ => false,
            });
        }
        var news = visibleNews.Where(n => Visible(n.Targets.Select(t => (t.Kind, t.Value)))).ToList();
        var ackPending = news.Where(n => n.RequiresAcknowledgement && !n.Acked).ToList();

        // ── Needs your attention ──
        var attention = new List<DashboardAttentionItem>();
        attention.AddRange(ackPending.Select(n => new DashboardAttentionItem("ack",
            $"Acknowledge “{n.Title}”", "Memo requires your acknowledgement", "Read", $"/news?post={n.Id}", RefId: n.Id)));

        // Two days of my missed calls: the total is counted in SQL and only the newest three rows are read. Loading
        // every row and counting in memory sized the read by how busy the account was, not by what the card shows.
        var missedFilter = db.CallHistories.AsNoTracking()
            .Where(h => h.PerformerId == userId && h.Direction == "incoming" && h.Result == "missed" && h.StartedAt >= now.AddDays(-2));
        var missedCount = await missedFilter.CountAsync(ct);
        var missedTop = await missedFilter
            .OrderByDescending(h => h.StartedAt)
            .Take(3)
            .Select(h => new { h.CallId, h.StartedAt })
            .ToListAsync(ct);
        var missedCallIds = missedTop.Select(m => m.CallId).Distinct().ToList();
        var callers = missedCallIds.Count == 0 ? [] : await db.CallParticipants.AsNoTracking()
            .Where(p => missedCallIds.Contains(p.CallId) && p.UserId != userId)
            .OrderBy(p => p.Id)
            .Select(p => new { p.CallId, p.UserId, p.User.Name, p.User.Nik })
            .ToListAsync(ct);
        attention.AddRange(missedTop
            .Select(m => new { m.CallId, m.StartedAt, Caller = callers.FirstOrDefault(c => c.CallId == m.CallId) })
            .Where(m => m.Caller is not null)
            .Select(m => new DashboardAttentionItem("missed-call",
                $"Missed call from {m.Caller!.Name}", LocalLabel(m.StartedAt, tz, localToday), "Call back", "/calls", PeopleViewer.Nik(isAdmin, m.Caller.Nik), m.Caller.UserId, m.CallId)));

        // Tickets iDesk marked resolved wait for the requester (same rule as TicketsBadgeProvider).
        var confirmTickets = await db.Tickets.AsNoTracking()
            .Where(x => access.Tickets && x.UserId == userId && x.RemovedAt == null && x.Status == IPop.Application.Tickets.TicketStatus.Resolved)
            .OrderByDescending(x => x.ResolvedAt ?? x.UpdatedAt)
            .Take(5)
            .Select(x => new { x.Id, x.Title, x.Url, At = x.ResolvedAt ?? x.UpdatedAt })
            .ToListAsync(ct);
        attention.AddRange(confirmTickets.Select(x => new DashboardAttentionItem("ticket", x.Title,
            $"ICT marked it fixed · {LocalLabel(x.At, tz, localToday)}", "Confirm", $"/tickets/{x.Id}", RefId: x.Id,
            ActionUrl: IPop.Infrastructure.Tickets.HttpIdeskClient.PublicLink(x.Url))));

        // Only rooms I am still in: the text of a group I left or was removed from is not mine to read any more.
        var mentions = await db.ChatMentions.AsNoTracking()
            .Where(x => x.UserId == userId && myRooms.Contains(x.Message.RoomId) && x.Message.SenderId != userId && !x.Message.IsDeleted && x.CreatedAt >= now.AddDays(-7) && x.ReadAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Take(10)
            .Select(x => new { x.MessageId, x.Message.RoomId, x.Message.CreatedAt, x.Message.Content, Sender = x.Message.Sender.Name, Room = x.Message.Room.Name, x.Message.Room.Type })
            .ToListAsync(ct);
        attention.AddRange(mentions
            .Where(x => !(settingsByRoom.TryGetValue(x.RoomId, out var s) && s.LastReadMessageAt is { } lr && x.CreatedAt <= lr))
            .Take(3)
            .Select(x => new DashboardAttentionItem("mention",
                x.Type == "group" && x.Room is not null ? $"{FirstName(x.Sender)} mentioned you in {PasscodeMask.Title(x.Room)}" : $"{FirstName(x.Sender)} mentioned you",
                ChatSnip(x.Content, 90) ?? "", "Reply", $"/chat/{x.RoomId}", RefId: x.MessageId)));

        // Notes mentions / comment replies arrive as gateway notifications; unread ones still need a look.
        // The title names the page, so only pages I can open now (Notes removes the rest itself, but as a best effort after the fact).
        var noteCandidates = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => access.Notes && d.UserId == userId && d.ReadAt == null && d.DoneAt == null && d.CreatedAt >= now.AddDays(-7)
                && (d.Request.EventType == "note.mention" || d.Request.EventType == "note.comment"))
            .OrderByDescending(d => d.CreatedAt)
            .Take(24)
            .Select(d => new { d.Id, d.Request.Title, d.Request.TargetUrl, d.CreatedAt })
            .ToListAsync(ct);
        var openableNoted = await IPop.Infrastructure.Notes.NoteVisibility.OpenableAsync(db, userId,
            noteCandidates.Select(n => NotePageId(n.TargetUrl)).OfType<Guid>().Distinct().ToList(), ct);
        var noteNotes = noteCandidates.Where(n => NotePageId(n.TargetUrl) is { } page && openableNoted.Contains(page)).Take(3).ToList();
        // The title carries the page name, typed by people: hidden like the Notifications page's row title.
        attention.AddRange(noteNotes.Select(n => new DashboardAttentionItem("note", PasscodeMask.Title(n.Title),
            $"Notes · {LocalLabel(n.CreatedAt, tz, localToday)}", "Open", n.TargetUrl!, RefId: n.Id)));

        attention.AddRange(sortedTasks.Where(t => IsOverdue(t.DueDate)).Take(3).Select(t => new DashboardAttentionItem("overdue",
            $"“{t.Title}” is overdue", $"{t.ProjectName} · due {t.DueDate:dd MMM}", "Open", $"/projects/{t.ProjectId}?task={t.Id}", RefId: t.Id)));

        // ── Notes ── pages I visited lately, topped up with ones I own (filtered to live openable access).
        var visitedCandidates = await db.NoteVisits.AsNoTracking()
            .Where(v => access.Notes && v.UserId == userId && db.NotePages.Any(p => p.Id == v.PageId && p.DeletedAt == null))
            .OrderByDescending(v => v.VisitedAt)
            .Take(24)
            .Select(v => v.PageId)
            .ToListAsync(ct);
        var openableVisited = await IPop.Infrastructure.Notes.NoteVisibility.OpenableAsync(db, userId, visitedCandidates, ct);
        var visited = visitedCandidates.Where(openableVisited.Contains).Take(4).ToList();
        var ownedCandidates = await db.NotePages.AsNoTracking()
            .Where(p => access.Notes && p.OwnerId == userId && p.DeletedAt == null && !p.IsGuide && !visited.Contains(p.Id))
            .OrderByDescending(p => p.UpdatedAt)
            .Take(12)
            .Select(p => p.Id)
            .ToListAsync(ct);
        var openableOwned = await IPop.Infrastructure.Notes.NoteVisibility.OpenableAsync(db, userId, ownedCandidates, ct);
        var owned = ownedCandidates.Where(openableOwned.Contains).Take(4).ToList();
        var noteIds = visited.Concat(owned).Take(4).ToList();
        var favs = await db.NoteFavorites.AsNoTracking().Where(f => f.UserId == userId && noteIds.Contains(f.PageId)).Select(f => f.PageId).ToListAsync(ct);
        var notePages = await db.NotePages.AsNoTracking()
            .Where(p => noteIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Title, p.Emoji, p.UpdatedAt, p.UpdatedById, Editor = db.Users.Where(u => u.Id == p.UpdatedById).Select(u => u.Name).FirstOrDefault() })
            .ToListAsync(ct);
        var notes = noteIds.Select(id => notePages.FirstOrDefault(p => p.Id == id)).Where(p => p is not null)
            .Select(p => new DashboardNoteItem(p!.Id, string.IsNullOrWhiteSpace(p.Title) ? "Untitled" : p.Title, p.Emoji,
                p.UpdatedById is null || p.UpdatedById == userId ? "You" : FirstName(p.Editor), p.UpdatedAt, favs.Contains(p.Id)))
            .ToList();

        // ── Files ── running jobs, plus ones that finished in the last day.
        var transfers = await db.FileOperations.AsNoTracking()
            .Where(o => o.UserId == userId && (o.Status == "Queued" || o.Status == "Running" || o.FinishedAt >= now.AddDays(-1)))
            .OrderByDescending(o => o.CreatedAt)
            .Take(2)
            .Select(o => new DashboardTransferItem(o.Id, o.Kind, o.Status, o.TotalFiles, o.CompletedFiles, o.FailedFiles,
                o.DestServer, o.DestDir, o.FinishedAt))
            .ToListAsync(ct);

        // ── Team online ──
        var online = await OnlineListAsync(userId, isAdmin, now, ct);

        // ── System status ── admins only: HRIS/mail/NAS health is operational detail, not for every employee
        // (the page already hid it, but the API sent it to everyone).
        var status = new List<DashboardStatusItem>();
        if (isAdmin)
        {
            status.Add(liveKit is { IsConfigured: true }
                ? new("Chat & Calls", "ok", "LiveKit SFU")
                : new("Chat & Calls", "ok", "Peer-to-peer calls"));
            var system = await SystemStatusAsync(ct);
            var outboxFailing = system.OutboxFailing;
            status.Add(outboxFailing > 0
                ? new("Mail", "warn", $"{outboxFailing} email(s) retrying")
                : new("Mail", "ok", "Operational"));
            status.Add(system.HrisStartedAt is not { } hrisAt
                ? new("HRIS sync", "unknown", "No runs yet")
                : new("HRIS sync", system.HrisSucceeded ? "ok" : "warn", "Last run " + LocalLabel(hrisAt, tz, localToday)));
            var nas = await db.SynologyCredentials.AsNoTracking().Where(c => c.UserId == userId)
                .Select(c => new { c.Server, c.IsInvalid, c.Username }).ToListAsync(ct);
            status.Add(NasDashboardStatus(nas.Select(n => (n.Server, n.IsInvalid, (string?)n.Username)).ToList(), userId));
        }

        return new DashboardDto(
            IPop.Application.PersonName.Display(me.Name) is { Length: > 0 } full ? full : "there",
            new DashboardKpis(mailUnread, mailInbox, chatUnread, rooms.Count, openTasks.Count, overdue,
                next?.StartAt, next?.Title, next?.Id, ackPending.Count, missedCount),
            agenda,
            attention,
            myTasks,
            projects,
            chats,
            news.Take(3).Select(n => new DashboardNewsItem(n.Id, n.Type, n.Title, n.PublishedAt, n.RequiresAcknowledgement && !n.Acked)).ToList(),
            online.Take(10).ToList(),
            online.Count,
            status,
            notes,
            transfers,
            isAdmin,
            canPostNews);
    }

    /// The same for everyone: the mail outbox and the last HRIS run. Shared for a few seconds when a cache is given.
    private async Task<DashboardSystemSnapshot> SystemStatusAsync(CancellationToken ct)
    {
        if (shared?.TryGetSystem(DateTime.UtcNow, out var cached) == true) return cached;
        var outboxFailing = await db.EmailOutbox.AsNoTracking().CountAsync(o => o.SentAt == null && o.LastError != null
            && o.FailureKind != EmailOutboxMessage.FailureExpired && o.FailureKind != EmailOutboxMessage.FailureSuperseded, ct);
        var lastRun = await db.HrisSyncRuns.AsNoTracking().OrderByDescending(r => r.StartedAt)
            .Select(r => new { r.StartedAt, r.Succeeded }).FirstOrDefaultAsync(ct);
        var snapshot = new DashboardSystemSnapshot(outboxFailing, lastRun?.StartedAt, lastRun?.Succeeded ?? false);
        shared?.SetSystem(snapshot, DateTime.UtcNow);
        return snapshot;
    }

    public async Task<DashboardOnlineDto> OnlineAsync(Guid userId, CancellationToken ct = default)
    {
        var online = await OnlineListAsync(userId, await PeopleViewer.CanSeeNikAsync(db, userId, ct), DateTime.UtcNow, ct);
        return new DashboardOnlineDto(online.Take(10).ToList(), online.Count);
    }

    private async Task<List<DashboardPersonItem>> OnlineListAsync(Guid userId, bool admin, DateTime now, CancellationToken ct)
    {
        var awayCutoff = now - PresenceStatus.OfflineAfter;
        var present = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && u.Id != userId && u.PresenceLastSeenAt > awayCutoff)
            .Select(u => new { u.Id, u.Nik, u.Name, u.PresenceLastSeenAt, u.PresenceManualStatus, u.PresenceIsIdle })
            .ToListAsync(ct);
        return present
            .Select(u => new DashboardPersonItem(u.Id, u.Name, PresenceStatus.ComputeStatus(u.PresenceLastSeenAt, u.PresenceManualStatus, now, u.PresenceIsIdle), PeopleViewer.Nik(admin, u.Nik) ?? ""))
            .Where(p => p.Status != "off")
            .OrderBy(p => p.Status == "on" ? 0 : p.Status == "busy" ? 1 : 2).ThenBy(p => p.Name)
            .ToList();
    }

    private static Guid ParseFeedEntityId(string id)
    {
        var start = id.IndexOf(':') + 1;
        if (start <= 0 || start >= id.Length) return Guid.Empty;
        var end = id.IndexOf(':', start);
        var part = end < 0 ? id.AsSpan(start) : id.AsSpan(start, end - start);
        return Guid.TryParse(part, out var parsed) ? parsed : Guid.Empty;
    }

    /// The page of a Notes notification's link, "/notes/{id}"; null when it names none.
    private static Guid? NotePageId(string? url) =>
        url is not null && url.StartsWith("/notes/", StringComparison.Ordinal) && Guid.TryParse(url.AsSpan(7), out var id) ? id : null;

    private static string FirstName(string? name) =>
        IPop.Application.PersonName.Short(name) is { Length: > 0 } s ? s : "there";

    private static string? Snip(string? s, int max) =>
        s is null ? null : s.Length <= max ? s : s[..max].TrimEnd() + "…";

    /// Chat message text for a Dashboard snippet. Outside Chat a typed passcode, OTP or password is hidden (PasscodeMask, as on
    /// the Notifications page), and hidden before the cut so no part of it is left. A poll message is "[poll]{json}" and its Votes hold voter keys (NIKs in old
    /// rows), so it is never shown raw: "Poll: <question>", or just "Poll" when there is no readable question.
    private static string? ChatSnip(string? content, int max)
    {
        if (content is null) return null;
        // Mention tokens read as "@Name" (Chat's own flattening), flattened before the cut so no half token or id is left.
        if (!IPop.Application.Chat.PollVotes.IsPoll(content)) return Snip(PasscodeMask.Body(IPop.Application.Chat.Mentions.MentionPlainText.Project(content)), max);
        string? question = null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(content[IPop.Application.Chat.PollVotes.Prefix.Length..]) is System.Text.Json.Nodes.JsonObject poll
                && poll["Question"] is System.Text.Json.Nodes.JsonValue q && q.TryGetValue<string>(out var text))
                question = string.Join(' ', IPop.Application.Chat.Mentions.MentionPlainText.Project(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception) { /* not valid JSON, or too deep: fall back to plain "Poll" */ }
        return string.IsNullOrEmpty(question) ? "Poll" : Snip(PasscodeMask.Body("Poll: " + question), max);
    }

    private static string LocalLabel(DateTime utc, TimeZoneInfo tz, DateTime localToday)
    {
        var l = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
        return l.Date == localToday ? $"Today, {l:HH:mm}"
            : l.Date == localToday.AddDays(-1) ? $"Yesterday, {l:HH:mm}"
            : l.ToString("dd MMM, HH:mm");
    }

    private static TimeZoneInfo ResolveTimeZone(string? id)
    {
        foreach (var candidate in new[] { id, "SE Asia Standard Time", "Asia/Jakarta" })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }
}
