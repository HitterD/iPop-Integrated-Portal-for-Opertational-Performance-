using System.Net;
using IPop.Api.Endpoints;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Settings;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPop.Tests;

[CollectionDefinition("TenRooms", DisableParallelization = true)]
public class TenRoomsCollection;

/// Rooms 6–10 behind MeetingRooms:TenRooms. The switch is static (one per API process), so these run alone.
[Collection("TenRooms")]
public sealed class TenRoomsTests : IDisposable
{
    private static readonly string[] Five = ["robusta", "arabika", "kalosi", "kapal-api", "toraja"];
    private static readonly string[] Ten = [.. Five, "gayo", "mandailing", "kintamani", "flores", "liberika"];

    public void Dispose() => HallBooking.TenRoomsOpen = false;

    private static MeetingRoomService Rooms(TestDb t) => new(t.Db, new MeetingRoomServiceTests.FakeRoomAdmin(),
        new MeetingRoomServiceTests.FakeTokens(), new DbSettings(t.Db), new RoomPasswordLimiter(), new NoBooking());

    private sealed class NoBooking : IRoomBookingWriter
    {
        public List<string> Locations { get; } = [];
        public Task<Guid?> CreateAsync(Guid o, string title, DateTime s, DateTime e, string location, IReadOnlyList<string> a, CancellationToken ct)
        { Locations.Add(location); return Task.FromResult<Guid?>(Guid.NewGuid()); }
        public Task<string?> SetEndAsync(Guid o, Guid m, DateTime e, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private static string[] Limits() => [.. ((Ok<BookingLimits>)MeetingRoomEndpoints.LimitsResponse()).Value!.RoomKeys!];

    [Fact]
    public async Task Closed_by_default_the_new_rooms_do_not_exist_for_anyone()
    {
        using var t = new TestDb(); var a = t.AddUser("A1");
        Assert.False(HallBooking.TenRoomsOpen);
        Assert.Equal(0, await HallRoomRows.EnsureAsync(t.Db, default));
        Assert.Equal(5, await t.Db.HallRooms.IgnoreQueryFilters().CountAsync());

        Assert.Equal(Five, (await Rooms(t).ListAsync(a.Id, default)).Select(r => r.Key));
        Assert.Equal(Five, Limits());
        Assert.Null(HallBooking.RoomKey("SJA Hall · Gayo"));
        Assert.Equal("unknown_room", (await Rooms(t).UseNowAsync(a.Id, "gayo", 30, null, [], default)).Error);
        Assert.Equal("unknown_room", (await Rooms(t).JoinAsync(a.Id, "gayo", null, default)).Error);
        Assert.Null(await Rooms(t).DayAsync(a.Id, "gayo", DateOnly.FromDateTime(DateTime.UtcNow), default));
        Assert.Equal(404, (await MeetingRoomDetailsEndpoints.SaveAsync(t.Db, "gayo", new(4, []), "A1", null, default)).Status);
    }

    [Fact]
    public async Task Opening_adds_the_missing_rows_once_and_every_list_has_ten()
    {
        using var t = new TestDb(); var a = t.AddUser("A1");
        HallBooking.TenRoomsOpen = true;
        Assert.Equal(5, await HallRoomRows.EnsureAsync(t.Db, default));
        Assert.Equal(0, await HallRoomRows.EnsureAsync(t.Verify(), default));   // the next restart

        var rooms = Rooms(t);
        Assert.Equal(Ten, (await rooms.ListAsync(a.Id, default)).Select(r => r.Key));
        Assert.All(await rooms.ListAsync(a.Id, default), r => Assert.Equal(20, r.Capacity));
        Assert.Equal(Ten, (await rooms.FreeAtAsync(a.Id, DateTime.UtcNow, DateTime.UtcNow.AddHours(1), null, default)).Select(r => r.Key));
        Assert.Equal(Ten, (await MeetingRoomDetailsEndpoints.ListAsync(t.Db, default)).Select(r => r.Key));
        Assert.Equal(Ten, (await rooms.VideoAsync(default)).Keys);
        Assert.Equal(Ten, Limits());
        Assert.Equal("gayo", HallBooking.RoomKey("sja hall - GAYO"));
    }

    /// Off again after it was on (or an API pod that has not restarted yet): the rows are there, the rooms are not.
    [Fact]
    public async Task Closing_again_hides_the_rooms_and_keeps_their_rows_and_recordings()
    {
        using var t = new TestDb(); var a = t.AddUser("A1");
        HallBooking.TenRoomsOpen = true;
        await HallRoomRows.EnsureAsync(t.Db, default);
        await MeetingRoomDetailsEndpoints.SaveAsync(t.Db, "gayo", new(8, []), "A1", null, default);
        HallBooking.TenRoomsOpen = false;

        Assert.Equal(Five, (await Rooms(t).ListAsync(a.Id, default)).Select(r => r.Key));
        Assert.Equal(8, (await t.Verify().HallRooms.IgnoreQueryFilters().SingleAsync(r => r.Key == "gayo")).Seats);
        // A recording made in a room that is closed now still has its name and can still be finished.
        Assert.Equal("Gayo", HallBooking.NameOf("gayo"));
        Assert.Equal(("gayo", a.Id), new MeetingRoomMedia().Parse(new MeetingRoomMedia().Room("gayo", a.Id)));
    }

    /// Closed: the name typed as a plain place would skip the double-booking check, so every kind of event refuses it.
    [Theory]
    [InlineData(null)]
    [InlineData("event")]
    [InlineData("inperson")]
    [InlineData("room")]
    public async Task A_closed_room_cannot_be_typed_as_a_place(string? kind)
    {
        using var t = new TestDb(); var a = t.AddUser("A1");
        var s = SafeBookingTime.Start;
        foreach (var place in new[] { "SJA Hall · Gayo", "sja hall - gayo" })
        {
            Assert.Equal(CalendarEndpoints.SaveResult.RoomRequired, (await CalendarEndpoints.CreateEventAsync(t.Db, a.Id,
                new CalendarEndpoints.SaveEventRequest("X", s, s.AddHours(1), Location: place, Kind: kind), default)).Item1);
            Assert.Equal(MeetingEndpoints.CreateResult.RoomRequired, (await MeetingEndpoints.ApplyCreateAsync(t.Db, a.Id,
                new MeetingEndpoints.CreateMeetingRequest("X", s, s.AddHours(1), null, place, null, null, null, null, null, Kind: kind), default)).Result);
        }
        Assert.Empty(t.Verify().Meetings); Assert.Empty(t.Verify().CalendarEvents);

        // An ordinary event cannot be moved there either; other places are untouched.
        var (r, ev, _) = await CalendarEndpoints.CreateEventAsync(t.Db, a.Id,
            new CalendarEndpoints.SaveEventRequest("Desk", s, s.AddHours(1), Location: "Gayo coffee corner", Kind: "event"), default);
        Assert.Equal(CalendarEndpoints.SaveResult.Ok, r);
        Assert.Equal(CalendarEndpoints.SaveResult.RoomRequired, (await CalendarEndpoints.UpdateEventAsync(t.Db, ev!.Id, a.Id,
            new CalendarEndpoints.SaveEventRequest("Desk", s, s.AddHours(1), Location: "SJA Hall · Gayo", Kind: "event"), default)).Item1);
    }

    [Fact]
    public async Task A_booking_keeps_its_passcode_and_meeting_id_while_its_room_is_closed()
    {
        using var t = new TestDb(); var a = t.AddUser("A1");
        var s = SafeBookingTime.Start;
        HallBooking.TenRoomsOpen = true;
        var (made, id, _) = await MeetingEndpoints.ApplyCreateAsync(t.Db, a.Id,
            new MeetingEndpoints.CreateMeetingRequest("Ops", s, s.AddHours(1), null, "SJA Hall · Gayo", null, null, null, null, null), default);
        Assert.Equal(MeetingEndpoints.CreateResult.Created, made);
        var before = await t.Verify().Meetings.SingleAsync(m => m.Id == id);
        Assert.NotNull(before.RoomPassword); Assert.NotNull(before.MeetingCode);
        HallBooking.TenRoomsOpen = false;

        foreach (var kind in new[] { null, "event", "room" })
            Assert.Equal(MeetingEndpoints.UpdateResult.RoomRequired, (await MeetingEndpoints.ApplyUpdateAsync(t.Verify(), id!.Value, a.Id,
                new MeetingEndpoints.UpdateMeetingRequest("Ops 2", s, s.AddHours(1), "SJA Hall · Gayo", null, null, null, null, kind), default)).Result);
        var m = await t.Db.Meetings.SingleAsync(x => x.Id == id);
        MeetingEndpoints.SyncRoomPassword(m);   // whatever else saves the row
        Assert.Equal((before.RoomPassword, before.MeetingCode), (m.RoomPassword, m.MeetingCode));

        // Moving it to an open room works and keeps the link.
        Assert.Equal(MeetingEndpoints.UpdateResult.Applied, (await MeetingEndpoints.ApplyUpdateAsync(t.Db, id!.Value, a.Id,
            new MeetingEndpoints.UpdateMeetingRequest("Ops", s, s.AddHours(1), "SJA Hall · Kalosi", null, null, null, null, "room"), default)).Result);
        var moved = await t.Verify().Meetings.SingleAsync(x => x.Id == id);
        Assert.Equal((before.RoomPassword, before.MeetingCode), (moved.RoomPassword, moved.MeetingCode));
    }

    // ---------------------------------------------------------------- "server recording is full"

    [Fact]
    public void Recorders_are_full_at_the_configured_number_or_at_what_was_refused_for_ten_minutes()
    {
        IConfiguration none = new ConfigurationBuilder().Build();
        IConfiguration two = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [RecorderLoad.ConfigKey] = "2" }).Build();
        var clock = new Clock();
        var load = new RecorderLoad(clock);
        Assert.False(load.IsFull(none, 9));                    // unknown: never claims "full" by itself
        Assert.False(load.IsFull(two, 1)); Assert.True(load.IsFull(two, 2));

