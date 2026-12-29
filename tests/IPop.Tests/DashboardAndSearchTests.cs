using IPop.Core.Entities;
using IPop.Api.Endpoints;
using IPop.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

public class DashboardAndSearchTests
{
    [Fact]
    public async Task SearchService_ReturnsGroupedResults_AcrossPeopleProjectsNewsMail()
    {
        using var t = new TestDb();
        var me = t.AddUser("USER_ME");
        var colleague = t.AddUser("BOB_JONES");
        colleague.Name = "Bob Jones";

        var project = t.AddProject("Titan Project", me.Id);
        t.Db.ProjectTasks.Add(new ProjectTask
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id,
            Title = "Titan Task Alpha",
            Status = "todo",
            CreatedById = me.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });

        t.Db.NewsPosts.Add(new NewsPost
        {
            Id = Guid.NewGuid(),
            Type = "news",
            Title = "Titan Launch Announcement",
            Body = "Details about Titan",
            Status = "published",
            AuthorId = me.Id,
            PublishedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });

        var mail = new Mail
        {
            Id = Guid.NewGuid(),
            SenderId = colleague.Id,
            Subject = "Titan Update Briefing",
            Body = "Hello Titan team",
            Status = "sent",
            CreatedAt = DateTime.UtcNow
        };
        t.Db.Mails.Add(mail);
        t.Db.MailRecipients.Add(new MailRecipient
        {
            Id = Guid.NewGuid(),
            MailId = mail.Id,
            UserId = me.Id,
            RecipientType = "to",
            Folder = "inbox",
            CreatedAt = DateTime.UtcNow
        });

        await t.Db.SaveChangesAsync();

        var searchSvc = new SearchService(t.Verify());
        var results = await searchSvc.SearchAsync(me.Id, "Titan", default);

