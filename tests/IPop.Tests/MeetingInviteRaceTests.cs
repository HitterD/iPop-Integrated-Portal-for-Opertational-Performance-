using IPop.Api.Endpoints;
using IPop.Application.MeetingRooms;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.MeetingRooms;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using static IPop.Tests.MeetingRoomServiceTests;

namespace IPop.Tests;

/// Two people press Invite for the same colleagues at the same moment.
public class MeetingInviteRaceTests
{
    private static bool OnPostgres => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IPOP_TEST_PG"));

    /// The first save fails as Npgsql reports it: PostgresException in DbUpdateException, and that in InvalidOperationException.
    private sealed class FailSaves(int times, string state) : SaveChangesInterceptor
    {
        public int Saves { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> r, CancellationToken ct = default)
        {
            if (Saves++ < times)
                throw new InvalidOperationException("likely due to a transient failure",
                    new DbUpdateException("save failed", (Exception)new PostgresException("deadlock detected", "ERROR", "ERROR", state)));
            return base.SavingChangesAsync(e, r, ct);
        }
    }

    private static Meeting Book(TestDb t, User org, params User[] people)
    {
        var start = DateTime.UtcNow.AddMinutes(-5);
        var m = new Meeting { Id = Guid.NewGuid(), Title = "Sync", StartAt = start, EndAt = start.AddHours(1), Location = "SJA Hall · Kalosi", Kind = MeetingKind.Room,
            OrganizerId = org.Id, Status = MeetingStatus.Active, CreatedAt = DateTime.UtcNow.AddDays(-1) };
        MeetingEndpoints.SyncRoomPassword(m);
        foreach (var p in people) m.Attendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), UserId = p.Id, RsvpStatus = "accept" });
        using var db = t.Verify();
        db.Meetings.Add(m);
        db.SaveChanges();
        return m;
    }

    [Theory]
    [InlineData("40P01", 1, true)]
    [InlineData("40001", 1, true)]
    [InlineData("40P01", 2, false)]    // once, not for ever
    [InlineData("57014", 1, false)]    // any other failure is not hidden
    public async Task A_deadlock_is_tried_once_more(string state, int failures, bool succeeds)
    {
        using var t = new TestDb();
        var (org, a, b) = (t.AddUser("O1"), t.AddUser("A1"), t.AddUser("B1"));
        var m = Book(t, org);
        var fail = new FailSaves(failures, state);
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(fail).Options);
        var invites = new MeetingInvites(db, new FakeRoomAdmin());

        if (!succeeds)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => invites.InviteAsync(org.Id, m.Id, [a.Id, b.Id], default));
            Assert.Equal(failures, fail.Saves);
            return;
        }
        var r = await invites.InviteAsync(org.Id, m.Id, [a.Id, b.Id], default);
        Assert.Equal([a.Id, b.Id], r.Invited.OrderBy(x => x == b.Id));
        Assert.Equal(2, t.Verify().MeetingAttendees.Count(x => x.MeetingId == m.Id));
    }

    /// Real PostgreSQL only (IPOP_TEST_PG); without it nothing runs. Two and four people press Invite together.
    [Theory]
    [InlineData(2, 80)]
    [InlineData(4, 25)]
    public async Task Inviting_the_same_people_together_never_fails_on_postgres(int inviters, int rounds)
    {
        if (!OnPostgres) return;
        using var t = new TestDb();
        var by = Enumerable.Range(0, inviters).Select(i => t.AddUser($"I{i}")).ToArray();
        var people = Enumerable.Range(0, 8).Select(i => t.AddUser($"P{i}").Id).ToList();
        var failed = new List<string>();
        for (var round = 0; round < rounds; round++)
        {
            var m = Book(t, by[0], by[1..]);
            var invited = await Task.WhenAll(by.Select(u => Task.Run(async () =>
            {
                await using var db = t.Verify();
                try { return (await new MeetingInvites(db, new FakeRoomAdmin()).InviteAsync(u.Id, m.Id, people, default)).Invited.Count; }
                catch (Exception e) { lock (failed) failed.Add(e.GetBaseException().Message); return 0; }
            })));
            if (failed.Count == 0) Assert.Equal(8, invited.Sum());     // each person is invited (and told) once
            Assert.Equal(8 + inviters - 1, t.Verify().MeetingAttendees.Count(x => x.MeetingId == m.Id));
        }
        Assert.True(failed.Count == 0, $"{failed.Count} of {rounds * inviters} failed: {string.Join("; ", failed.Distinct())}");
    }

    [Fact]
    public async Task Ringing_the_same_person_together_gives_one_ring_on_postgres()
    {
        if (!OnPostgres) return;
        using var t = new TestDb();
        var (org, andi, budi) = (t.AddUser("O1"), t.AddUser("A1"), t.AddUser("B1"));
        for (var round = 0; round < 15; round++)
        {
            var m = Book(t, org, andi, budi);
            var rung = await Task.WhenAll(new[] { org.Id, andi.Id }.Select(by => Task.Run(async () =>
            {
                await using var db = t.Verify();
                return await new MeetingRings(db, new FakeRoomAdmin(), new Allow(), new RoomPeopleCache()).StartAsync(m.Id, by, [budi.Id], default);
            })));
            Assert.Equal(1, rung.Sum(r => r.Count));
            Assert.Equal(1, t.Verify().MeetingRings.Count(r => r.MeetingId == m.Id));
        }
    }

    private sealed class Allow : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }
}
