using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Hall;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// The room list reads all rooms at once and shares LiveKit's answer for two seconds (audit C7). It must answer what the
/// per-room rules answer, keep everyone's own view, and leave joining alone.
[Collection("TenRooms")]
public sealed class MeetingRoomsListTests : IDisposable
{
    private readonly TestDb t = new();
    private readonly MeetingRoomServiceTests.FakeRoomAdmin livekit = new();
    private readonly RoomOccupancyTracker tracker = new();
    private readonly Clock clock = new();
    private readonly RoomPeopleCache cache;

    public MeetingRoomsListTests() => cache = new RoomPeopleCache(clock);
    public void Dispose() { HallBooking.TenRoomsOpen = false; t.Dispose(); }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private MeetingRoomService Service(IPopDbContext? db = null) => new(db ?? t.Verify(), livekit, new MeetingRoomServiceTests.FakeTokens(),
        new DbSettings(db ?? t.Db), new RoomPasswordLimiter(), new IPop.Api.MeetingRooms.RoomMeetingCreator(t.Db), tracker, peopleCache: cache);

    private Meeting Book(string key, Guid organizer, double fromMinutes, double toMinutes, string title = "Secret plan", string status = MeetingStatus.Active)
    {
        var now = DateTime.UtcNow;
        var m = new Meeting { Id = Guid.NewGuid(), OrganizerId = organizer, Title = title, Location = HallBooking.Location(HallBooking.NameOf(key)!),
            StartAt = now.AddMinutes(fromMinutes), EndAt = now.AddMinutes(toMinutes), RoomPassword = "482917", Status = status, CreatedAt = now.AddDays(-1) };
        t.Db.Meetings.Add(m);
        t.Db.SaveChanges();
        return m;
    }