        Assert.NotEmpty(results);
        Assert.Contains(results, r => r.Group == "Projects" && r.Title == "Titan Project");
        Assert.Contains(results, r => r.Group == "Tasks" && r.Title == "Titan Task Alpha");
        Assert.Contains(results, r => r.Group == "News & Memos" && r.Title == "Titan Launch Announcement");
        Assert.Contains(results, r => r.Group == "Mail" && r.Title == "Titan Update Briefing");
    }

    [Fact]
    public async Task SearchService_News_RespectsAudienceAndSchedule()
    {
        using var t = new TestDb();
        var me = t.AddUser("SRCH_ME");
        var author = t.AddUser("SRCH_AUTH");
        NewsPost Post(string title, DateTime? publishAt = null)
        {
            var p = new NewsPost
            {
                Id = Guid.NewGuid(), Type = "news", Title = title, Body = "b", Status = "published",
                AuthorId = author.Id, PublishAt = publishAt, PublishedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            t.Db.NewsPosts.Add(p);
            return p;
        }
        Post("Orion for all");
        var scheduled = Post("Orion scheduled", DateTime.UtcNow.AddDays(2));
        var targeted = Post("Orion for someone else");
        t.Db.NewsTargets.Add(new NewsTarget { Id = Guid.NewGuid(), NewsPostId = targeted.Id, Kind = "user", Value = author.Nik });
        var mine = Post("Orion for me");
        t.Db.NewsTargets.Add(new NewsTarget { Id = Guid.NewGuid(), NewsPostId = mine.Id, Kind = "user", Value = me.Nik });
        await t.Db.SaveChangesAsync();

        var titles = (await new SearchService(t.Verify()).SearchAsync(me.Id, "Orion", default))
            .Where(r => r.Group == "News & Memos").Select(r => r.Title).OrderBy(x => x).ToList();

        Assert.Equal(["Orion for all", "Orion for me"], titles);
    }

    [Fact]
    public async Task DashboardService_AggregatesKpisTasksAttentionAndAgenda()
    {
        using var t = new TestDb();
        var me = t.AddAdmin("DASH_ME");
        me.Name = "Rina Wijaya";
        me.TimeZoneId = "UTC";
        var bob = t.AddUser("DASH_BOB");
        bob.PresenceLastSeenAt = DateTime.UtcNow;

        var project = t.AddProject("Kopi Line 3", me.Id);
        var overdue = new ProjectTask
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id, Title = "Calibrate roaster", Status = "todo",
            DueDate = DateTime.UtcNow.Date.AddDays(-2), CreatedById = me.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        var done = new ProjectTask
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id, Title = "Order beans", Status = "done",
            CreatedById = me.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        t.Db.ProjectTasks.AddRange(overdue, done);
        t.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = overdue.Id, UserId = me.Id, AssignedAt = DateTime.UtcNow });
        t.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = done.Id, UserId = me.Id, AssignedAt = DateTime.UtcNow });

        t.Db.NewsPosts.Add(new NewsPost
        {
            Id = Guid.NewGuid(), Type = "memo", Title = "Safety memo", Body = "Read me", Status = "published",
            RequiresAcknowledgement = true, AuthorId = bob.Id, PublishedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        // In progress (not +30min): a future start near midnight UTC would fall on tomorrow's agenda.
        var start = DateTime.UtcNow.AddMinutes(-5);
        t.Db.Meetings.Add(new Meeting
        {
            Id = Guid.NewGuid(), Title = "Line 3 standup", StartAt = start, EndAt = start.AddMinutes(30),
            OrganizerId = me.Id, CreatedAt = DateTime.UtcNow,
        });

        var mail = new Mail { Id = Guid.NewGuid(), SenderId = bob.Id, Subject = "Hi", Body = "x", Status = "sent", CreatedAt = DateTime.UtcNow };
        t.Db.Mails.Add(mail);
        t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = mail.Id, UserId = me.Id, RecipientType = "to", Folder = "inbox", CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.NotNull(dto);
        Assert.Equal("Rina Wijaya", dto.FirstName);
        Assert.Equal(1, dto.Kpis.MailUnread);
        Assert.Equal(1, dto.Kpis.OpenTasks);
        Assert.Equal(1, dto.Kpis.OverdueTasks);
        Assert.Equal("Line 3 standup", dto.Kpis.NextMeetingTitle);
        Assert.Equal(1, dto.Kpis.AckPending);
        Assert.Single(dto.MyTasks);
        Assert.True(dto.MyTasks[0].Overdue);
        Assert.Contains(dto.Attention, a => a.Kind == "ack" && a.Title.Contains("Safety memo"));
        Assert.Contains(dto.Attention, a => a.Kind == "overdue");
        Assert.Contains(dto.Agenda, a => a.Kind == "meeting" && a.Title == "Line 3 standup");
        Assert.Contains(dto.Projects, p => p.Name == "Kopi Line 3" && p.Done == 1 && p.Total == 2);
        Assert.Contains(dto.Online, p => p.UserId == bob.Id && p.Status == "on");
        Assert.Contains(dto.Status, s => s.Label == "HRIS sync");

        // Presence changes re-read only this list; it must match the full dashboard's card.
        var online = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).OnlineAsync(me.Id);
        Assert.Equal(dto.OnlineCount, online.OnlineCount);
        Assert.Equal(dto.Online.Select(p => p.UserId), online.Online.Select(p => p.UserId));
        Assert.DoesNotContain(online.Online, p => p.UserId == me.Id);
    }

    [Fact]
    public async Task Dashboard_attention_lists_my_resolved_tickets_and_rows_carry_what_their_actions_need()
    {
        using var t = new TestDb();
        var me = t.AddUser("DASH_TKT"); me.TimeZoneId = "UTC";
        var other = t.AddUser("DASH_TKT2");
        Ticket Add(Guid user, string title, string status, DateTime? removed = null)
        {
            var row = new Ticket { Id = Guid.NewGuid(), UserId = user, Provider = "idesk", Origin = "IPOP", Status = status, Priority = "LOW",
                Module = "ict", ModuleName = "ICT", Category = "Printer", Title = title, Url = "https://idesk.santos.co.id/tickets/7",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ResolvedAt = DateTime.UtcNow, RemovedAt = removed };
            t.Db.Tickets.Add(row);
            return row;
        }
        var mine = Add(me.Id, "Printer fixed", "RESOLVED");
        Add(me.Id, "Still open", "IN_PROGRESS"); Add(me.Id, "Gone", "RESOLVED", DateTime.UtcNow); Add(other.Id, "Not mine", "RESOLVED");
        var project = t.AddProject("Undo project", me.Id);
        var task = new ProjectTask { Id = Guid.NewGuid(), ProjectId = project.Id, GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id,
            Title = "Late", Status = "doing", DueDate = DateTime.UtcNow.Date.AddDays(-2), CreatedById = me.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        t.Db.ProjectTasks.Add(task);
        t.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = task.Id, UserId = me.Id, AssignedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();

        var dto = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id))!;

        var ticket = Assert.Single(dto.Attention, a => a.Kind == "ticket");
        Assert.Equal(("Printer fixed", "Confirm", $"/tickets/{mine.Id}", mine.Id), (ticket.Title, ticket.Cta, ticket.Url, ticket.RefId!.Value));
        Assert.StartsWith("https://", ticket.ActionUrl); Assert.Contains("7", ticket.ActionUrl!);
        // "Complete" on the overdue row finds the task (and the status Undo restores) in MyTasks.
        Assert.Equal(task.Id, Assert.Single(dto.Attention, a => a.Kind == "overdue").RefId);
        Assert.Equal("doing", Assert.Single(dto.MyTasks, x => x.Id == task.Id).Status);
    }

    [Fact]
    public async Task Dashboard_people_carry_user_ids_and_the_NIK_only_for_admins()
    {
        using var t = new TestDb();
        var employee = t.AddUser("PRIV_EMP"); employee.TimeZoneId = "UTC";
        var admin = t.AddAdmin("PRIV_ADM"); admin.TimeZoneId = "UTC";
        var bob = t.AddUser("PRIV_BOB"); bob.Name = "Bob Peer";
        bob.PresenceLastSeenAt = DateTime.UtcNow;
        var now = DateTime.UtcNow;
        foreach (var viewer in new[] { employee, admin })
        {
            var dm = t.AddRoom("dm", null);
            t.AddMember(dm.Id, viewer.Id); t.AddMember(dm.Id, bob.Id);
            t.AddMessage(dm.Id, bob.Id, "hi", at: now.AddMinutes(-1));
            var call = new CallRoom { Id = Guid.NewGuid(), CreatorId = bob.Id, Kind = "voice", Status = "ended",
                StartedAt = now.AddMinutes(-10), CreatedAt = now, UpdatedAt = now };
            t.Db.CallRooms.Add(call);
            t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = bob.Id, Status = "left", JoinedAt = now });
            t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = viewer.Id, Status = "missed", JoinedAt = now });
            t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = call.Id, PerformerId = viewer.Id, Direction = "incoming",
                Result = "missed", StartedAt = call.StartedAt, EndedAt = call.StartedAt });
        }
        await t.Db.SaveChangesAsync();

        var forEmployee = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(employee.Id))!;
        var forAdmin = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(admin.Id))!;
        var employeeOnline = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).OnlineAsync(employee.Id);

        // Everyone gets the user id for avatars, profile links, presence and "Call back".
        foreach (var dto in new[] { forEmployee, forAdmin })
        {
            Assert.Equal(bob.Id, Assert.Single(dto.Chats).PeerUserId);
            Assert.Equal(bob.Id, Assert.Single(dto.Attention, a => a.Kind == "missed-call").PeerUserId);
            Assert.Contains(dto.Online, p => p.UserId == bob.Id);
        }
        // Only the admin also gets the legacy NIK; nobody else, on either the full read or the online refresh.
        Assert.All(forEmployee.Online, p => Assert.Equal("", p.Nik));
        Assert.All(employeeOnline.Online, p => Assert.Equal("", p.Nik));
        Assert.Null(Assert.Single(forEmployee.Chats).PeerNik);
        Assert.Null(Assert.Single(forEmployee.Attention, a => a.Kind == "missed-call").PeerNik);
        Assert.Contains(forAdmin.Online, p => p.Nik == "PRIV_BOB");
        Assert.Equal("PRIV_BOB", Assert.Single(forAdmin.Chats).PeerNik);
        Assert.DoesNotContain("PRIV_BOB", System.Text.Json.JsonSerializer.Serialize(forEmployee));
    }

    [Fact]
    public async Task Dashboard_system_status_including_hris_is_only_sent_to_admins()
    {
        using var t = new TestDb();
        var employee = t.AddUser("DASH_EMP");
        var admin = t.AddAdmin("DASH_ADM");
        t.Db.HrisSyncRuns.Add(new HrisSyncRun
        {
            Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow.AddHours(-1), FinishedAt = DateTime.UtcNow.AddHours(-1),
            Succeeded = false, Error = "connection refused (10.10.6.51:27080)",
        });
        await t.Db.SaveChangesAsync();

        var forEmployee = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Db).GetAsync(employee.Id))!;
        var forAdmin = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Db).GetAsync(admin.Id))!;

        // The page hid the panel, but the API still sent HRIS/mail/NAS health to every employee.
        Assert.Empty(forEmployee.Status);
        Assert.Contains(forAdmin.Status, s => s.Label == "HRIS sync" && s.State == "warn");
    }

    [Fact]
    public async Task DashboardService_IncludesCalendarEventsNotesAndTransfers()
    {
        using var t = new TestDb();
        var me = t.AddUser("DASH_NOTES");
        me.TimeZoneId = "UTC";
        var now = DateTime.UtcNow;
        t.Db.CalendarEvents.Add(new CalendarEvent
        {
            Id = Guid.NewGuid(), Title = "Dentist", OwnerId = me.Id, StartAt = now.Date.AddHours(23), EndAt = now.Date.AddHours(23).AddMinutes(30), CreatedAt = now,
        });
        var page = new NotePage { Id = Guid.NewGuid(), OwnerId = me.Id, Title = "Rencana Q4", Accent = "default", Font = "default", CreatedAt = now, UpdatedAt = now };
        t.Db.NotePages.Add(page);
        t.Db.NoteFavorites.Add(new NoteFavorite { PageId = page.Id, UserId = me.Id, CreatedAt = now });
        t.Db.FileOperations.Add(new FileOperation
        {
            Id = Guid.NewGuid(), UserId = me.Id, Kind = "move", SourceServer = "nas1", DestServer = "nas1", ItemsJson = "[]",
            DestDir = "/Shared/Finance", Status = "Running", TotalFiles = 12, CompletedFiles = 7, CreatedAt = now,
        });
        await t.Db.SaveChangesAsync();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.NotNull(dto);
        Assert.Contains(dto.Agenda, a => a.Kind == "event" && a.Title == "Dentist");
        var note = Assert.Single(dto.Notes);
        Assert.Equal("Rencana Q4", note.Title);
        Assert.True(note.Favorite);
        Assert.Equal("You", note.EditedBy);
        var op = Assert.Single(dto.Transfers);
        Assert.Equal(7, op.CompletedFiles);
        Assert.Equal(0, dto.Kpis.MissedCalls);
        Assert.False(dto.IsAdmin);
    }

    [Fact]
    public async Task Dashboard_agenda_uses_calendar_sources_without_task_cap_and_respects_local_dates()
    {
        using var t = new TestDb();
        var me = t.AddUser("DASH_FEED");
        me.TimeZoneId = "Asia/Jakarta";
        var day = DateTime.UtcNow.AddHours(7).Date;
        var from = DateTime.SpecifyKind(day.AddHours(-7), DateTimeKind.Utc);
        var project = t.AddProject("Agenda project", me.Id);
        for (var i = 0; i < 4; i++)
        {
            var task = new ProjectTask { Id = Guid.NewGuid(), ProjectId = project.Id,
                GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id,
                Title = $"Due task {i}", Status = "todo", DueDate = i == 0 ? day : from.AddHours(10 + i), CreatedById = me.Id };
            t.Db.ProjectTasks.Add(task);
            t.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = task.Id, UserId = me.Id });
        }
        t.Db.ProjectMilestones.Add(new ProjectMilestone { Id = Guid.NewGuid(), ProjectId = project.Id, Title = "Launch", DueDate = day });
        t.Db.WorkCalendarEntries.Add(new WorkCalendarEntry { Id = Guid.NewGuid(), ProjectId = project.Id,
            Date = day, Kind = "off", Title = "Team off", CreatedById = me.Id });
        t.Db.CompanyHolidays.AddRange(
            new CompanyHoliday { Id = Guid.NewGuid(), Date = day, Title = "Today holiday" },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = day.AddDays(-1), Title = "Yesterday holiday" },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = day.AddDays(1), Title = "Tomorrow holiday" });
        t.Db.Mails.Add(new Mail { Id = Guid.NewGuid(), SenderId = me.Id, Subject = "Send report", Body = "x",
            Status = "scheduled", ScheduledAt = from.AddHours(8) });
        t.Db.NewsPosts.Add(new NewsPost { Id = Guid.NewGuid(), AuthorId = me.Id, Title = "Read memo", Body = "x", Type = "memo",
            // Published at the start of today (local), so it is never in the future whatever time the suite runs.
            Status = "published", PublishedAt = from.AddMinutes(1), RequiresAcknowledgement = true, AckDueAt = from.AddHours(12) });
        t.Db.Tickets.Add(new Ticket { Id = Guid.NewGuid(), UserId = me.Id, Provider = "idesk", Origin = "IPOP", Status = "IN_PROGRESS",
            Priority = "HIGH", Module = "ict", ModuleName = "ICT", Category = "Printer", Title = "Fix printer", SlaTarget = from.AddHours(14) });
        await t.Db.SaveChangesAsync();

        var dto = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Db, permissions: new FeedPermissions()).GetAsync(me.Id))!;
        var feed = await CalendarEndpoints.BuildFeedAsync(t.Db, me.Id, from, from.AddDays(1), CalendarEndpoints.FeedAccess.All, default);
        var expected = feed.Where(i => i.AllDay ? i.StartAt.Date <= day && i.EndAt.Date > day : i.StartAt < from.AddDays(1) && i.EndAt > from);
        Assert.Equal(expected.Select(i => i.Title).Order(), dto.Agenda.Select(i => i.Title).Order());
        Assert.Equal(4, dto.Agenda.Count(i => i.Kind == "task"));
        Assert.Contains(dto.Agenda, i => i.Kind == "milestone" && i.AllDay);
        Assert.Contains(dto.Agenda, i => i.Kind == "off" && i.Source == "projects");
        Assert.Contains(dto.Agenda, i => i.Kind == "scheduled-mail" && i.Source == "mail");
        Assert.Contains(dto.Agenda, i => i.Kind == "ack-due" && i.Source == "news");
        Assert.Contains(dto.Agenda, i => i.Kind == "memo");
        Assert.DoesNotContain(dto.Agenda, i => i.Title is "Yesterday holiday" or "Tomorrow holiday");
        var timed = Assert.Single(dto.Agenda, i => i.Title == "Due task 1");
        Assert.Equal(from.AddHours(11).AddMinutes(-30), timed.StartAt);
        Assert.Equal(from.AddHours(11), timed.EndAt);
        Assert.False(timed.AllDay);
        var dateOnly = Assert.Single(dto.Agenda, i => i.Title == "Due task 0");
        Assert.True(dateOnly.AllDay);
        Assert.Null(dateOnly.StartAt);
        var ticket = Assert.Single(dto.Agenda, i => i.Kind == "ticket");
        Assert.Equal(from.AddHours(14).AddMinutes(-30), ticket.StartAt);

        var denied = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Db, permissions: new FeedPermissions(false)).GetAsync(me.Id))!;
        Assert.DoesNotContain(denied.Agenda, i => i.Source is "projects" or "mail" or "news" or "tickets");
        Assert.Contains(denied.Agenda, i => i.Kind == "holiday");
        var noTickets = await CalendarEndpoints.BuildFeedAsync(t.Db, me.Id, from, from.AddDays(1),
            CalendarEndpoints.FeedAccess.All with { Tickets = false }, default);
        Assert.DoesNotContain(noTickets, i => i.Source == "tickets");
    }

    [Fact]
    public async Task Feed_access_evaluates_tickets_read_and_dashboard_defaults_to_denied()
    {
        using var t = new TestDb();
        var me = t.AddUser("DASH_DENIED");
        me.TimeZoneId = "UTC";
        t.Db.Tickets.Add(new Ticket { Id = Guid.NewGuid(), UserId = me.Id, Provider = "idesk", Origin = "IPOP", Status = "OPEN",
            Priority = "HIGH", Module = "ict", ModuleName = "ICT", Category = "Printer", Title = "Private ticket", SlaTarget = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();
        var permissions = new FeedPermissions();
        var access = await CalendarEndpoints.FeedAccess.ForAsync(permissions, me.Id, default);
        Assert.True(access.Tickets);
        Assert.Contains("tickets.read", permissions.Checked);
        var dto = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Db).GetAsync(me.Id))!;
        Assert.DoesNotContain(dto.Agenda, i => i.Source == "tickets");
    }

    private sealed class FeedPermissions(bool allowed = true) : IPop.Application.Rbac.IPermissionEvaluator
    {
        public List<string> Checked { get; } = [];
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default)
        {
            Checked.Add(permissionCode);
            return Task.FromResult(allowed);
        }
    }

    [Fact]
    public async Task Dashboard_chat_unread_counts_only_messages_after_each_rooms_read_mark()
    {
        using var t = new TestDb();
        var me = t.AddUser("DU_ME"); var b = t.AddUser("DU_B");
        var read = t.AddRoom("group", "Read"); var fresh = t.AddRoom("group", "Fresh");
        foreach (var r in new[] { read, fresh }) { t.AddMember(r.Id, me.Id); t.AddMember(r.Id, b.Id); }
        var now = DateTime.UtcNow;
        t.AddMessage(read.Id, b.Id, "old", at: now.AddMinutes(-30));
        t.AddMessage(read.Id, b.Id, "new", at: now.AddMinutes(-5));
        t.AddMessage(fresh.Id, b.Id, "a", at: now.AddMinutes(-3));
        t.AddMessage(fresh.Id, b.Id, "b", at: now.AddMinutes(-2));
        t.AddMessage(fresh.Id, me.Id, "mine", at: now.AddMinutes(-1));              // own messages never count
        t.Db.ChatRoomUserSettings.Add(new IPop.Core.Entities.ChatRoomUserSettings
            { UserId = me.Id, RoomId = read.Id, LastReadMessageAt = now.AddMinutes(-20) });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal(3, dto.Kpis.ChatUnread);   // 1 after the read mark + 2 in the never-read room
    }

    // BIGIS #229: a poll's Content is "[poll]{json}" and its Votes may hold voter NIKs (old rows): the widget shows a label only.
    [Fact]
    public async Task Dashboard_chat_snippet_of_a_poll_is_a_friendly_label_and_never_leaks_votes_or_raw_json()
    {
        using var t = new TestDb();
        var me = t.AddUser("DP_ME"); var b = t.AddUser("DP_B");
        var room = t.AddRoom("group", "Lunch");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        t.AddMessage(room.Id, b.Id, "[poll]{\"Question\":\"Where   do we\\nlunch?\",\"Options\":[\"A\",\"B\"],\"AllowMultiple\":false,\"Votes\":{\"0\":[\"1234567\",\"7654321\"]}}");
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        var text = Assert.Single(dto.Chats).LastMessage;
        Assert.Equal("Poll: Where do we lunch?", text);
        Assert.DoesNotContain("1234567", text); Assert.DoesNotContain("Votes", text); Assert.DoesNotContain("[poll]", text); Assert.DoesNotContain("{", text);
    }

    [Fact]
    public async Task Dashboard_chat_snippet_of_a_long_poll_question_is_cut_and_other_messages_stay_untouched()
    {
        using var t = new TestDb();
        var me = t.AddUser("DP2_ME"); var b = t.AddUser("DP2_B");
        var poll = t.AddRoom("group", "P"); var plain = t.AddRoom("group", "T");
        foreach (var r in new[] { poll, plain }) { t.AddMember(r.Id, me.Id); t.AddMember(r.Id, b.Id); }
        t.AddMessage(poll.Id, b.Id, "[poll]{\"Question\":\"" + new string('q', 200) + "\",\"Options\":[\"A\",\"B\"],\"Votes\":{\"1\":[\"9999999\"]}}");
        t.AddMessage(plain.Id, b.Id, "see you at [poll] time");
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        var cut = dto.Chats.Single(c => c.Id == poll.Id).LastMessage!;
        Assert.StartsWith("Poll: qqq", cut); Assert.EndsWith("…", cut); Assert.True(cut.Length <= 81); Assert.DoesNotContain("9999999", cut);
        Assert.Equal("see you at [poll] time", dto.Chats.Single(c => c.Id == plain.Id).LastMessage);
    }

    [Fact]
    public async Task Dashboard_chat_snippet_of_an_unreadable_poll_falls_back_to_plain_Poll()
    {
        using var t = new TestDb();
        var me = t.AddUser("DP3_ME"); var b = t.AddUser("DP3_B");
        var bad = new[] { "[poll]{not json 7777777", "[poll]{\"Question\":\"  \",\"Votes\":{\"0\":[\"7777777\"]}}", "[poll]{\"Votes\":{\"0\":[\"7777777\"]}}", "[poll]{\"Question\":42,\"Votes\":{\"0\":[\"7777777\"]}}" };
        foreach (var (content, i) in bad.Select((c, i) => (c, i)))
        {
            var room = t.AddRoom("group", "R" + i);
            t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
            t.AddMessage(room.Id, b.Id, content);
        }
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal(4, dto.Chats.Count);
        Assert.All(dto.Chats, c => Assert.Equal("Poll", c.LastMessage));
    }

    [Fact]
    public async Task Dashboard_mention_attention_row_of_a_poll_message_shows_the_label_not_the_json()
    {
        using var t = new TestDb();
        var me = t.AddUser("DP4_ME"); var b = t.AddUser("DP4_B");
        var room = t.AddRoom("group", "Mentions");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        var msg = t.AddMessage(room.Id, b.Id, "[poll]{\"Question\":\"Friday?\",\"Options\":[\"Y\",\"N\"],\"Votes\":{\"0\":[\"5555555\"]}}");
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        var row = Assert.Single(dto.Attention, a => a.Kind == "mention");
        Assert.Equal("Poll: Friday?", row.Sub);
    }

    // Chat stores a mention as "@[Name](u:id)": both Dashboard places read it as "@Name", like Chat does.
    [Fact]
    public async Task Dashboard_chat_snippet_and_mention_row_show_mention_tokens_as_at_name()
    {
        using var t = new TestDb();
        var me = t.AddUser("MT_ME"); var b = t.AddUser("MT_B");
        var room = t.AddRoom("group", "Mentions");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        var msg = t.AddMessage(room.Id, b.Id,
            $"@[Ann Lee](u:{me.Id:D}) @[all](all) see @[Site Alpha](p:{Guid.NewGuid():D}) and @[Fix door](t:{Guid.NewGuid():D})");
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        const string expected = "@Ann Lee @all see @Site Alpha and @Fix door";
        Assert.Equal(expected, Assert.Single(dto.Chats).LastMessage);
        Assert.Equal(expected, Assert.Single(dto.Attention, a => a.Kind == "mention").Sub);
    }

    // Typed passcodes, OTPs and passwords are hidden outside Chat (PasscodeMask, as on the Notifications page); Chat keeps them.
    [Theory]
    [InlineData("passcode 483920", "passcode hidden")]
    [InlineData("OTP: 771204 jangan disebar", "OTP hidden jangan disebar")]
    [InlineData("Password: rahasia", "Password hidden")]
    [InlineData("[poll]{\"Question\":\"PIN:\\n4821 ok?\",\"Votes\":{}}", "Poll: PIN hidden ok?")]
    [InlineData("rapat jam 14.00 di ruang 3, tiket 483920", "rapat jam 14.00 di ruang 3, tiket 483920")]
    public async Task Dashboard_chat_snippet_and_mention_row_hide_typed_secrets(string content, string expected)
    {
        using var t = new TestDb();
        var me = t.AddUser("PM_ME"); var b = t.AddUser("PM_B");
        var room = t.AddRoom("group", "Ops");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        var msg = t.AddMessage(room.Id, b.Id, content);
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal(expected, Assert.Single(dto.Chats).LastMessage);
        Assert.Equal(expected, Assert.Single(dto.Attention, a => a.Kind == "mention").Sub);
        Assert.Equal(content, t.Verify().ChatMessages.Single(m => m.Id == msg.Id).Content);
    }

    [Fact]
    public async Task Dashboard_chat_snippet_hides_a_secret_before_it_is_cut_and_in_a_room_name()
    {
        using var t = new TestDb();
        var me = t.AddUser("PC_ME"); var b = t.AddUser("PC_B");
        var room = t.AddRoom("group", "Wifi password: Santos2026");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        // The value straddles both cuts (80 and 90): cutting first would leave part of it on screen.
        var msg = t.AddMessage(room.Id, b.Id, new string('a', 64) + " password: Qx7Lm9Rt2Vb4Nk8 " + new string('z', 60));
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        var chat = Assert.Single(dto.Chats);
        var row = Assert.Single(dto.Attention, a => a.Kind == "mention");
        Assert.StartsWith(new string('a', 64) + " password hidden", chat.LastMessage);
        Assert.StartsWith(new string('a', 64) + " password hidden", row.Sub);
        Assert.DoesNotContain("Qx7", chat.LastMessage + row.Sub);
        Assert.Equal("Wifi password hidden", chat.Name);
        Assert.EndsWith("mentioned you in Wifi password hidden", row.Title);
    }

    // A Notes notification title carries the page name: hidden like the Notifications page's row title. Other titles stay as written.
    [Fact]
    public async Task Dashboard_attention_hides_a_secret_in_a_note_notification_title_only()
    {
        using var t = new TestDb();
        var me = t.AddUser("NT_ME");
        var client = new NotificationGatewayClient { Id = Guid.NewGuid(), ClientId = "ipop", SecretHash = "x" };
        t.Db.NotificationGatewayClients.Add(client);
        var page = new NotePage { Id = Guid.NewGuid(), OwnerId = me.Id, Title = "Page", Accent = "default", Font = "default", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        t.Db.NotePages.Add(page);
        foreach (var (type, title) in new[] { ("note.mention", "Budi mentioned you in Wifi password: Santos2026"),
            ("note.comment", "Budi replied to a comment in PIN 4821"), ("note.mention", "Budi mentioned you in Rapat 14.00") })
        {
            var req = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = title, Priority = "normal",
                EventType = type, Title = title, TargetUrl = $"/notes/{page.Id}", Body = "body", Status = "delivered", AcceptedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            t.Db.NotificationRequests.Add(req);
            t.Db.NotificationDeliveries.Add(new NotificationDelivery { Id = Guid.NewGuid(), RequestId = req.Id, UserId = me.Id,
                Status = "delivered", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        }
        t.Db.Tickets.Add(new Ticket { Id = Guid.NewGuid(), UserId = me.Id, Provider = "idesk", Origin = "IPOP", Status = IPop.Application.Tickets.TicketStatus.Resolved,
            Priority = "LOW", Module = "ict", ModuleName = "ICT", Category = "Printer", Title = "Reset password: Santos2026",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, ResolvedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal(new[] { "Budi mentioned you in Rapat 14.00", "Budi mentioned you in Wifi password hidden", "Budi replied to a comment in PIN hidden" },
            dto.Attention.Where(a => a.Kind == "note").Select(a => a.Title).Order(StringComparer.Ordinal));
        Assert.Equal("Reset password: Santos2026", Assert.Single(dto.Attention, a => a.Kind == "ticket").Title);
    }

    [Fact]
    public async Task Dashboard_agenda_hides_a_secret_in_a_chat_room_name()
    {
        using var t = new TestDb();
        var me = t.AddUser("AG_ME");
        var room = t.AddRoom("group", "Wifi password: Santos2026");
        t.AddMember(room.Id, me.Id);
        var now = DateTime.UtcNow;
        t.Db.Meetings.Add(new Meeting { Id = Guid.NewGuid(), Title = "Sync", RoomId = room.Id, OrganizerId = me.Id,
            StartAt = now, EndAt = now.AddMinutes(30), CreatedAt = now });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal("Wifi password hidden", Assert.Single(dto.Agenda, a => a.Source == "chat").Sub);
    }

    [Fact]
    public async Task Dashboard_chat_snippet_is_cut_after_the_mention_is_flattened()
    {
        using var t = new TestDb();
        var me = t.AddUser("MC1_ME"); var b = t.AddUser("MC1_B");
        var room = t.AddRoom("group", "Long");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        // The token straddles the 80-character cut: cutting the stored text first would leave half a token and an id.
        t.AddMessage(room.Id, b.Id, new string('a', 70) + $" @[Ann Lee](u:{me.Id:D}) " + new string('z', 60));
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal(new string('a', 70) + " @Ann Lee…", Assert.Single(dto.Chats).LastMessage);
    }

    [Fact]
    public async Task Dashboard_chat_snippet_flattens_a_mention_in_a_poll_question_and_labels_a_note_card()
    {
        using var t = new TestDb();
        var me = t.AddUser("MQ_ME"); var b = t.AddUser("MQ_B");
        var poll = t.AddRoom("group", "P"); var note = t.AddRoom("group", "N");
        foreach (var r in new[] { poll, note }) { t.AddMember(r.Id, me.Id); t.AddMember(r.Id, b.Id); }
        t.AddMessage(poll.Id, b.Id, $"[poll]{{\"Question\":\"Ask @[Ann Lee](u:{me.Id:D})?\",\"Options\":[\"Y\",\"N\"],\"Votes\":{{}}}}");
        t.AddMessage(note.Id, b.Id, "[note]{\"title\":\"Plan\",\"excerpt\":\"secret\"}");
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        Assert.Equal("Poll: Ask @Ann Lee?", dto.Chats.Single(c => c.Id == poll.Id).LastMessage);
        Assert.Equal("📄 Note", dto.Chats.Single(c => c.Id == note.Id).LastMessage);
    }

    [Fact]
    public async Task Dashboard_attention_leaves_out_a_mention_already_seen_in_its_thread()
    {
        using var t = new TestDb();
        var me = t.AddUser("MR_ME"); var b = t.AddUser("MR_B");
        var room = t.AddRoom("group", "Mentions");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, b.Id);
        var seen = t.AddMessage(room.Id, b.Id, "seen in the thread");
        var waiting = t.AddMessage(room.Id, b.Id, "still waiting");
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = seen.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow, ReadAt = DateTime.UtcNow });
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = waiting.Id, UserId = me.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();

        var dto = await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id);

        var row = Assert.Single(dto.Attention, a => a.Kind == "mention");
        Assert.Equal(waiting.Id, row.RefId);
    }
    [Fact]
    public async Task Dashboard_missed_calls_show_count_and_newest_three_callers()
    {
        using var t = new TestDb();
        var me = t.AddUser("MC_ME"); me.TimeZoneId = "UTC";
        var now = DateTime.UtcNow;
        for (var i = 0; i < 4; i++)
        {
            var caller = t.AddUser($"MC_C{i}"); caller.Name = $"Caller {i}";
            var call = new CallRoom { Id = Guid.NewGuid(), CreatorId = caller.Id, Kind = "voice", Status = "ended",
                StartedAt = now.AddMinutes(-10 * (i + 1)), CreatedAt = now, UpdatedAt = now };
            t.Db.CallRooms.Add(call);
            t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = caller.Id, Status = "left", JoinedAt = now });
            t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = me.Id, Status = "missed", JoinedAt = now });
            t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = call.Id, PerformerId = me.Id, Direction = "incoming",
                Result = "missed", StartedAt = call.StartedAt, EndedAt = call.StartedAt });
        }
        await t.Db.SaveChangesAsync();

        var dto = (await new IPop.Infrastructure.Dashboard.DashboardService(t.Verify(), permissions: new FeedPermissions()).GetAsync(me.Id))!;

        Assert.Equal(4, dto.Kpis.MissedCalls);
        Assert.Equal(["Missed call from Caller 0", "Missed call from Caller 1", "Missed call from Caller 2"],
            dto.Attention.Where(a => a.Kind == "missed-call").Select(a => a.Title));
    }

    [Fact]
    public async Task Dashboard_missed_call_rows_are_bounded_in_sql_not_materialized_whole()
    {
        using var t = new TestDb();
        var me = t.AddUser("MB_ME"); me.TimeZoneId = "UTC";
        var caller = t.AddUser("MB_CALLER"); caller.Name = "Budi";
        var now = DateTime.UtcNow;
        var call = new CallRoom { Id = Guid.NewGuid(), CreatorId = caller.Id, Kind = "voice", Status = "ended",
            StartedAt = now, CreatedAt = now, UpdatedAt = now };
        t.Db.CallRooms.Add(call);
        t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = caller.Id, Status = "left", JoinedAt = now });
        for (var i = 0; i < 120; i++)
            t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = call.Id, PerformerId = me.Id,
                Direction = "incoming", Result = "missed", StartedAt = now.AddMinutes(-i), EndedAt = now.AddMinutes(-i) });
        await t.Db.SaveChangesAsync();

        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>(t.Options)
            .AddInterceptors(counter).Options;
        IPop.Application.Dashboard.DashboardDto dto;
        await using (var db = new IPop.Infrastructure.Persistence.IPopDbContext(options))
            dto = (await new IPop.Infrastructure.Dashboard.DashboardService(db, permissions: new FeedPermissions()).GetAsync(me.Id))!;

        // The count is still exact and the card still shows the three newest, but the rows must be limited by SQL,
        // not read into memory and then trimmed: a busy account can accumulate hundreds of missed calls in two days.
        Assert.Equal(120, dto.Kpis.MissedCalls);
        Assert.Equal(3, dto.Attention.Count(a => a.Kind == "missed-call"));   // newest three calls, each listed once
        var missedReads = counter.Texts.Where(q => q.Contains("FROM \"CallHistories\"")).ToList();
        Assert.NotEmpty(missedReads);
        // SQLite writes COUNT(*), Postgres count(*).
        Assert.All(missedReads, q => Assert.True(q.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase) || q.Contains("LIMIT"),
            "Unbounded CallHistories read:\n" + q));
    }

    [Fact]
    public async Task Dashboard_reads_each_shared_fact_once_and_reuses_system_status()
    {
        using var t = new TestDb();
        var me = t.AddAdmin("QC_ME"); // admins also read the shared system status
        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>(t.Options)
            .AddInterceptors(counter).Options;
        var cache = new IPop.Infrastructure.Dashboard.DashboardSharedCache();

        await using (var db = new IPop.Infrastructure.Persistence.IPopDbContext(options))
            Assert.NotNull(await new IPop.Infrastructure.Dashboard.DashboardService(db, permissions: new FeedPermissions(), shared: cache).GetAsync(me.Id));
        var first = counter.Texts.ToList();
        counter.Texts.Clear();
        await using (var db = new IPop.Infrastructure.Persistence.IPopDbContext(options))
            Assert.NotNull(await new IPop.Infrastructure.Dashboard.DashboardService(db, permissions: new FeedPermissions(), shared: cache).GetAsync(me.Id));

        // Roles, department and project memberships used to be read twice per Dashboard (once more by the calendar's news part).
        Assert.Single(first, q => q.Contains("\"UserRoles\"") && q.Contains("\"Name\"") && !q.Contains("EXISTS"));
        // The standalone membership read; the projects/milestones queries also name the table in subqueries.
        // Compared without identifier quotes: Postgres leaves the alias bare, SQLite quotes it.
        Assert.Single(first.Select(q => q.Replace("\"", "").Replace("\r\n", "\n")),
            q => q.TrimStart().StartsWith("SELECT p.ProjectId") && q.Contains("FROM ProjectMembers AS p\nWHERE"));
        Assert.Single(first, q => q.Contains("FROM \"MailRecipients\""));
        Assert.Contains(first, q => q.Contains("\"EmailOutbox\""));
        Assert.DoesNotContain(counter.Texts, q => q.Contains("\"EmailOutbox\"") || q.Contains("\"HrisSyncRuns\""));
        // Permission checks are stubbed here (production caches them). The Notes calendar feed adds one
        // bounded NoteTodoDues read to the previous 37-query budget. Keep it a single query, not one per note.
        Assert.Single(first, q => q.Contains("FROM \"NoteTodoDues\""));
        // Tickets waiting for my confirmation ("Needs your attention"): one capped read.
        Assert.Single(first, q => q.Contains("FROM \"Tickets\"") && q.Contains("\"ResolvedAt\"") && q.Contains("LIMIT"));
        // The message lists every read so an unexpected extra query is easy to spot.
        Assert.True(first.Count <= 39, $"{first.Count} commands:\n" + string.Join("\n", first.Select(q => q.Replace("\n", " ")[..Math.Min(100, q.Replace("\n", " ").Length)])));
    }

    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