        load.Refused(1);
        Assert.True(load.IsFull(none, 1)); Assert.False(load.IsFull(none, 0));   // one ended: free again
        clock.Now += RecorderLoad.Remember;
        Assert.False(load.IsFull(none, 1));
        load.Refused(0);
        Assert.False(load.IsFull(none, 0));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 22, 3, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, "recorders_full")]
    [InlineData(HttpStatusCode.TooManyRequests, false, "recorders_full")]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, "egress_unavailable")]   // nothing else records: the service is down
    [InlineData(HttpStatusCode.InternalServerError, true, "egress_unavailable")]
    [InlineData(null, true, "recorders_full")]             // what a busy Egress really does: no answer until our timeout
    [InlineData(null, false, "egress_unavailable")]
    public async Task A_refused_recording_says_full_only_when_others_are_recording(HttpStatusCode? answer, bool otherRunning, string error)
    {
        using var t = new TestDb(); var a = t.AddUser("A1"); var b = t.AddUser("B1");
        var lk = new MeetingRoomServiceTests.FakeRoomAdmin();
        lk.Rooms["hall-arabika"] = [new(a.Id.ToString(), "a", [], new Dictionary<string, string>())];
        lk.Rooms["hall-kalosi"] = [new(b.Id.ToString(), "b", [], new Dictionary<string, string>())];
        MeetingRoomTestBookings.Ensure(t, "arabika", a.Id);
        MeetingRoomTestBookings.Ensure(t, "kalosi", b.Id);
        var eg = new MeetingRecordingServiceTests.FakeEgress();
        var load = new RecorderLoad();
        MeetingRecordingService Make() => new(t.Db, lk, eg, new DbSettings(t.Db), MeetingRecordingServiceTests.Config(), recorderLoad: load);
        if (otherRunning) Assert.Null((await Make().StartAsync(b.Id, "kalosi", default)).Error);

        eg.StartThrows = answer is null ? new TaskCanceledException("timeout") : new HttpRequestException("refused", null, answer);
        Assert.Equal(error, (await Make().StartAsync(a.Id, "arabika", default)).Error);
        Assert.DoesNotContain(t.Verify().MeetingRecordings, r => r.RoomKey == "arabika");   // no stuck "Recording" row
        Assert.Equal(otherRunning && error == "recorders_full", await Make().RecordersFullAsync(default));
    }
}
