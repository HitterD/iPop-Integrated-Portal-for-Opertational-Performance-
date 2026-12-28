using IPop.Api.Endpoints;
using IPop.Api.MeetingRooms;
using IPop.Application.Auth;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Security audit S3 (BIGIS 479): someone taken off a room meeting stays out, right passcode or not, until they are invited
/// again; their notifications about it go; the passcode and everyone else's access stay.
public class MeetingRemovedAttendeeTests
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

    private static NotificationGatewayService Gateway(IPopDbContext db) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue());

    private sealed class World : IDisposable
    {
        public TestDb T { get; } = new();
        public FakeRoomAdmin LiveKit { get; } = new();
        public RoomPasswordLimiter Limiter { get; } = new();
        public User Org { get; }
        public User Andi { get; }
        public User Budi { get; }
        public Meeting M { get; }
        private readonly RoomOccupancyTracker occupancy = new(DateTime.MinValue, TimeSpan.MaxValue);

        public World(string location = "SJA Hall · Kalosi", DateTime? start = null)
        {
            (Org, Andi, Budi) = (T.AddUser("O1"), T.AddUser("A1"), T.AddUser("B1"));
            SafeBookingTime.BookFromMidday(T, Org.Id);
            M = Book(location, start ?? DateTime.UtcNow.AddMinutes(-5), Andi.Id, Budi.Id);
        }

        /// A booking row as the meeting form writes it.
        public Meeting Book(string location, DateTime start, params Guid[] people)
        {
            using var db = T.Verify();
            var m = new Meeting
            {
                Id = Guid.NewGuid(), Title = "Evaluation", StartAt = start, EndAt = start.AddMinutes(60), Location = location,
                Kind = HallBooking.RoomKey(location) is null ? MeetingKind.InPerson : MeetingKind.Room, OrganizerId = Org.Id,
                Status = MeetingStatus.Active, CreatedAt = DateTime.UtcNow.AddDays(-1),
            };
            MeetingEndpoints.SyncRoomPassword(m);
            foreach (var p in people) m.Attendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), UserId = p, RsvpStatus = "accept" });
            db.Meetings.Add(m);
            db.SaveChanges();
            return m;
        }

        public MeetingRoomService Rooms(IPopDbContext db) => new(db, LiveKit, new FakeTokens(), new DbSettings(db), Limiter, new RoomMeetingCreator(db), occupancy);
        public MeetingLinkService Links(IPopDbContext db) => new(db, Rooms(db), LiveKit, Limiter, occupancy);

        public async Task<string?> JoinAsync(User u, string? passcode)
        {
            using var db = T.Verify();
            return (await Rooms(db).JoinAsync(u.Id, "kalosi", passcode, default)).Error;
        }

        /// The organizer saves the meeting form with exactly these people.
        public async Task InviteOnlyAsync(params User[] people)
        {
            using var db = T.Verify();
            var m = db.Meetings.AsNoTracking().Single(x => x.Id == M.Id);
            var req = new MeetingEndpoints.UpdateMeetingRequest(m.Title, m.StartAt, m.EndAt, m.Location, null, null, people.Select(p => p.Id.ToString()).ToList(), null);
            Assert.Equal(MeetingEndpoints.UpdateResult.Applied, (await MeetingEndpoints.ApplyUpdateAsync(db, m.Id, Org.Id, req, default)).Result);
        }

        public List<string> Inbox(User u)
        {
            using var db = T.Verify();
            return db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == u.Id).Select(d => d.Request.Title).OrderBy(x => x).ToList();
        }

        public void Dispose() => T.Dispose();
    }

    // ---------------------------------------------------------------- getting in

    [Fact]
    public async Task Removed_person_is_refused_with_the_right_passcode_until_invited_again()
    {
        using var w = new World();
        await w.InviteOnlyAsync(w.Budi);

        Assert.Equal("not_invited", await w.JoinAsync(w.Andi, w.M.RoomPassword));
        Assert.Equal("not_invited", await w.JoinAsync(w.Andi, null));

        await w.InviteOnlyAsync(w.Budi, w.Andi);
        Assert.Null(await w.JoinAsync(w.Andi, null));
    }

    [Fact]
    public async Task Removing_someone_keeps_the_passcode_and_everyone_elses_way_in()
    {
        using var w = new World();
        var guest = w.T.AddUser("G1");
        await w.InviteOnlyAsync(w.Budi);

        using var db = w.T.Verify();
        var m = db.Meetings.Single(x => x.Id == w.M.Id);
        Assert.Equal((w.M.RoomPassword, w.M.MeetingCode), (m.RoomPassword, m.MeetingCode));
        Assert.Null(await w.JoinAsync(w.Budi, null));
        Assert.Null(await w.JoinAsync(guest, w.M.RoomPassword));   // never on the list: the passcode still admits a guest
    }

    [Fact]
    public async Task Link_and_Meeting_ID_refuse_a_removed_person_and_tell_nothing_about_the_meeting()
    {
        using var w = new World();
        await w.InviteOnlyAsync(w.Budi);
        using var db = w.T.Verify();

        var open = await w.Links(db).OpenAsync(w.Andi.Id, w.M.MeetingCode, w.M.RoomPassword, default);
        Assert.Equal(("not_invited", null), (open.Error, open.Link));
        var (check, join) = await w.Links(db).JoinAsync(w.Andi.Id, w.M.MeetingCode, w.M.RoomPassword, default);
        Assert.Equal("not_invited", check.Error);
        Assert.Null(join);
        Assert.Null((await w.Links(db).OpenAsync(w.Budi.Id, w.M.MeetingCode, w.M.RoomPassword, default)).Error);

        await w.InviteOnlyAsync(w.Budi, w.Andi);
        Assert.Null((await w.Links(db).OpenAsync(w.Andi.Id, w.M.MeetingCode, w.M.RoomPassword, default)).Error);
    }

    [Fact]
    public async Task Someone_admitted_with_the_passcode_before_loses_that_when_removed()
    {
        using var w = new World();
        await w.InviteOnlyAsync(w.Budi);
        using (var db = w.T.Verify())   // also a guest row that a join at the same moment still wrote
        {
            db.MeetingRoomGuests.Add(new MeetingRoomGuest { MeetingId = w.M.Id, UserId = w.Andi.Id, AdmittedAt = DateTime.UtcNow });
            db.SaveChanges();
        }
        Assert.Equal("not_invited", await w.JoinAsync(w.Andi, null));

        // The role is what chat, recordings, the room card and the eviction worker ask.
        using var v = w.T.Verify();
        var booking = new Booking(w.M.Id, w.M.Title, w.M.StartAt, w.M.EndAt, w.Org.Id, w.M.RoomPassword);
        Assert.False(RoomAccess.MayEnter(await RoomAccess.RoleAsync(v, booking, w.Andi.Id, default)));

        await w.InviteOnlyAsync(w.Budi, w.Andi);
        await w.InviteOnlyAsync(w.Budi);
        using var after = w.T.Verify();
        Assert.False(after.MeetingRoomGuests.Any(g => g.UserId == w.Andi.Id));
    }

    [Fact]
    public async Task The_scheduled_meeting_token_is_refused_too()
    {
        using var w = new World();
        await w.InviteOnlyAsync(w.Budi);
        using var db = w.T.Verify();
        Assert.Equal("not_invited", (await MeetingEndpoints.ResolveJoinAsync(db, new FakeTokens(), MeetingEndpoints.RoomNameFor(w.M.Id), w.Andi.Id, default)).Code);
    }

    [Fact]
    public async Task Editing_a_whole_series_blocks_the_removed_person_on_every_date()
    {
        using var t = new TestDb();
        var (org, andi, budi) = (t.AddUser("O1"), t.AddUser("A1"), t.AddUser("B1"));
        var at = SafeBookingTime.Start;
        CalendarEndpoints.SaveEventRequest Form(string? repeat, params User[] people) => new("Evaluation", at, at.AddHours(1), Location: "SJA Hall · Kalosi",
            Recurrence: repeat, AttendeeIds: people.Select(p => p.Id).ToList());
        var (r, first, _) = await CalendarEndpoints.CreateSeriesAsync(t.Db, org.Id, Form("D;C:3", andi, budi), default);
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, r);
        using var db = t.Verify();
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, (await CalendarEndpoints.UpdateSeriesAsync(db, first!.Id, org.Id, Form(null, budi), "all", default)).Item1);

        using var v = t.Verify();
        var meetings = v.Meetings.AsNoTracking().ToList();
        Assert.Equal(3, meetings.Count);
        var (limiter, lk, occ) = (new RoomPasswordLimiter(), new FakeRoomAdmin(), new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue));
        var links = new MeetingLinkService(v, new MeetingRoomService(v, lk, new FakeTokens(), new DbSettings(v), limiter, new RoomMeetingCreator(v), occ), lk, limiter, occ);
        foreach (var m in meetings)
        {
            Assert.Equal("not_invited", (await links.OpenAsync(andi.Id, m.MeetingCode, m.RoomPassword, default)).Error);
            Assert.Null((await links.OpenAsync(budi.Id, m.MeetingCode, m.RoomPassword, default)).Error);
        }
    }

    // ---------------------------------------------------------------- notifications

    [Fact]
    public async Task Removing_someone_clears_their_notifications_of_that_meeting_only()
    {
        using var w = new World(start: SafeBookingTime.Start);
        var other = w.Book("SJA Hall · Toraja", SafeBookingTime.Start, w.Andi.Id, w.Budi.Id);
        Guid ev;
        using (var db = w.T.Verify())
        {
            var row = new CalendarEvent { Id = Guid.NewGuid(), Title = "Evaluation", OwnerId = w.Org.Id, MeetingId = w.M.Id, StartAt = w.M.StartAt, EndAt = w.M.EndAt, Type = "rapat", CreatedAt = DateTime.UtcNow };
            db.CalendarEvents.Add(row);
            db.SaveChanges();
            ev = row.Id;
            Task Tell(string type, string title, string url) => MeetingEndpoints.PublishBestEffortAsync(Gateway(db), null, type, title, "Passcode: 123 456", [w.Andi.Id, w.Budi.Id], "normal", url);
            await Tell("meeting.invited", "calls invite", $"/calls?tab=scheduled&meeting={w.M.Id}");
            await Tell("meeting.invited", "calendar invite", $"/calendar?event={ev}&date=2026-12-23");
            await Tell("meeting.updated", "new passcode", $"/calls?tab=scheduled&meeting={w.M.Id}");
            await Tell("meeting.invited", "other meeting", $"/calls?tab=scheduled&meeting={other.Id}");
            await Tell("calendar.share.ask", "not a meeting", "/calendar");
        }
        Assert.Equal(5, w.Inbox(w.Andi).Count);

        await w.InviteOnlyAsync(w.Budi);

        Assert.Equal(["not a meeting", "other meeting"], w.Inbox(w.Andi));
        Assert.Equal(5, w.Inbox(w.Budi).Count);
    }

    [Fact]
    public async Task A_reminder_with_the_passcode_goes_too_but_not_one_of_another_meeting_in_the_same_room()
    {
        using var w = new World(start: DateTime.UtcNow.AddMinutes(20));
        var later = w.Book("SJA Hall · Kalosi", w.M.EndAt.AddMinutes(30), w.Andi.Id);
        using (var db = w.T.Verify())
        {
            foreach (var m in new[] { w.M, later })
                db.MeetingReminders.Add(new MeetingReminder { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = w.Andi.Id, SendAt = DateTime.UtcNow.AddMinutes(-1) });
            db.SaveChanges();
            Assert.Equal(2, await MeetingReminderWorker.ProcessDueRemindersAsync(db, Gateway(db), default));
        }

        await w.InviteOnlyAsync(w.Budi);

        using var v = w.T.Verify();
        var left = Assert.Single(v.NotificationDeliveries.AsNoTracking().Include(d => d.Request).Where(d => d.UserId == w.Andi.Id).ToList());
        Assert.Contains(RoomPasswords.Format(later.RoomPassword!), left.Request.Body);
    }

    [Fact]
    public async Task A_meeting_outside_the_rooms_loses_only_the_notifications()
    {
        using var w = new World(location: "Lantai 3", start: SafeBookingTime.Start);
        using (var db = w.T.Verify())
            await MeetingEndpoints.PublishBestEffortAsync(Gateway(db), null, "meeting.invited", "invite", "x", [w.Andi.Id, w.Budi.Id], "normal", $"/calls?tab=scheduled&meeting={w.M.Id}");
        await w.InviteOnlyAsync(w.Budi);
        Assert.Empty(w.Inbox(w.Andi));
        Assert.Single(w.Inbox(w.Budi));
        using var v = w.T.Verify();
        Assert.False(v.MeetingRemovedAttendees.Any());   // no passcode, so nothing to block
    }

    private sealed class Rt : IRealtime
    {
        public List<string> Told { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        {
            if (evt == RealtimeEvents.NotificationsChanged) Told.AddRange(niks);
            return Task.CompletedTask;
        }
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Only_the_removed_persons_open_notification_list_is_refreshed()
    {
        using var w = new World();
        await w.InviteOnlyAsync(w.Budi);
        var rt = new Rt();
        using var db = w.T.Verify();
        await MeetingRemovals.RefreshInboxesAsync(db, rt, [w.Org.Id, w.Andi.Id, w.Budi.Id], default);
        Assert.Equal(["A1"], rt.Told);
    }
}
