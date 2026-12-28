using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Security audit S3, follow-up: LiveKit keeps accepting the token of someone taken off a running meeting, so the guard
/// puts them out at once and every time they come back, for as long as a token of theirs can still work.
public class MeetingRemovalGuardTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private sealed class World : IDisposable
    {
        public TestDb T { get; } = new();
        public FakeRoomAdmin LiveKit { get; } = new();
        public User Org { get; }
        public User Andi { get; }
        public User Budi { get; }
        public MeetingRemovalGuard.Memory Memory { get; set; } = new(Now.AddHours(-2));
        private readonly ServiceProvider sp;

        public World(bool worker = true)
        {
            (Org, Andi, Budi) = (T.AddUser("O1"), T.AddUser("A1"), T.AddUser("B1"));
            var sc = new ServiceCollection();
            sc.AddScoped<IPopDbContext>(_ => T.Verify());
            sc.AddSingleton<ILiveKitRoomAdmin>(LiveKit);
            sc.AddSingleton(new MeetingRoomMedia(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["MeetingRooms:BookingWorkerEnabled"] = worker ? "true" : "false" }).Build()));
            sp = sc.BuildServiceProvider();
        }

        public Meeting Book(string room, params User[] removed)
        {
            using var db = T.Verify();
            var m = new Meeting
            {
                Id = Guid.NewGuid(), Title = "Evaluation", StartAt = Now.AddMinutes(-20), EndAt = Now.AddMinutes(60), Location = "SJA Hall · " + room,
                Kind = MeetingKind.Room, OrganizerId = Org.Id, Status = MeetingStatus.Active, CreatedAt = Now.AddDays(-1),
            };
            MeetingEndpoints.SyncRoomPassword(m);
            db.Meetings.Add(m);
            foreach (var u in removed) db.MeetingRemovedAttendees.Add(new MeetingRemovedAttendee { MeetingId = m.Id, UserId = u.Id, RemovedAt = Now });
            db.SaveChanges();
            return m;
        }

        public Task<TimeSpan> TickAsync(double secondsLater = 0) => MeetingRemovalGuard.TickAsync(sp, Memory, Now.AddSeconds(secondsLater), default);
        public void Dispose() { sp.Dispose(); T.Dispose(); }
    }

    private static string In(string key, Meeting m) => FakeRoomAdmin.Media(key, m.Id);

    [Fact]
    public async Task Only_the_removed_person_goes_out_also_when_they_are_alone_or_another_room_is_busy()
    {
        using var w = new World();
        var a = w.Book("Kalosi", w.Andi);
        var b = w.Book("Toraja", w.Budi);
        w.LiveKit.PutIn(In("kalosi", a), w.Org.Id.ToString(), w.Andi.Id.ToString(), w.Budi.Id.ToString(), "EG_rec");
        w.LiveKit.PutIn(In("toraja", b), w.Budi.Id.ToString());

        Assert.Equal(MeetingRemovalGuard.Alert, await w.TickAsync());

        Assert.Equal(new[] { (In("kalosi", a), w.Andi.Id.ToString()), (In("toraja", b), w.Budi.Id.ToString()) }.Order(), w.LiveKit.Removed.Order());
    }

    [Fact]
    public async Task Coming_back_with_the_old_token_puts_them_out_again()
    {
        using var w = new World();
        var m = w.Book("Kalosi", w.Andi);
        for (var i = 0; i < 3; i++)
        {
            w.LiveKit.PutIn(In("kalosi", m), w.Org.Id.ToString(), w.Andi.Id.ToString());
            await w.TickAsync(i * 0.25);
        }
        Assert.Equal(3, w.LiveKit.Removed.Count(r => r.Identity == w.Andi.Id.ToString()));
    }

    [Fact]
    public async Task Watched_until_the_last_token_ran_out_counted_from_the_last_comeback()
    {
        using var w = new World();
        var m = w.Book("Kalosi", w.Andi);
        w.LiveKit.PutIn(In("kalosi", m), w.Org.Id.ToString());
        Assert.Equal(MeetingRemovalGuard.Watching, await w.TickAsync(120));

        w.LiveKit.PutIn(In("kalosi", m), w.Andi.Id.ToString());   // back after 11 minutes, with a token renewed by then
        Assert.Equal(MeetingRemovalGuard.Alert, await w.TickAsync(11 * 60));
        w.LiveKit.PutIn(In("kalosi", m), w.Andi.Id.ToString());
        await w.TickAsync(22 * 60);
        Assert.Equal(2, w.LiveKit.Removed.Count);

        w.LiveKit.PutIn(In("kalosi", m), w.Org.Id.ToString());
        var looked = w.LiveKit.Listed.Count;
        Assert.Equal(MeetingRemovalGuard.Calm, await w.TickAsync(35 * 60));
        Assert.Equal(looked, w.LiveKit.Listed.Count);   // no token can work any more: LiveKit is left alone
    }

    [Fact]
    public async Task A_restarted_API_watches_everyone_removed_from_a_running_meeting_again()
    {
        using var w = new World();
        var m = w.Book("Kalosi", w.Andi);
        w.Memory = new(Now.AddMinutes(30));
        w.LiveKit.PutIn(In("kalosi", m), w.Andi.Id.ToString());
        await w.TickAsync(31 * 60);
        Assert.Single(w.LiveKit.Removed);
    }

    [Fact]
    public async Task Someone_invited_again_a_moment_ago_stays()
    {
        using var w = new World();
        var m = w.Book("Kalosi", w.Andi);
        w.LiveKit.PutIn(In("kalosi", m), w.Org.Id.ToString());
        await w.TickAsync();
        using (var db = w.T.Verify()) { db.MeetingRemovedAttendees.RemoveRange(db.MeetingRemovedAttendees); db.SaveChanges(); }
        w.LiveKit.PutIn(In("kalosi", m), w.Andi.Id.ToString());
        await w.TickAsync(0.25);   // the table is read again only after a second
        Assert.Empty(w.LiveKit.Removed);
    }

    [Fact]
    public async Task A_room_that_does_not_answer_does_not_protect_someone_in_another()
    {
        using var w = new World();
        var a = w.Book("Kalosi", w.Andi);
        var b = w.Book("Toraja", w.Budi);
        w.LiveKit.ThrowRooms.Add(In("kalosi", a));
        w.LiveKit.PutIn(In("toraja", b), w.Budi.Id.ToString());
        await w.TickAsync();
        Assert.Equal([(In("toraja", b), w.Budi.Id.ToString())], w.LiveKit.Removed);
    }

    [Fact]
    public async Task Switched_off_with_the_booking_worker()
    {
        using var w = new World(worker: false);
        var m = w.Book("Kalosi", w.Andi);
        w.LiveKit.PutIn(In("kalosi", m), w.Andi.Id.ToString());
        await w.TickAsync();
        Assert.Empty(w.LiveKit.Removed);
        Assert.Empty(w.LiveKit.Listed);
    }
}
