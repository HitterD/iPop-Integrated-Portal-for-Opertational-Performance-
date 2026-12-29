using IPop.Api.Endpoints;
using IPop.Api.MeetingRooms;
using IPop.Application.Auth;
using IPop.Application.Calendar;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Rbac;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Dashboard;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using IPop.Infrastructure.Search.Providers;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Owner rule 2026-12-29: whoever leaves a chat group, or is removed from it, loses the group's coming events (one that is running
/// counts as coming) and keeps the past ones. Only people who were in the event because of the group: a direct invitation and
/// the organizer stay. Back in the group = the coming events are back.
public class CalendarLeftMemberFutureTests
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Everything : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private static NotificationGatewayService Gateway(IPopDbContext db) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue());

    /// Owner made the group; Member and Other are in it.
    private sealed class World : IDisposable
    {
        public TestDb T { get; } = new();
        public User Owner { get; }
        public User Member { get; }
        public User Other { get; }
        public ChatRoom Room { get; }
        public static DateTime Now => DateTime.UtcNow;

        public World()
        {
            (Owner, Member, Other) = (T.AddUser("LF-OWNER"), T.AddUser("LF-MEMBER"), T.AddUser("LF-OTHER"));
            Room = T.AddRoom("group", "Finance");
            T.AddMember(Room.Id, Owner.Id, "owner"); T.AddMember(Room.Id, Member.Id); T.AddMember(Room.Id, Other.Id);
        }

        public async Task<CalendarEvent> EventAsync(DateTime start, double hours = 1, string title = "Budget review", string? place = null,
            string? repeat = null, int? reminder = null, bool allDay = false, User? by = null, params User[] invited)
        {
            var (result, ev, _) = await CreateSeriesAsync(T.Verify(), (by ?? Owner).Id, new SaveEventRequest(title, start, start.AddHours(hours), allDay,
                Location: place, ReminderMinutes: reminder, RoomId: Room.Id, Recurrence: repeat, AttendeeIds: invited.Select(u => u.Id).ToList()), default);
            Assert.Equal(SaveResult.Ok, result);
            return ev!;
        }

        public async Task GoneAsync(bool removed = false, User? who = null)
        {
            var chat = T.NewChatService();
            var id = (who ?? Member).Id;
            var done = removed ? await chat.RemoveMemberAsync(Owner.Id, Room.Id, id, default) : await chat.LeaveGroupAsync(id, Room.Id, default);
            Assert.True(done.Success, done.Error);
        }

        public async Task BackAsync() =>
            Assert.True((await T.NewChatService().AddMemberAsync(Owner.Id, Room.Id, Member.Id, default)).Success);

        public async Task<bool> SeesAsync(User who, CalendarEvent ev) => await LoadDetailAsync(T.Verify(), ev.Id, who.Id, default) is not null;

        /// Every way the calendar shows an event to a person: name of the path → does it show this one.
        public async Task<Dictionary<string, bool>> PathsAsync(User who, CalendarEvent ev)
        {
            var db = T.Verify();
            var mid = ev.MeetingId!.Value;
            var (from, to) = (ev.StartAt.AddDays(-1), ev.EndAt.AddDays(1));
            var feed = await CalendarFeedService.BuildAsync(db, who.Id, from, to, CalendarFeedAccess.All, default);
            var search = await new CalendarSearchProvider(db).SearchAsync(new SearchQuery(who.Id, "budget", 1, 50), default);
            var paths = new Dictionary<string, bool>
            {
                ["feed"] = feed.Any(i => i.MeetingId == mid),
                ["detail"] = await SeesAsync(who, ev),
                ["search"] = search.Items.Any(),
                ["join"] = (await MeetingEndpoints.ResolveJoinAsync(db, null, MeetingEndpoints.RoomNameFor(mid), who.Id, default)).Code is null,
                ["meeting"] = await MeetingEndpoints.RsvpDtoAsync(db, mid, who.Id, null, default) is not null,
                ["answer"] = await db.MeetingAttendees.AnyAsync(a => a.MeetingId == mid && a.UserId == who.Id),
            };
            if (ev.EndAt > Now)
            {
                paths["ics"] = (await CalendarIcsWriter.LoadAsync(db, who.Id, Now, default)).Any(i => i.Uid == "meeting-" + mid);
                paths["upcoming"] = (await MeetingEndpoints.LoadUpcomingAsync(db, who.Id, Now, default)).Any(m => m.Id == mid);
                paths["dashboard next meeting"] = (await new DashboardService(db, permissions: new Everything()).GetAsync(who.Id))!.Kpis.NextMeetingId == mid;
            }
            return paths;
        }

        public void Dispose() => T.Dispose();
    }

    private static void All(bool expected, Dictionary<string, bool> paths) =>
        Assert.True(paths.Values.All(v => v == expected), $"expected {expected} everywhere, got: " + string.Join(", ", paths.Select(p => $"{p.Key}={p.Value}")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_coming_group_event_is_gone_on_every_path_after_they_are_out_and_is_back_when_they_are(bool removed)
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2));
        All(true, await w.PathsAsync(w.Member, ev));

        await w.GoneAsync(removed);
        All(false, await w.PathsAsync(w.Member, ev));
        All(true, await w.PathsAsync(w.Other, ev));   // nobody else notices
        All(true, await w.PathsAsync(w.Owner, ev));

        await w.BackAsync();
        All(true, await w.PathsAsync(w.Member, ev));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_past_group_event_stays_visible(bool removed)
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(-3));
        await w.GoneAsync(removed);
        All(true, await w.PathsAsync(w.Member, ev));
    }

    [Fact]
    public async Task A_running_event_counts_as_coming_and_one_that_just_ended_as_past()
    {
        using var w = new World();
        var running = await w.EventAsync(World.Now.AddMinutes(-30));
        var ended = await w.EventAsync(World.Now.AddMinutes(-61));
        await w.GoneAsync();
        Assert.False(await w.SeesAsync(w.Member, running));
        Assert.True(await w.SeesAsync(w.Member, ended));
    }

    [Fact]
    public async Task A_series_keeps_its_past_dates_and_loses_the_coming_ones()
    {
        using var w = new World();
        var first = await w.EventAsync(World.Now.AddDays(-2).AddHours(-3), repeat: "D;C:6");
        await w.GoneAsync();
        var dates = await w.T.Verify().CalendarEvents.AsNoTracking().Where(e => e.SeriesId == first.SeriesId).OrderBy(e => e.StartAt).ToListAsync();
        Assert.Equal(6, dates.Count);
        foreach (var d in dates) Assert.Equal(d.EndAt <= World.Now, await w.SeesAsync(w.Member, d));
        await w.BackAsync();
        foreach (var d in dates) Assert.True(await w.SeesAsync(w.Member, d));
    }

    /// All-day dates are stored as UTC midnights but mean office days: yesterday's is over even while its UTC end is not.
    [Fact]
    public async Task An_all_day_event_is_past_when_its_office_day_is()
    {
        using var w = new World();
        var today = DateTime.SpecifyKind(World.Now.AddHours(7).Date, DateTimeKind.Utc);
        var yesterday = await w.EventAsync(today.AddDays(-1), 24, allDay: true);
        var now = await w.EventAsync(today, 24, allDay: true);
        await w.GoneAsync();
        Assert.True(await w.SeesAsync(w.Member, yesterday));
        Assert.False(await w.SeesAsync(w.Member, now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_direct_invitation_stays_even_when_the_person_was_also_in_the_group(bool removed)
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2), reminder: 30, invited: w.Member);
        await w.GoneAsync(removed);
        All(true, await w.PathsAsync(w.Member, ev));
        Assert.True(await w.T.Verify().MeetingReminders.AnyAsync(r => r.UserId == w.Member.Id && r.SentAt == null));
    }

    [Fact]
    public async Task The_organizer_keeps_their_event_after_leaving_the_group()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2), by: w.Member);
        await w.GoneAsync();
        All(true, await w.PathsAsync(w.Member, ev));
    }

    [Fact]
    public async Task Someone_the_organizer_took_off_does_not_come_back_with_the_group()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2));
        var (r, _, _) = await MeetingEndpoints.ApplyUpdateAsync(w.T.Verify(), ev.MeetingId!.Value, w.Owner.Id,
            new MeetingEndpoints.UpdateMeetingRequest(ev.Title, ev.StartAt, ev.EndAt, null, null, null, [w.Other.Id.ToString()], null), default);
        Assert.Equal(MeetingEndpoints.UpdateResult.Applied, r);
        await w.GoneAsync();
        await w.BackAsync();
        Assert.False(await w.SeesAsync(w.Member, ev));
    }

    [Fact]
    public async Task The_answer_is_kept_when_they_come_back_unless_the_time_changed()
    {
        using var w = new World();
        var same = await w.EventAsync(World.Now.AddDays(2));
        var moved = await w.EventAsync(World.Now.AddDays(4));
        foreach (var ev in new[] { same, moved })
            await MeetingEndpoints.ApplyRsvpAsync(w.T.Verify(), ev.MeetingId!.Value, w.Member.Id, "maybe", "late", default);
        await w.GoneAsync();
        await UpdateEventAsync(w.T.Verify(), moved.Id, w.Owner.Id, new SaveEventRequest(moved.Title, moved.StartAt.AddHours(2), moved.EndAt.AddHours(2), RoomId: w.Room.Id), default);
        Assert.False(await w.SeesAsync(w.Member, moved));   // an edit does not bring them back
        await w.BackAsync();
        var rows = await w.T.Verify().MeetingAttendees.AsNoTracking().Where(a => a.UserId == w.Member.Id).ToDictionaryAsync(a => a.MeetingId);
        Assert.Equal(("maybe", "late"), (rows[same.MeetingId!.Value].RsvpStatus, rows[same.MeetingId.Value].Note));
        Assert.Equal("pending", rows[moved.MeetingId!.Value].RsvpStatus);
    }

    /// A past event moved to a coming date is a coming event: the people who left meanwhile do not get it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the Calls form sends the whole list back, with the person who left still on it
    public async Task A_past_event_moved_ahead_is_not_shown_to_someone_who_left(bool fullList)
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(-2), reminder: 30);
        await w.GoneAsync();
        Assert.True(await w.SeesAsync(w.Member, ev));
        var at = World.Now.AddDays(3);
        if (fullList)
            Assert.Equal(MeetingEndpoints.UpdateResult.Applied, (await MeetingEndpoints.ApplyUpdateAsync(w.T.Verify(), ev.MeetingId!.Value, w.Owner.Id,
                new MeetingEndpoints.UpdateMeetingRequest(ev.Title, at, at.AddHours(1), null, null, null, [w.Member.Id.ToString(), w.Other.Id.ToString()], 30), default)).Result);
        else
            Assert.Equal(SaveResult.Ok, (await UpdateEventAsync(w.T.Verify(), ev.Id, w.Owner.Id,
                new SaveEventRequest(ev.Title, at, at.AddHours(1), ReminderMinutes: 30, RoomId: w.Room.Id), default)).Item1);
        Assert.False(await w.SeesAsync(w.Member, ev));
        Assert.False(await w.T.Verify().MeetingReminders.AnyAsync(x => x.UserId == w.Member.Id && x.SentAt == null));
        Assert.True(await w.SeesAsync(w.Other, ev));
    }

    /// Invited directly while they were out: theirs from then on, and if the organizer takes them off the group cannot bring them back.
    [Fact]
    public async Task A_direct_invitation_replaces_the_place_they_had_through_the_group()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2));
        async Task PeopleAsync(params User[] people) => Assert.Equal(MeetingEndpoints.UpdateResult.Applied, (await MeetingEndpoints.ApplyUpdateAsync(w.T.Verify(),
            ev.MeetingId!.Value, w.Owner.Id, new MeetingEndpoints.UpdateMeetingRequest(ev.Title, ev.StartAt, ev.EndAt, null, null, null,
                people.Select(p => p.Id.ToString()).ToList(), null), default)).Result);
        await w.GoneAsync();
        await PeopleAsync(w.Other, w.Member);
        Assert.True(await w.SeesAsync(w.Member, ev));
        await w.BackAsync();
        await w.GoneAsync();
        Assert.True(await w.SeesAsync(w.Member, ev));
        await PeopleAsync(w.Other);
        await w.BackAsync();
        Assert.False(await w.SeesAsync(w.Member, ev));
    }

    /// Events from before the column do not say how people got in: nothing is guessed, they stay as they were.
    [Fact]
    public async Task Events_from_before_the_rule_are_left_alone()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2));
        await w.T.Verify().MeetingAttendees.ExecuteUpdateAsync(s => s.SetProperty(a => a.FromGroup, (bool?)null));
        await w.GoneAsync();
        Assert.True(await w.SeesAsync(w.Member, ev));
    }

    [Fact]
    public async Task The_meeting_form_follows_the_same_rule()
    {
        using var w = new World();
        var at = World.Now.AddDays(2);
        var (r, id, _) = await MeetingEndpoints.ApplyCreateAsync(w.T.Verify(), w.Owner.Id, new MeetingEndpoints.CreateMeetingRequest("Budget review", at, at.AddHours(1),
            null, null, null, [w.Other.Id], null, 30, w.Room.Id), default);
        Assert.Equal(MeetingEndpoints.CreateResult.Created, r);
        await w.GoneAsync();
        await w.GoneAsync(who: w.Other);
        Assert.Equal(new[] { w.Owner.Id, w.Other.Id }.Order(), (await w.T.Verify().MeetingAttendees.Where(a => a.MeetingId == id).Select(a => a.UserId).ToListAsync()).Order());
    }

    /// The project's own chat group: people leave it with the project, not through Chat.
    [Fact]
    public async Task Leaving_a_project_is_leaving_its_group()
    {
        using var w = new World();
        var made = await new ProjectService(w.T.Verify()).CreateProjectAsync(w.Owner.Id, new CreateProjectRequest("Plant 2", null, World.Now.Year, w.Owner.Id, null, null, null, null), default);
        Assert.True(made.Success, made.Error);
        var project = made.Project!.Id;
        async Task AddAsync() => Assert.True((await new ProjectService(w.T.Verify()).AddMemberAsync(w.Owner.Id, project, new AddProjectMemberRequest(w.Member.Id, "member"), default)).Success);
        await AddAsync();
        var room = await w.T.Verify().ProjectRooms.Where(p => p.ProjectId == project).Select(p => p.RoomId).SingleAsync();
        var at = World.Now.AddDays(2);
        var (_, ev, _) = await CreateEventAsync(w.T.Verify(), w.Owner.Id, new SaveEventRequest("Budget review", at, at.AddHours(1), RoomId: room), default);
        Assert.True(await w.SeesAsync(w.Member, ev!));
        Assert.True((await new ProjectService(w.T.Verify()).RemoveMemberAsync(w.Owner.Id, project, w.Member.Id, default)).Success);
        Assert.False(await w.SeesAsync(w.Member, ev!));
        await AddAsync();
        Assert.True(await w.SeesAsync(w.Member, ev!));
    }

    /// The leave was saved between "who is in the group" and the save of the series, so it could not see the new events: the
    /// maker's second look takes them away.
    [Fact]
    public async Task Someone_who_leaves_while_a_series_is_being_saved_does_not_keep_it()
    {
        using var w = new World();
        var first = await w.EventAsync(World.Now.AddDays(1), repeat: "D;C:3");
        await w.T.Verify().ChatRoomMembers.Where(m => m.UserId == w.Member.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.LeftAt, World.Now));
        Assert.Equal([w.Member.Id], await GroupEventAccess.RecheckCreatedAsync(w.T.Verify(), first.MeetingId, default));
        Assert.False(await w.T.Verify().MeetingAttendees.AnyAsync(a => a.UserId == w.Member.Id));
        Assert.Equal(3, await w.T.Verify().MeetingAttendees.CountAsync(a => a.UserId == w.Other.Id));
        Assert.Empty(await GroupEventAccess.RecheckCreatedAsync(w.T.Verify(), first.MeetingId, default));
    }

    // ---------------------------------------------------------------- reminders and notifications

    [Fact]
    public async Task Reminders_and_notifications_go_with_the_event_and_the_reminder_is_back_with_it()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddDays(2), reminder: 30);
        var assistant = w.T.AddUser("LF-ASSISTANT");
        w.T.Db.CalendarDelegates.Add(new CalendarDelegate { Id = Guid.NewGuid(), OwnerId = w.Member.Id, DelegateId = assistant.Id, Level = DelegateLevel.Full, CreatedAt = World.Now, UpdatedAt = World.Now });
        await w.T.Db.SaveChangesAsync();
        using (var db = w.T.Verify())
            await NotifyInvitedAsync(db, Gateway(db), ev, w.Owner.Id, [w.Member.Id, w.Other.Id], null, default);
        Task<int> Copies(User u) => w.T.Verify().NotificationDeliveries.CountAsync(d => d.UserId == u.Id);
        Task<int> Reminders(User u) => w.T.Verify().MeetingReminders.CountAsync(r => r.UserId == u.Id && r.SentAt == null);
        Assert.Equal((1, 1), (await Copies(w.Member), await Reminders(w.Member)));
        Assert.Equal(1, await Copies(assistant));

        await w.GoneAsync();
        Assert.Equal((0, 0), (await Copies(w.Member), await Reminders(w.Member)));
        Assert.Equal(0, await Copies(assistant));
        Assert.Equal((1, 1), (await Copies(w.Other), await Reminders(w.Other)));

        await w.BackAsync();
        Assert.Equal(1, await Reminders(w.Member));
    }

    /// The reminder worker asked for a membership of the group from everyone, also from people invited directly.
    [Fact]
    public async Task A_directly_invited_person_and_the_organizer_still_get_their_reminder_outside_the_group()
    {
        using var w = new World();
        var ev = await w.EventAsync(World.Now.AddHours(1), reminder: 30, by: w.Other, invited: w.Member);
        await w.GoneAsync();
        await w.GoneAsync(who: w.Other);
        await w.T.Verify().MeetingReminders.ExecuteUpdateAsync(s => s.SetProperty(r => r.SendAt, World.Now.AddMinutes(-1)));
        using var db = w.T.Verify();
        await MeetingReminderWorker.ProcessDueRemindersAsync(db, Gateway(db), default);
        var got = await w.T.Verify().NotificationDeliveries.Where(d => d.Request.EventType == "meeting.reminder").Select(d => d.UserId).ToListAsync();
        Assert.Equal(new[] { w.Owner.Id, w.Member.Id, w.Other.Id }.Order(), got.Order());
        Assert.Equal(ev.MeetingId, await db.Meetings.Select(m => m.Id).SingleAsync());
    }

    // ---------------------------------------------------------------- meeting room: link, passcode, the right to enter

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_room_the_link_and_the_passcode_close_and_open_again_with_the_group(bool removed)
    {
        using var w = new World();
        var ev = await w.EventAsync(SafeBookingTime.Start, place: "SJA Hall · Kalosi");
        var m = await w.T.Verify().Meetings.AsNoTracking().SingleAsync(x => x.Id == ev.MeetingId);
        Assert.NotNull(m.RoomPassword);
        async Task<(string? Link, bool Enter, bool Passcode)> StateAsync(User u)
        {
            var db = w.T.Verify();
            var (limiter, lk, occ) = (new RoomPasswordLimiter(), new FakeRoomAdmin(), new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue));
            var links = new MeetingLinkService(db, new MeetingRoomService(db, lk, new FakeTokens(), new DbSettings(db), limiter, new RoomMeetingCreator(db), occ), lk, limiter, occ);
            var role = await RoomAccess.RoleAsync(db, new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, m.RoomPassword), u.Id, default);
            var shown = (await MeetingEndpoints.LoadUpcomingAsync(db, u.Id, World.Now, default)).Any(x => x.RoomPassword is not null || x.MeetingCode is not null);
            return ((await links.OpenAsync(u.Id, m.MeetingCode, m.RoomPassword, default)).Error, RoomAccess.MayEnter(role), shown);
        }
        // They were let in as a guest once too: that pass must not outlive the invitation.
        w.T.Db.MeetingRoomGuests.Add(new MeetingRoomGuest { MeetingId = m.Id, UserId = w.Member.Id, AdmittedAt = World.Now });
        await w.T.Db.SaveChangesAsync();
        Assert.Equal((null, true, true), await StateAsync(w.Member));

        await w.GoneAsync(removed);
        Assert.Equal(("not_invited", false, false), await StateAsync(w.Member));
        Assert.Equal((null, true, true), await StateAsync(w.Other));
        Assert.Equal(m.RoomPassword, (await w.T.Verify().Meetings.AsNoTracking().SingleAsync(x => x.Id == m.Id)).RoomPassword);

        await w.BackAsync();
        Assert.Equal((null, true, true), await StateAsync(w.Member));
    }
}
