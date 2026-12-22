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
