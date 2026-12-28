using System.Data.Common;
using System.Diagnostics;
using IPop.Application.Hall;
using IPop.Application.MeetingRooms;
using IPop.Core.Entities;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

/// What GET /api/meeting-rooms costs (audit C7) on a real PostgreSQL with 1,000 past bookings per room. Set IPOP_TEST_PG to a server
/// connection string; without it nothing runs. The numbers go to the test output; a room locked by someone else must not hold the list.
[Collection("TenRooms")]
public sealed class MeetingRoomsListCostTests(ITestOutputHelper output) : IDisposable
{
    public void Dispose() => HallBooking.TenRoomsOpen = false;

    internal sealed class Commands : DbCommandInterceptor
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        private void Add() => Interlocked.Increment(ref count);
        public void Reset() => count = 0;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e,
            InterceptionResult<DbDataReader> r, CancellationToken ct = default) { Add(); return new(r); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e,
            InterceptionResult<int> r, CancellationToken ct = default) { Add(); return new(r); }
    }

    private sealed class NoWriter : IRoomBookingWriter
    {
        public Task<Guid?> CreateAsync(Guid o, string title, DateTime s, DateTime e, string location, IReadOnlyList<string> a, CancellationToken ct) => Task.FromResult<Guid?>(null);
        public Task<string?> SetEndAsync(Guid o, Guid m, DateTime e, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public async Task Cost_on_postgres(int roomCount)
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) { output.WriteLine("SKIPPED: IPOP_TEST_PG is not set."); return; }
        HallBooking.TenRoomsOpen = roomCount == 10;
        var commands = new Commands();
        var options = new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql($"{server};Database=c7_{roomCount}_{Guid.NewGuid().ToString("N")[..8]}").AddInterceptors(commands).Options;
        await using var db = new IPopDbContext(options);
        try
        {
            await db.Database.EnsureCreatedAsync();
            await HallRoomRows.EnsureAsync(db, default);
            var users = await SeedAsync(db);
            var livekit = new MeetingRoomServiceTests.FakeRoomAdmin { ListDelay = TimeSpan.FromMilliseconds(5) };
            foreach (var (key, _) in HallBooking.Rooms)
                livekit.Rooms[$"hall-{key}"] = [.. users.Take(3).Select(u => new IPop.Infrastructure.Calls.LiveKitParticipant(u.ToString(), "x", [], new Dictionary<string, string>()))];
            var (tracker, people) = (new RoomOccupancyTracker(), new RoomPeopleCache());
            var label = $"{roomCount} rooms";
            async Task<double> ListAsync(Guid viewer)
            {
                await using var own = new IPopDbContext(options);
                var service = new MeetingRoomService(own, livekit, new MeetingRoomServiceTests.FakeTokens(), new DbSettings(own), new RoomPasswordLimiter(), new NoWriter(), tracker, peopleCache: people);
                var clock = Stopwatch.StartNew();
                var list = await service.ListAsync(viewer, default);
                Assert.Equal(roomCount, list.Count);
                Assert.All(list, r => { Assert.NotNull(r.Now); Assert.NotNull(r.Next); });
                return clock.Elapsed.TotalMilliseconds;
            }
            for (var i = 0; i < 3; i++) await ListAsync(users[i]);     // compile, connect, claim the rooms
            await Task.Delay(RoomPeopleCache.Keep);

            commands.Reset(); livekit.Listed.Clear();
            await ListAsync(users[100]);
            output.WriteLine($"{label}, one request: {commands.Count} queries, {livekit.Listed.Count} LiveKit calls");
            var one = new List<double>();
            for (var i = 0; i < 30; i++) one.Add(await ListAsync(users[i]));
            one.Sort();
            output.WriteLine($"{label}, one viewer at a time: median {one[15]:F1} ms, p95 {one[28]:F1} ms");
            for (var round = 0; round < 3; round++)
            {
                commands.Reset(); livekit.Listed.Clear();
                var wall = Stopwatch.StartNew();
                var many = (await Task.WhenAll(users.Take(100).Select(u => Task.Run(() => ListAsync(u))))).Order().ToList();
                output.WriteLine($"{label}, 100 viewers at once: all done in {wall.ElapsedMilliseconds} ms, median {many[50]:F0} ms, "
                    + $"p95 {many[94]:F0} ms, {commands.Count} queries, {livekit.Listed.Count} LiveKit calls");
            }

            // Another request (a join, the booking worker) holds one room's lock.
            await using var holder = new IPopDbContext(options);
            await using var held = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('ipop-meeting-room-robusta'))");
            var waiting = ListAsync(users[0]);
            var finished = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(20))) == waiting;
            output.WriteLine($"{label}, one room locked elsewhere: list finished meanwhile = {finished}");
            await held.RollbackAsync();
            await waiting;
            Assert.True(finished);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    /// 120 people; per room 1,000 past bookings with their claims, one running now and 60 ahead; 10,000 other meetings.
    private static async Task<List<Guid>> SeedAsync(IPopDbContext db)
    {
        var now = DateTime.UtcNow;
        var users = Enumerable.Range(0, 120).Select(i => new User { Id = Guid.NewGuid(), Nik = $"C7{i}", Name = $"Person {i}",
            Email = $"c7{i}@t.co", IsActive = true, CreatedAt = now, UpdatedAt = now }).ToList();
        db.Users.AddRange(users);
        Meeting New(string? place, DateTime start, int i) => new() { Id = Guid.NewGuid(), OrganizerId = users[i % 120].Id, Title = $"Meeting {i}",
            Location = place, StartAt = start, EndAt = start.AddHours(1), RoomPassword = place is null ? null : "123456", CreatedAt = start.AddDays(-7) };
        foreach (var (_, name) in HallBooking.Rooms)
        {
            var current = New(HallBooking.Location(name), now.AddMinutes(-5), 7);
            db.Meetings.Add(current);
            for (var u = 0; u < 60; u++)
                db.MeetingAttendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), MeetingId = current.Id, UserId = users[u].Id, RsvpStatus = "accept" });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // The rest are copies of the running booking.
        const string copy = """INSERT INTO "Meetings" ("Id","Title","StartAt","EndAt","OrganizerId","Status","Visibility","CreatedAt","Location","RoomPassword") SELECT gen_random_uuid(), 'Meeting ' || i, """;
        foreach (var (key, name) in HallBooking.Rooms)
        {
            var place = HallBooking.Location(name);
            await db.Database.ExecuteSqlRawAsync(copy + """now() - interval '2 days' - i * interval '6 hours', now() - interval '47 hours' - i * interval '6 hours', "OrganizerId", "Status", "Visibility", now() - interval '400 days', "Location", "RoomPassword" FROM "Meetings" m, generate_series(1, 1000) i WHERE m."Title" = 'Meeting 7' AND m."Location" = {0}""", place);
            await db.Database.ExecuteSqlRawAsync("""INSERT INTO "MeetingRoomOwnerships" ("RoomKey","MeetingId","WindowStartAt","ClaimedAt") SELECT {0}, "Id", "StartAt" - interval '10 minutes', "StartAt" FROM "Meetings" WHERE "Location" = {1} AND "EndAt" < now()""", key, place);
            await db.Database.ExecuteSqlRawAsync(copy + """now() + i * interval '6 hours', now() + interval '1 hour' + i * interval '6 hours', "OrganizerId", "Status", "Visibility", now(), "Location", "RoomPassword" FROM "Meetings" m, generate_series(1, 60) i WHERE m."EndAt" > now() AND m."StartAt" < now() AND m."Location" = {0}""", place);
        }
        await db.Database.ExecuteSqlRawAsync(copy + """now() + (i % 2000 - 1500) * interval '1 hour', now() + (i % 2000 - 1499) * interval '1 hour', (SELECT "Id" FROM "Users" LIMIT 1), 'aktif', 'busy', now(), NULL, NULL FROM generate_series(1, 10000) i""");
        await db.Database.ExecuteSqlRawAsync("ANALYZE");
        return [.. users.Select(u => u.Id)];
    }
}