    private void Attend(Meeting m, Guid user, string rsvp = "accept")
    {
        t.Db.MeetingAttendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = user, RsvpStatus = rsvp });
        t.Db.SaveChanges();
    }

    [Fact]
    public async Task Ten_booked_rooms_cost_as_many_queries_as_five()
    {
        var (a, viewer) = (t.AddUser("A1"), t.AddUser("V1"));
        HallBooking.TenRoomsOpen = true;
        await HallRoomRows.EnsureAsync(t.Db, default);
        foreach (var (key, _) in HallBooking.Rooms) { Book(key, a.Id, -5, 5); Book(key, a.Id, 30, 40); livekit.Put(key, a.Id.ToString()); }
        var commands = new MeetingRoomsListCostTests.Commands();
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(commands).Options);
        async Task<int> CountAsync(bool ten)
        {
            HallBooking.TenRoomsOpen = ten;
            var service = Service(db);
            await service.ListAsync(viewer.Id, default);          // claims the rooms
            commands.Reset();
            var list = await service.ListAsync(viewer.Id, default);
            Assert.All(list, r => { Assert.NotNull(r.Now); Assert.NotNull(r.Next); });
            return commands.Count;
        }
        var five = await CountAsync(ten: false);
        Assert.Equal(five, await CountAsync(ten: true));
        Assert.InRange(five, 1, 13);
    }

    /// Every state a room can be in, compared with RoomAccess' own per-room answer.
    [Fact]
    public async Task The_list_reads_every_room_by_the_same_rules_as_joining()
    {
        HallBooking.TenRoomsOpen = true;
        await HallRoomRows.EnsureAsync(t.Db, default);
        var a = t.AddUser("A1").Id;
        Book("robusta", a, -5, 5); Book("robusta", a, 60, 70); Book("robusta", a, 30, 40);
        Book("arabika", a, 5, 15);                                                       // its 10 minutes early
        Book("kalosi", a, -30, -10);                                                     // over, people stayed
        Book("kapal-api", a, -30, -10); Book("kapal-api", a, -9, -1, status: MeetingStatus.Cancelled);   // over, and taken since
        Book("toraja", a, -30, -10);                                                     // over and empty
        Book("gayo", a, -5, 5, status: MeetingStatus.Cancelled);
        Book("mandailing", a, 20, 30);
        var older = Book("kintamani", a, -20, 20); var newer = Book("kintamani", a, -3, 20);             // the later one took it
        var lost = Book("flores", a, -5, 20);                                            // claimed before, then taken by another
        foreach (var (key, m, at) in new[] { ("kintamani", older, -30), ("kintamani", newer, -13), ("flores", lost, -15) })
            t.Db.MeetingRoomOwnerships.Add(new MeetingRoomOwnership { RoomKey = key, MeetingId = m.Id, WindowStartAt = DateTime.UtcNow.AddMinutes(at), ClaimedAt = DateTime.UtcNow.AddMinutes(at) });
        t.Db.MeetingRoomOwnerships.Add(new MeetingRoomOwnership { RoomKey = "flores", MeetingId = Guid.NewGuid(), WindowStartAt = DateTime.UtcNow.AddMinutes(-2), ClaimedAt = DateTime.UtcNow.AddMinutes(-2) });
        await t.Db.SaveChangesAsync();
        string[] stayed = ["kalosi", "kapal-api"];
        RoomOccupancy Inside(string key) => stayed.Contains(key) ? RoomOccupancy.Continuous : RoomOccupancy.Empty;

        for (var pass = 0; pass < 2; pass++)                                             // unclaimed, then claimed
        {
            var now = DateTime.UtcNow;
            var list = await RoomAccess.ListBookingsAsync(t.Verify(), now, Inside, default);
            Assert.Equal(HallBooking.Rooms.Length, list.Count);
            foreach (var (key, _) in HallBooking.Rooms)
            {
                var (current, next) = await RoomAccess.BookingsAsync(t.Verify(), key, now, Inside(key), default);
                Assert.Equal((key, current?.MeetingId, next?.MeetingId), (key, list[key].Current?.MeetingId, list[key].Next?.MeetingId));
            }
            Assert.Equal(["arabika", "kalosi", "kintamani", "robusta"], list.Where(x => x.Value.Current is not null).Select(x => x.Key).Order());
        }
        Assert.Equal(1, await t.Verify().MeetingRoomOwnerships.CountAsync(x => x.RoomKey == "robusta"));
    }

    [Fact]
    public async Task Roles_of_several_bookings_are_the_roles_of_each()
    {
        var (a, me) = (t.AddUser("A1").Id, t.AddUser("M1").Id);
        Meeting[] all = [.. Enumerable.Range(0, 7).Select(i => Book("robusta", i == 0 ? me : a, i * 20, i * 20 + 10))];
        Attend(all[1], me); Attend(all[2], me, "decline");
        t.Db.MeetingRemovedAttendees.AddRange(new[] { 3, 4 }.Select(i => new MeetingRemovedAttendee { MeetingId = all[i].Id, UserId = me, RemovedAt = DateTime.UtcNow }));
        t.Db.MeetingRoomGuests.AddRange(new[] { 4, 5 }.Select(i => new MeetingRoomGuest { MeetingId = all[i].Id, UserId = me, AdmittedAt = DateTime.UtcNow }));
        await t.Db.SaveChangesAsync();
        var bookings = all.Select(m => new Booking(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, null)).ToList();

        var roles = await RoomAccess.RolesAsync(t.Verify(), bookings, me, default);
        Assert.Equal(["organizer", "invited", "outsider", "removed", "removed", "guest", "outsider"], bookings.Select(b => roles[b.MeetingId]));
        foreach (var b in bookings) Assert.Equal(await RoomAccess.RoleAsync(t.Verify(), b, me, default), roles[b.MeetingId]);
    }

    [Fact]
    public async Task Viewers_share_who_is_inside_but_never_each_others_view_or_the_passcode()
    {
        var (organizer, invited, outsider) = (t.AddUser("O1"), t.AddUser("I1"), t.AddUser("X1"));
        var m = Book("kalosi", organizer.Id, -5, 5); Attend(m, invited.Id);
        livekit.Put("kalosi", organizer.Id.ToString());
        async Task<MeetingRoomDto> SeenAsync(Guid user)
        {
            var list = await Service().ListAsync(user, default);
            Assert.DoesNotContain("482917", System.Text.Json.JsonSerializer.Serialize(list.Select(r => new { r.Now?.Title, r.Next, r.People, r.Access })));
            return list.Single(r => r.Key == "kalosi");
        }
        foreach (var (user, title, name, access) in new[] { (organizer.Id, "Secret plan", organizer.Name, MeetingRoomAccess.Invited),
            (outsider.Id, "Booked", null, MeetingRoomAccess.Locked), (invited.Id, "Secret plan", organizer.Name, MeetingRoomAccess.Invited), (outsider.Id, "Booked", null, MeetingRoomAccess.Locked) })
        {
            var room = await SeenAsync(user);
            Assert.Equal((title, name, access, user == organizer.Id), (room.Now!.Title, room.Now.OrganizerName, room.Access, room.Now.IsOrganizer));
            Assert.Equal(organizer.Name, room.People.Single().Name);
        }
        Assert.Single(livekit.Listed);
    }

    [Fact]
    public async Task Bookings_access_and_recordings_show_at_once_people_within_two_seconds()
    {
        var (a, guest) = (t.AddUser("A1"), t.AddUser("G1"));
        var m = Book("kalosi", a.Id, -5, 5);
        livekit.Put("kalosi", a.Id.ToString());
        async Task<MeetingRoomDto> SeenAsync() => (await Service().ListAsync(guest.Id, default)).Single(r => r.Key == "kalosi");
        Assert.Equal((MeetingRoomAccess.Locked, null, 1), ((await SeenAsync()).Access, (await SeenAsync()).Recording, (await SeenAsync()).People.Count));

        livekit.Put("kalosi", a.Id.ToString(), guest.Id.ToString());
        t.Db.MeetingRecordings.Add(new MeetingRecording { Id = Guid.NewGuid(), RoomKey = "kalosi", MeetingId = m.Id, EgressId = "e1", Title = "Kalosi", StartedById = a.Id, StartedAt = DateTime.UtcNow, Status = MeetingRecordingStatus.Recording });
        Attend(m, guest.Id);
        var seen = await SeenAsync();
        Assert.Equal((MeetingRoomAccess.Invited, a.Name, 1), (seen.Access, seen.Recording?.StartedByName, seen.People.Count));

        clock.Now += RoomPeopleCache.Keep;
        Assert.Equal(2, (await SeenAsync()).People.Count);

        m.Status = MeetingStatus.Cancelled;
        await t.Db.SaveChangesAsync();
        seen = await SeenAsync();
        Assert.Equal((MeetingRoomAccess.Free, null, 0), (seen.Access, seen.Now, seen.People.Count));
    }

    [Fact]
    public async Task Joining_asks_LiveKit_itself()
    {
        var a = t.AddUser("A1");
        Book("kalosi", a.Id, -5, 5);
        Assert.Empty((await Service().ListAsync(a.Id, default)).Single(r => r.Key == "kalosi").People);
        livekit.Fill("kalosi", 20);
        Assert.Equal("room_full", (await Service().JoinAsync(a.Id, "kalosi", null, default)).Error);
    }

    [Fact]
    public async Task One_question_at_a_time_and_a_viewer_who_leaves_does_not_stop_it()
    {
        var (asked, answer) = (0, new TaskCompletionSource<IReadOnlyList<LiveKitParticipant>?>());
        Task<IReadOnlyList<LiveKitParticipant>?> Ask() { Interlocked.Increment(ref asked); return answer.Task; }
        using var gone = new CancellationTokenSource();
        var first = cache.GetAsync("r", Ask, gone.Token);
        var second = cache.GetAsync("r", Ask, default);
        clock.Now += TimeSpan.FromSeconds(4);                      // a slow answer is still one question
        var third = cache.GetAsync("r", Ask, default);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        answer.SetResult(null);                                    // LiveKit did not answer: everyone sees the room unavailable
        Assert.Null(await second); Assert.Null(await third);
        Assert.Equal(1, asked);

        clock.Now += RoomPeopleCache.Keep;
        await cache.GetAsync("r", Ask, default);
        Assert.Equal(2, asked);
        clock.Now += RoomPeopleCache.Keep;
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync("r", () => throw new InvalidOperationException(), default));
        await cache.GetAsync("r", Ask, default);                   // an unexpected error is not kept
        Assert.Equal(3, asked);
    }
}
