using System.Net;
using IPop.Application.Files;
using IPop.Application.Notifications;
using IPop.Application.Settings;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.MeetingRecordingServiceTests;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// One server recorder for every room: a recording whose Egress data is gone must not hold it for ever, and two rooms
/// starting together must not both be refused.
public sealed class MeetingRecordingLostEgressTests : IDisposable
{
    private static readonly HttpRequestException Gone = new("egress does not exist", null, HttpStatusCode.NotFound);
    private readonly TestDb t = new();
    private readonly FakeRoomAdmin lk = new();
    private readonly FakeEgress eg = new();
    private readonly MeetingRecordingWorkerTests.Gateway gw = new();
    private readonly string spool = Path.Combine(Path.GetTempPath(), "ipop-rec-" + Guid.NewGuid().ToString("N"));
    private readonly IConfiguration config;
    private readonly ServiceProvider sp;
    private readonly User a, b;
    private readonly DateTime start = DateTime.UtcNow;

    public MeetingRecordingLostEgressTests()
    {
        a = t.AddUser("A1"); b = t.AddUser("B1");
        Enter("kalosi", a); Enter("arabika", b);
        config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["MeetingRooms:SpoolDir"] = spool, [RecorderLoad.ConfigKey] = "1" }).Build();
        var sc = new ServiceCollection();
        sc.AddSingleton(config);
        sc.AddScoped(_ => t.Verify());
        sc.AddScoped<ISettings>(p => new DbSettings(p.GetRequiredService<IPopDbContext>()));
        sc.AddSingleton<ILiveKitEgress>(eg);
        sc.AddSingleton<ILiveKitRoomAdmin>(lk);
        sc.AddSingleton<IFileAccessService>(new MeetingRecordingWorkerTests.Nas());
        sc.AddSingleton<INotificationGatewayService>(gw);
        sp = sc.BuildServiceProvider();
    }

    public void Dispose()
    {
        sp.Dispose(); t.Dispose();
        if (Directory.Exists(spool)) Directory.Delete(spool, true);
    }

    private void Enter(string key, User u)
    {
        lk.Rooms["hall-" + key] = [new(u.Id.ToString(), u.Name, [], new Dictionary<string, string>())];
        MeetingRoomTestBookings.Ensure(t, key, u.Id);
    }

    private MeetingRecordingService Service(IPopDbContext? db = null) => new(db ?? t.Verify(), lk, eg, new DbSettings(t.Db), config);
    private Task Pass(double minutes) => MeetingRecordingWorker.FinishAsync(sp, default, nowUtc: start.AddMinutes(minutes));
    private MeetingRecording Saved() { using var db = t.Verify(); return db.MeetingRecordings.AsNoTracking().Single(r => r.RoomKey == "kalosi"); }

    /// Kalosi records, then livekit-redis restarts and the recorder is gone with it.
    private async Task<Guid> LoseAsync()
    {
        var id = (await Service().StartAsync(a.Id, "kalosi", default)).Recording!.Id;
        eg.Infos.Clear(); eg.StopThrows = Gone;
        return id;
    }

    private void EndMeeting()
    {
        foreach (var m in t.Db.Meetings.Where(m => m.Location!.Contains("Kalosi"))) m.Status = MeetingStatus.Cancelled;
        t.Db.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_recording_frees_the_recorder_and_fails_once_the_meeting_is_over_or_the_room_is_empty(bool meetingOver)
    {
        await LoseAsync();
        if (meetingOver) EndMeeting(); else lk.Rooms["hall-kalosi"].Clear();

        await Pass(0); await Pass(2);
        Assert.Equal(MeetingRecordingStatus.Recording, Saved().Status);   // could still come back
        Assert.Equal("recorders_full", (await Service().StartAsync(b.Id, "arabika", default)).Error);

        await Pass(3);
        Assert.NotEqual(MeetingRecordingStatus.Recording, Saved().Status);
        eg.StopThrows = null;
        Assert.Null((await Service().StartAsync(b.Id, "arabika", default)).Error);

        await Pass(6); await Pass(7);
        Assert.Equal((MeetingRecordingStatus.Failed, RecordingBoundary.LostData), (Saved().Status, Saved().Error));
        Assert.Equal(a.Id, Assert.Single(gw.Sent, s => s.EventType == "meeting.recording.failed").Target.UserId);
    }

    [Fact]
    public async Task A_lost_recording_stays_while_people_are_in_the_running_meeting()
    {
        await LoseAsync();
        await Pass(0); await Pass(10);
        Assert.Equal(MeetingRecordingStatus.Recording, Saved().Status);
    }

    [Fact]
    public async Task A_recorder_still_writing_its_file_is_neither_stopped_nor_closed_when_the_room_looks_empty()
    {
        await LoseAsync();
        eg.StopThrows = null; lk.Rooms["hall-kalosi"].Clear();
        var file = Path.Combine(spool, Saved().SpoolPath!);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, [1]);
        await Pass(0);
        File.SetLastWriteTimeUtc(file, start.AddMinutes(9));
        await Pass(10);
        Assert.Equal(MeetingRecordingStatus.Recording, Saved().Status);
        Assert.Empty(eg.Stopped);
    }

    [Fact]
    public async Task A_recorder_that_answers_the_stop_is_alive_and_its_recording_is_not_failed()
    {
        await LoseAsync();
        eg.StopThrows = null; EndMeeting();
        await Pass(0); await Pass(10);
        Assert.Equal(["EG_1"], eg.Stopped);
        Assert.Equal(MeetingRecordingStatus.Recording, Saved().Status);
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("stop")]
    public async Task A_livekit_outage_does_not_close_a_recording(string failing)
    {
        await LoseAsync(); EndMeeting();
        await Pass(0);
        if (failing == "lookup") eg.GetThrows = new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable);
        else eg.StopThrows = new TaskCanceledException("timeout");
        await Pass(4);
        Assert.Equal(MeetingRecordingStatus.Recording, Saved().Status);
        eg.GetThrows = null; eg.StopThrows = Gone;
        await Pass(5);
        // After a failed lookup the wait starts again; a failed stop is simply asked again.
        Assert.Equal(failing == "lookup" ? MeetingRecordingStatus.Recording : MeetingRecordingStatus.Processing, Saved().Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_works_when_the_data_is_lost_even_if_the_participant_list_is_lost_too(bool listed)
    {
        var id = await LoseAsync();
        if (!listed) lk.Rooms["hall-kalosi"].Clear();
        Assert.Equal("not_in_room", (await Service().StopAsync(b.Id, id, default)).Error);
        Assert.Null((await Service().StopAsync(a.Id, id, default)).Error);
        Assert.Equal((MeetingRecordingStatus.Processing, RecordingBoundary.LostData), (Saved().Status, Saved().Error));
        await Pass(5);
        Assert.Equal(MeetingRecordingStatus.Failed, Saved().Status);
    }

    [Fact]
    public async Task Someone_who_left_cannot_stop_a_recording_that_is_not_lost()
    {
        var id = (await Service().StartAsync(a.Id, "kalosi", default)).Recording!.Id;
        lk.Rooms["hall-kalosi"].Clear();
        Assert.Equal("not_in_room", (await Service().StopAsync(a.Id, id, default)).Error);
        Assert.Empty(eg.Stopped);
    }

    [Fact]
    public async Task The_next_booking_is_let_in_after_the_wait()
    {
        await LoseAsync();
        async Task<bool> End(double minutes)
        {
            using var db = t.Verify();
            return await RecordingBoundary.EndPreviousAsync(db, eg, MeetingRoomMedia.Default, "kalosi", Guid.NewGuid(), start.AddMinutes(minutes), default);
        }
        Assert.False(await End(0)); Assert.False(await End(2));
        Assert.True(await End(3)); Assert.True(await End(3.1));
    }

    /// Holds each insert of a recording, before and after it, until the other room is there too, or shortly when it cannot be.
    private sealed class Together : SaveChangesInterceptor
    {
        private sealed class Meet
        {
            private readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int here;
            public Task WaitAsync(DbContext db)
            {
                if (!db.ChangeTracker.Entries<MeetingRecording>().Any(x => x.Entity.EgressId == "")) return Task.CompletedTask;
                if (Interlocked.Increment(ref here) == 2) both.TrySetResult();
                return Task.WhenAny(both.Task, Task.Delay(500));
            }
        }
        private readonly Meet before = new(), after = new();
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            // A refused room must not take its row back before the other one has counted it.
            if (e.Context!.ChangeTracker.Entries<MeetingRecording>().Any(x => x.State == EntityState.Deleted)) await Task.Delay(200, ct);
            else await before.WaitAsync(e.Context);
            return result;
        }
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e, int result, CancellationToken ct = default)
        {
            await after.WaitAsync(e.Context!); return result;
        }
    }

    [Fact]
    public Task Two_rooms_starting_together_give_one_recording()
    {
        // A file, not TestDb: each room needs its own connection.
        Directory.CreateDirectory(spool);
        return StartTogetherAsync(new DbContextOptionsBuilder<IPopDbContext>()
            .UseSqlite($"Data Source={Path.Combine(spool, "race.db")};Pooling=False").Options);
    }

    /// The same on a real PostgreSQL, which also takes the advisory lock. Set IPOP_TEST_PG to a server connection string;
    /// without it nothing runs.
    [Fact]
    public async Task Two_rooms_starting_together_give_one_recording_on_postgres()
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) return;
        await StartTogetherAsync(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql($"{server};Database=rec363_{Guid.NewGuid().ToString("N")[..8]}").Options);
    }

    private async Task StartTogetherAsync(DbContextOptions<IPopDbContext> options)
    {
        await using var db = new IPopDbContext(options);
        try
        {
            if (db.Database.IsNpgsql()) await db.Database.MigrateAsync(); else await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(a, b);
            db.Meetings.AddRange(t.Db.Meetings.Local.ToList());   // tracked rows keep their UTC kind
            await db.SaveChangesAsync();
            var held = new DbContextOptionsBuilder<IPopDbContext>(options).AddInterceptors(new Together()).Options;
            await using var one = new IPopDbContext(held);
            await using var two = new IPopDbContext(held);
            MeetingRecordingService first = Service(one), second = Service(two);
            var errors = (await Task.WhenAll(Task.Run(() => first.StartAsync(a.Id, "kalosi", default)),
                Task.Run(() => second.StartAsync(b.Id, "arabika", default)))).Select(r => r.Error).ToList();
            Assert.Equal([null, "recorders_full"], errors.OrderBy(e => e));
            Assert.Single(eg.Started);
            Assert.Equal(1, await db.MeetingRecordings.CountAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
}
