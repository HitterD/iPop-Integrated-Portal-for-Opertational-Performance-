using IPop.Api.Endpoints;
using IPop.Api.MeetingRooms;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Meeting rooms 10, PR A1 (server): every hall booking has its own 9-digit Meeting ID; the link opens it with the
/// 6-digit passcode; the 10-minute window, the lock and the attempt limit are decided on the server.
public class MeetingRoomLinkTests
{
    private sealed record Kit(MeetingLinkService Links, MeetingRoomService Rooms, FakeRoomAdmin LiveKit, RoomPasswordLimiter Limiter);

    private static Kit Make(TestDb t, FakeRoomAdmin? lk = null, RoomOccupancyTracker? occupancy = null)
    {
        lk ??= new FakeRoomAdmin();
        var limiter = new RoomPasswordLimiter();
        occupancy ??= new RoomOccupancyTracker(DateTime.MinValue, TimeSpan.MaxValue);
        var rooms = new MeetingRoomService(t.Db, lk, new FakeTokens(), new DbSettings(t.Db), limiter, new RoomMeetingCreator(t.Db), occupancy);
        return new(new MeetingLinkService(t.Db, rooms, lk, limiter, occupancy), rooms, lk, limiter);
    }

    /// A booking row as the meeting form writes it (passcode + Meeting ID), without the form's same-day rule, so the tests
    /// do not depend on the time of day.
    private static Meeting Book(TestDb t, Guid organizer, DateTime start, int minutes, params Guid[] attendees)
    {
        using var db = t.Verify();
        var m = new Meeting
        {
            Id = Guid.NewGuid(), Title = "Weekly ops sync", StartAt = start, EndAt = start.AddMinutes(minutes), Location = "SJA Hall · Kalosi",
            Kind = MeetingKind.Room, OrganizerId = organizer, Status = MeetingStatus.Active, CreatedAt = DateTime.UtcNow.AddDays(-1),
        };
        MeetingEndpoints.SyncRoomPassword(m);
        foreach (var a in attendees) m.Attendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), UserId = a, RsvpStatus = "accept" });
        db.Meetings.Add(m);
        db.SaveChanges();
        return m;
    }

    private static string Wrong(string pw) => ((int.Parse(pw) + 1) % 1_000_000).ToString("D6");

    private static DateTime Now => DateTime.UtcNow;

    [Fact]
    public void Meeting_IDs_are_9_digits_without_a_leading_zero_and_typed_forms_are_forgiven()
    {
        for (var i = 0; i < 200; i++)
        {
            var c = MeetingCodes.New();
            Assert.Matches("^[1-9][0-9]{8}$", c);
        }
        Assert.Equal("482193706", MeetingCodes.Normalize(" 482 193-706 "));
        Assert.Null(MeetingCodes.Normalize("082193706"));
        Assert.Null(MeetingCodes.Normalize("48219370"));
        Assert.Null(MeetingCodes.Normalize("48219370a"));
        Assert.Equal("482 193 706", MeetingCodes.Format("482193706"));
        Assert.Equal("/calls/j/482193706", MeetingCodes.LinkPath("482193706"));
    }

    [Fact]
    public async Task Every_booking_gets_its_own_Meeting_ID_kept_on_reschedule_and_dropped_off_the_hall()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var start = DateTime.UtcNow.Date.AddDays(2).AddHours(3);
        var a = Book(t, org.Id, start, 60);
        var b = Book(t, org.Id, start.AddHours(2), 60);
        Assert.NotNull(a.MeetingCode);
        Assert.NotEqual(a.MeetingCode, b.MeetingCode);

        var m = t.Db.Meetings.Single(x => x.Id == a.Id);
        var code = m.MeetingCode;
        m.Location = "SJA Hall · Robusta";
        MeetingEndpoints.SyncRoomPassword(m);
        Assert.Equal(code, m.MeetingCode);   // moved to another room: same link
        m.Location = "Lantai 3";
        MeetingEndpoints.SyncRoomPassword(m);
        Assert.Null(m.MeetingCode);
        Assert.Null(m.RoomPassword);
    }

    [Fact]
    public async Task Ready_inside_the_10_minute_window_early_before_it_and_ended_after()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var ready = Book(t, org.Id, Now.AddMinutes(8), 30);
        var r = await kit.Links.OpenAsync(x.Id, ready.MeetingCode, ready.RoomPassword, default);
        Assert.Null(r.Error);
        Assert.Equal(MeetingLinkState.Ready, r.Link!.State);
        Assert.Equal("Kalosi", r.Link.RoomName);

        using var t2 = new TestDb(); var org2 = t2.AddUser("O2"); var y = t2.AddUser("Y1");
        var kit2 = Make(t2);
        var early = Book(t2, org2.Id, Now.AddMinutes(40), 30);
        var e = await kit2.Links.OpenAsync(y.Id, early.MeetingCode, early.RoomPassword, default);
        Assert.Equal(MeetingLinkState.Early, e.Link!.State);
        Assert.Equal(early.StartAt.AddMinutes(-10), e.Link.OpensAt, TimeSpan.FromSeconds(1));
        var (check, join) = await kit2.Links.JoinAsync(y.Id, early.MeetingCode, early.RoomPassword, default);
        Assert.Null(join);
        Assert.Equal(MeetingLinkState.Early, check.Link!.State);

        using var t3 = new TestDb(); var org3 = t3.AddUser("O3"); var z = t3.AddUser("Z1");
        var ended = Book(t3, org3.Id, Now.AddMinutes(-90), 30);
        // Nobody stayed on (an empty LiveKit room): no overrun.
        Assert.Equal(MeetingLinkState.Ended, (await Make(t3, occupancy: new RoomOccupancyTracker()).Links.OpenAsync(z.Id, ended.MeetingCode, ended.RoomPassword, default)).Link!.State);
    }

    [Fact]
    public async Task A_cancelled_booking_says_so()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var m = Book(t, org.Id, Now.AddMinutes(30), 30);
        await t.Verify().Meetings.Where(q => q.Id == m.Id).ExecuteUpdateAsync(s => s.SetProperty(q => q.Status, MeetingStatus.Cancelled));
        Assert.Equal(MeetingLinkState.Cancelled, (await Make(t).Links.OpenAsync(x.Id, m.MeetingCode, m.RoomPassword, default)).Link!.State);
    }

    [Fact]
    public async Task A_wrong_ID_and_a_wrong_passcode_answer_the_same_and_share_one_limit_with_the_room_passcode_sheet()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        var unknown = await kit.Links.OpenAsync(x.Id, m.MeetingCode == "123456789" ? "123456788" : "123456789", m.RoomPassword, default);
        var wrongPw = await kit.Links.OpenAsync(x.Id, m.MeetingCode, Wrong(m.RoomPassword!), default);
        Assert.Equal(("wrong", (MeetingLinkDto?)null), (unknown.Error, unknown.Link));
        Assert.Equal(("wrong", (MeetingLinkDto?)null), (wrongPw.Error, wrongPw.Link));
        Assert.Equal(4, unknown.TriesLeft);
        Assert.Equal(3, wrongPw.TriesLeft);
        // The old room-passcode sheet spends from the same bucket.
        Assert.Equal("wrong_password", (await kit.Rooms.JoinAsync(x.Id, "kalosi", Wrong(m.RoomPassword!), default)).Error);
        Assert.Equal("wrong", (await kit.Links.OpenAsync(x.Id, "not a code", m.RoomPassword, default)).Error);
        var fifth = await kit.Links.OpenAsync(x.Id, m.MeetingCode, Wrong(m.RoomPassword!), default);
        Assert.Equal("too_many_attempts", fifth.Error);
        Assert.InRange(fifth.RetryAfterSeconds, 1, 300);
        // Even the right passcode waits now, by link and by the sheet.
        Assert.Equal("too_many_attempts", (await kit.Links.OpenAsync(x.Id, m.MeetingCode, m.RoomPassword, default)).Error);
        Assert.Equal("too_many_attempts", (await kit.Rooms.JoinAsync(x.Id, "kalosi", m.RoomPassword, default)).Error);
    }

    [Fact]
    public async Task A_right_passcode_costs_no_attempt()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        for (var i = 0; i < 12; i++) Assert.Null((await kit.Links.OpenAsync(x.Id, m.MeetingCode, m.RoomPassword, default)).Error);
        Assert.Equal(RoomPasswordLimiter.MaxAttempts, kit.Limiter.Status(x.Id, RoomPasswordLimiter.AnyMeeting).Left);
    }

    [Fact]
    public async Task After_a_passcode_change_the_old_link_says_it_no_longer_works_and_still_costs_an_attempt()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        var old = m.RoomPassword!;
        var (res, next) = await MeetingEndpoints.ApplyNewRoomPasswordAsync(t.Verify(), m.Id, org.Id, default);
        Assert.Equal(MeetingEndpoints.RoomPasswordResult.Applied, res);
        Assert.NotEqual(old, next);
        var r = await kit.Links.OpenAsync(x.Id, m.MeetingCode, old, default);
        Assert.Null(r.Error);
        Assert.Equal(MeetingLinkState.OldPasscode, r.Link!.State);
        Assert.Empty(r.Link.People);
        Assert.Equal(4, kit.Limiter.Status(x.Id, RoomPasswordLimiter.AnyMeeting).Left);
        var (check, join) = await kit.Links.JoinAsync(x.Id, m.MeetingCode, old, default);
        Assert.Null(join);
        Assert.Equal(MeetingLinkState.OldPasscode, check.Link!.State);
        // The new one works.
        Assert.Equal(MeetingLinkState.Ready, (await kit.Links.OpenAsync(x.Id, m.MeetingCode, next, default)).Link!.State);
    }

    [Fact]
    public async Task Joining_by_link_admits_an_outsider_as_a_guest_of_that_booking()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        var (check, join) = await kit.Links.JoinAsync(x.Id, m.MeetingCode, m.RoomPassword, default);
        Assert.Null(check.Error);
        Assert.Null(join!.Error);
        Assert.Equal(FakeRoomAdmin.Media("kalosi", m.Id), join.Join!.LiveKitRoom);
        Assert.True(t.Verify().MeetingRoomGuests.Any(g => g.MeetingId == m.Id && g.UserId == x.Id));
    }

    [Fact]
    public async Task People_inside_are_listed_by_user_id_and_name_never_a_NIK()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var a = t.AddUser("A1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60, a.Id);
        kit.LiveKit.PutIn(FakeRoomAdmin.Media("kalosi", m.Id), a.Id.ToString(), "EG_recorder");
        var link = (await kit.Links.OpenAsync(x.Id, m.MeetingCode, m.RoomPassword, default)).Link!;
        var p = Assert.Single(link.People);
        Assert.Equal(a.Id, p.UserId);
        Assert.Equal(a.Name, p.Name);
        Assert.Equal(1, link.InvitedCount);
        var json = System.Text.Json.JsonSerializer.Serialize(link);
        Assert.DoesNotContain("A1", json.Replace(a.Name, ""));
        Assert.DoesNotContain(m.RoomPassword!, json);
    }

    [Fact]
    public async Task Lock_needs_a_running_meeting_and_only_the_organizer()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var a = t.AddUser("A1");
        var kit = Make(t);
        var later = Book(t, org.Id, Now.AddHours(3), 30, a.Id);
        Assert.Equal("not_running", await kit.Links.SetLockAsync(org.Id, later.Id, true, default));
        Assert.Null(await kit.Links.SetLockAsync(org.Id, later.Id, false, default));   // unlocking always works
        var now = Book(t, org.Id, Now.AddMinutes(-5), 60, a.Id);
        Assert.Equal("forbidden", await kit.Links.SetLockAsync(a.Id, now.Id, true, default));
        Assert.Null(await kit.Links.SetLockAsync(org.Id, now.Id, true, default));
        var row = t.Verify().Meetings.Single(q => q.Id == now.Id);
        Assert.NotNull(row.RoomLockedAt);
        Assert.Equal(org.Id, row.RoomLockedById);
        Assert.Contains(kit.LiveKit.MetadataUpdates, u => u.Metadata.Contains("\"locked\":{"));
    }

    [Fact]
    public async Task A_locked_room_holds_everyone_who_is_not_invited_or_inside()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var a = t.AddUser("A1"); var b = t.AddUser("B1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60, a.Id, b.Id);
        kit.LiveKit.PutIn(FakeRoomAdmin.Media("kalosi", m.Id), b.Id.ToString());
        Assert.Null(await kit.Links.SetLockAsync(org.Id, m.Id, true, default));

        var outsider = await kit.Links.OpenAsync(x.Id, m.MeetingCode, m.RoomPassword, default);
        Assert.Equal(MeetingLinkState.Locked, outsider.Link!.State);
        Assert.Equal(org.Name, outsider.Link.LockedByName);
        var (check, join) = await kit.Links.JoinAsync(x.Id, m.MeetingCode, m.RoomPassword, default);
        Assert.Null(join);
        Assert.Equal(MeetingLinkState.Locked, check.Link!.State);
        // The room-key path (Calls › Meeting Rooms, old /calls?tab=rooms&join= links) lets the same people in.
        Assert.Equal("password_required", (await kit.Rooms.JoinAsync(x.Id, "kalosi", null, default)).Error);
        Assert.Null((await kit.Rooms.JoinAsync(a.Id, "kalosi", null, default)).Error);   // invited
        Assert.Null((await kit.Rooms.JoinAsync(org.Id, "kalosi", null, default)).Error);
        Assert.Null((await kit.Rooms.JoinAsync(b.Id, "kalosi", null, default)).Error);   // inside now: a reconnect

        Assert.Null(await kit.Links.SetLockAsync(org.Id, m.Id, false, default));
        Assert.Null((await kit.Rooms.JoinAsync(a.Id, "kalosi", null, default)).Error);
    }

    [Fact]
    public async Task Extend_15_minutes_keeps_the_room_locked()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        SafeBookingTime.BookFromMidday(t, org.Id);
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 30);
        Assert.Null(await kit.Links.SetLockAsync(org.Id, m.Id, true, default));
        var (_, endAt, error) = await kit.Rooms.ExtendAsync(org.Id, "kalosi", default);
        Assert.Null(error);
        var row = t.Verify().Meetings.Single(q => q.Id == m.Id);
        Assert.Equal(endAt!.Value, DateTime.SpecifyKind(row.EndAt, DateTimeKind.Utc), TimeSpan.FromSeconds(1));
        Assert.NotNull(row.RoomLockedAt);
        Assert.Equal(org.Id, row.RoomLockedById);
    }

    [Fact]
    public async Task A_locked_room_is_only_told_to_someone_with_the_right_passcode_and_admits_no_new_guest()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        Assert.Null(await kit.Links.SetLockAsync(org.Id, m.Id, true, default));
        Assert.Equal("password_required", (await kit.Rooms.JoinAsync(x.Id, "kalosi", null, default)).Error);
        Assert.Equal("wrong_password", (await kit.Rooms.JoinAsync(x.Id, "kalosi", Wrong(m.RoomPassword!), default)).Error);
        Assert.Equal("room_locked", (await kit.Rooms.JoinAsync(x.Id, "kalosi", m.RoomPassword, default)).Error);
        Assert.Empty(t.Verify().MeetingRoomGuests);
    }

    [Fact]
    public async Task A_passcode_change_forgets_guests_who_are_not_inside_and_keeps_the_ones_inside()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var inside = t.AddUser("I1"); var gone = t.AddUser("G1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        Assert.Null((await kit.Rooms.JoinAsync(inside.Id, "kalosi", m.RoomPassword, default)).Error);
        Assert.Null((await kit.Rooms.JoinAsync(gone.Id, "kalosi", m.RoomPassword, default)).Error);
        kit.LiveKit.PutIn(FakeRoomAdmin.Media("kalosi", m.Id), inside.Id.ToString());
        Assert.Equal(1, await kit.Links.ForgetGuestsOutsideAsync(m.Id, default));
        Assert.Equal([inside.Id], t.Verify().MeetingRoomGuests.Where(g => g.MeetingId == m.Id).Select(g => g.UserId).ToList());
        // The one who left needs the new passcode now; the one inside is still a guest (the booking worker keeps them).
        Assert.Equal("password_required", (await kit.Rooms.JoinAsync(gone.Id, "kalosi", null, default)).Error);
    }

    [Fact]
    public async Task Guests_are_kept_when_LiveKit_cannot_say_who_is_inside()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var g = t.AddUser("G1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        Assert.Null((await kit.Rooms.JoinAsync(g.Id, "kalosi", m.RoomPassword, default)).Error);
        kit.LiveKit.Throws = true;
        Assert.Equal(0, await kit.Links.ForgetGuestsOutsideAsync(m.Id, default));
        Assert.Single(t.Verify().MeetingRoomGuests);
    }

    [Fact]
    public async Task An_old_passcode_tells_only_the_state_and_the_organizer()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var x = t.AddUser("X1");
        var kit = Make(t);
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        var old = m.RoomPassword!;
        await MeetingEndpoints.ApplyNewRoomPasswordAsync(t.Verify(), m.Id, org.Id, default);
        var link = (await kit.Links.OpenAsync(x.Id, m.MeetingCode, old, default)).Link!;
        Assert.Equal(MeetingLinkState.OldPasscode, link.State);
        Assert.Equal((org.Id, org.Name), (link.OrganizerId, link.OrganizerName));
        Assert.Equal(("", "", "", Guid.Empty, default(DateTime)), (link.Title, link.RoomKey, link.RoomName, link.MeetingId, link.StartAt));
    }

    [Fact]
    public async Task A_clashing_Meeting_ID_is_replaced_before_saving()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var a = Book(t, org.Id, Now.AddHours(2), 30);
        var b = new Meeting { Id = Guid.NewGuid(), Title = "B", StartAt = Now.AddHours(4), EndAt = Now.AddHours(5), Location = "SJA Hall · Toraja",
            OrganizerId = org.Id, MeetingCode = a.MeetingCode };
        await MeetingEndpoints.SyncRoomPasswordAsync(t.Verify(), b, default);
        Assert.NotEqual(a.MeetingCode, b.MeetingCode);
        Assert.Matches("^[1-9][0-9]{8}$", b.MeetingCode!);
    }

    [Fact]
    public async Task A_new_time_starts_unlocked()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var m = Book(t, org.Id, Now.AddMinutes(-5), 60);
        await t.Verify().Meetings.Where(q => q.Id == m.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.RoomLockedAt, DateTime.UtcNow).SetProperty(q => q.RoomLockedById, org.Id));
        var start = DateTime.UtcNow.Date.AddDays(1).AddHours(3);
        var (r, _, _) = await MeetingEndpoints.ApplyUpdateAsync(t.Verify(), m.Id, org.Id,
            new("Weekly ops sync", start, start.AddMinutes(30), "SJA Hall · Kalosi", null, null, null, null), default);
        Assert.Equal(MeetingEndpoints.UpdateResult.Applied, r);
        var row = t.Verify().Meetings.Single(q => q.Id == m.Id);
        Assert.Null(row.RoomLockedAt);
        Assert.Equal(m.MeetingCode, row.MeetingCode);   // rescheduled: the link stays
    }

    [Fact]
    public async Task Startup_backfill_gives_open_hall_bookings_a_Meeting_ID()
    {
        using var t = new TestDb(); var org = t.AddUser("O1");
        var m = Book(t, org.Id, Now.AddHours(1), 30);
        var past = Book(t, org.Id, Now.AddDays(-2), 30);
        await t.Verify().Meetings.ExecuteUpdateAsync(s => s.SetProperty(q => q.MeetingCode, (string?)null));
        await RoomPasswordBackfill.RunAsync(t.Verify(), DateTime.UtcNow, default);
        Assert.Matches("^[1-9][0-9]{8}$", t.Verify().Meetings.Single(q => q.Id == m.Id).MeetingCode!);
        Assert.Null(t.Verify().Meetings.Single(q => q.Id == past.Id).MeetingCode);
    }

    [Fact]
    public async Task Organizer_and_invitees_see_the_Meeting_ID_in_the_meeting_and_a_delegate_does_not()
    {
        using var t = new TestDb(); var org = t.AddUser("O1"); var a = t.AddUser("A1"); var x = t.AddUser("X1");
        var m = Book(t, org.Id, Now.AddHours(1), 30, a.Id);
        Assert.Equal(m.MeetingCode, (await MeetingEndpoints.RsvpDtoAsync(t.Verify(), m.Id, a.Id, null, default))!.MeetingCode);
        Assert.Null((await MeetingEndpoints.RsvpDtoAsync(t.Verify(), m.Id, a.Id, x.Id, default))!.MeetingCode);
    }

    [Fact]
    public void Migration_adds_four_nullable_columns_a_unique_index_and_fills_open_bookings_on_PostgreSQL()
    {
        using var db = new IPop.Infrastructure.Persistence.IPopDbContext(new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsAssembly>(db);
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_MeetingRoomLinks")));
        var ops = migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;
        var cols = ops.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.AddColumnOperation>().ToList();
        Assert.Equal(new[] { "MeetingCode", "RoomLockedAt", "RoomLockedById", "RoomPasswordPrevious" }, cols.Select(c => c.Name).Order());
        Assert.All(cols, c => Assert.True(c.IsNullable && c.Table == "Meetings"));
        var ix = Assert.Single(ops.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.CreateIndexOperation>());
        Assert.True(ix.IsUnique);
        var sql = Assert.Single(ops.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()).Sql;
        Assert.Contains("\"MeetingCode\" IS NULL", sql);
        Assert.Contains("\"EndAt\" > now()", sql);
    }
}
