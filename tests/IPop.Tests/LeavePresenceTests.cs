using IPop.Api.Endpoints;
using IPop.Api.Presence;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Core.Presence;
using IPop.Infrastructure.Calendar;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;

namespace IPop.Tests;

/// #206 part 2: presence "leave" from a Cuti-type Calendar event. The pure overlay, the time-zone boundaries of the
/// everyone-on-leave read, privacy (Private events, hidden-label types, disabled types), cache invalidation, the sweep's
/// broadcasts and the Directory list/sort/counts.
public class LeavePresenceTests
{
    private static DateTime D(int y, int m, int d, int h = 0) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = D(2026, 12, 17, 3);

    internal sealed class Clock(DateTime utc) : TimeProvider
    {
        public DateTime Utc { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => new(Utc);
    }

    internal sealed class FakeRealtime : IRealtime
    {
        public List<(string Evt, object?[] Args)> Sent { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default)
        {
            Sent.Add((evt, payload is RealtimeArgs a ? a.Values : [payload])); return Task.CompletedTask;
        }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        // Item 230 step C: legacy presenceChanged goes to the presence-legacy group instead of to all.
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) =>
            ToAllAsync(evt, payload, ct);
    }

    internal static CalendarEvent Leave(TestDb t, Guid owner, DateTime from, DateTime to, Guid? type = null, string vis = CalendarVisibility.Busy,
        bool allDay = true)
    {
        var e = new CalendarEvent { Id = Guid.NewGuid(), Title = "Leave", OwnerId = owner, StartAt = from, EndAt = to, AllDay = allDay,
            CustomTypeId = type ?? CalendarEventTypes.CutiId, Visibility = vis, CreatedAt = DateTime.UtcNow };
        t.Db.CalendarEvents.Add(e);
        t.Db.SaveChanges();
        return e;
    }

    private static User Person(TestDb t, string nik, string? tz = "SE Asia Standard Time")
    {
        var u = t.AddUser(nik); u.TimeZoneId = tz; t.Db.SaveChanges(); return u;
    }

    // ── Pure overlay ──

    [Theory]
    [InlineData("on")] [InlineData("away")] [InlineData("busy")] [InlineData("off")]
    public void Leave_beats_every_status(string status)
    {
        Assert.Equal("leave", PresenceStatus.ApplyLeave(status, onLeave: true));
        Assert.Equal(status, PresenceStatus.ApplyLeave(status, onLeave: false));
    }

    [Fact]
    public void Compute_with_leave_covers_online_idle_busy_and_offline_and_never_mutes()
    {
        Assert.Equal("leave", PresenceStatus.ComputeStatusWithLeave(Now, null, Now, false, true));               // online
        Assert.Equal("leave", PresenceStatus.ComputeStatusWithLeave(Now, null, Now, true, true));                // idle
        Assert.Equal("leave", PresenceStatus.ComputeStatusWithLeave(Now, "busy", Now, false, true));             // manual Busy
        Assert.Equal("leave", PresenceStatus.ComputeStatusWithLeave(null, null, Now, false, true));              // never seen
        Assert.Equal("leave", PresenceStatus.ComputeStatusWithLeave(Now.AddHours(-3), null, Now, false, true));  // offline
        Assert.Equal("busy", PresenceStatus.ComputeStatusWithLeave(Now, "busy", Now, false, false));
        Assert.Equal(PresenceStatus.ComputeStatus(Now, null, Now, true), PresenceStatus.ComputeStatusWithLeave(Now, null, Now, true, false));
        // v1: leave never mutes banners, sounds or ringing.
        Assert.False(PresenceStatus.IsBusy(Now, "leave", null, Now));
        Assert.True(PresenceStatus.IsBusy(Now, "busy", null, Now));
    }

    // ── Everyone on leave: time zones and boundaries ──

    [Fact]
    public async Task Leave_starts_and_ends_at_each_users_local_midnight()
    {
        using var t = new TestDb();
        var wib = Person(t, "W1");
        var utc = Person(t, "U1", "UTC");
        foreach (var u in new[] { wib, utc }) Leave(t, u.Id, D(2026, 12, 17), D(2026, 12, 19));    // Thu–Fri, all day

        async Task<(bool Wib, bool Utc)> At(DateTime now)
        {
            var all = await CalendarLeaveLookup.ComputeEveryoneAsync(t.Db, now, default);
            return (all.For(wib.Id).OnLeave, all.For(utc.Id).OnLeave);
        }
        Assert.Equal((false, false), await At(D(2026, 12, 16, 16).AddMinutes(59)));   // 23:59 Wed in WIB
        Assert.Equal((true, false), await At(D(2026, 12, 16, 17)));                   // 00:00 Thu WIB, still Wed in UTC
        Assert.Equal((true, true), await At(D(2026, 12, 17)));                        // 00:00 Thu UTC
        Assert.Equal((true, true), await At(D(2026, 12, 18, 16).AddMinutes(59)));     // 23:59 Fri WIB
        Assert.Equal((false, true), await At(D(2026, 12, 18, 17)));                   // 00:00 Sat WIB: over; Fri in UTC
        Assert.Equal((false, false), await At(D(2026, 12, 19)));                      // 00:00 Sat UTC
        var back = (await CalendarLeaveLookup.ComputeEveryoneAsync(t.Db, D(2026, 12, 17), default)).For(wib.Id).BackOn;
        Assert.Equal(new DateOnly(2026, 12, 21), back);                               // Monday, after the weekend
    }

    [Fact]
    public async Task Private_hidden_label_disabled_and_non_leave_types_never_show_leave()
    {
        using var t = new TestDb();
        var priv = Person(t, "P1"); var hidden = Person(t, "H1"); var off = Person(t, "D1"); var sick = Person(t, "S1"); var cuti = Person(t, "C1");
        var hiddenType = new CalendarEventType { Id = Guid.NewGuid(), Slug = "cuti-rahasia", Name = "Cuti rahasia", Icon = "palmtree", Color = "#e8590c",
            SetChatOnLeave = true, ShowLabelToColleagues = false, SortOrder = 9, CreatedAt = DateTime.UtcNow };
        var disabledType = new CalendarEventType { Id = Guid.NewGuid(), Slug = "cuti-lama", Name = "Cuti lama", Icon = "palmtree", Color = "#e8590c",
            SetChatOnLeave = true, ShowLabelToColleagues = true, IsEnabled = false, SortOrder = 10, CreatedAt = DateTime.UtcNow };
        t.Db.CalendarEventTypes.AddRange(hiddenType, disabledType);
        t.Db.SaveChanges();
        Leave(t, priv.Id, D(2026, 12, 16), D(2026, 12, 19), vis: CalendarVisibility.Private);
        Leave(t, hidden.Id, D(2026, 12, 16), D(2026, 12, 19), hiddenType.Id);
        Leave(t, off.Id, D(2026, 12, 16), D(2026, 12, 19), disabledType.Id);
        Leave(t, sick.Id, D(2026, 12, 16), D(2026, 12, 19), CalendarEventTypes.SakitId);
        Leave(t, cuti.Id, D(2026, 12, 16), D(2026, 12, 19));

        var all = await CalendarLeaveLookup.ComputeEveryoneAsync(t.Db, Now, default);
        Assert.Equal((false, (DateOnly?)null), all.For(priv.Id));
        Assert.True(all[hidden.Id].OnLeave);                                // on leave for the person page's own rules…
        Assert.Equal((false, (DateOnly?)null), all.For(hidden.Id));         // …but no "leave" and no back-on date for colleagues
        Assert.False(all.ContainsKey(off.Id));
        Assert.False(all.ContainsKey(sick.Id));
        Assert.Equal((true, (DateOnly?)new DateOnly(2026, 12, 21)), all.For(cuti.Id));
    }

    [Fact]
    public async Task A_hidden_label_leave_next_to_a_cuti_never_stretches_the_back_on_colleagues_see()
    {
        using var t = new TestDb();
        var me = Person(t, "A1");
        var hiddenType = new CalendarEventType { Id = Guid.NewGuid(), Slug = "cuti-pribadi", Name = "Cuti pribadi", Icon = "palmtree", Color = "#e8590c",
            SetChatOnLeave = true, ShowLabelToColleagues = false, SortOrder = 9, CreatedAt = DateTime.UtcNow };
        t.Db.CalendarEventTypes.Add(hiddenType);
        t.Db.SaveChanges();
        Leave(t, me.Id, D(2026, 12, 16), D(2026, 12, 19));                         // Cuti Wed–Fri
        Leave(t, me.Id, D(2026, 12, 21), D(2026, 12, 24), hiddenType.Id);          // hidden Mon–Wed right after the weekend

        var all = await CalendarLeaveLookup.ComputeEveryoneAsync(t.Db, Now, default);
        Assert.Equal((true, (DateOnly?)new DateOnly(2026, 12, 21)), all.For(me.Id));   // back Monday, not Thursday 24
        Assert.Equal(new DateOnly(2026, 12, 18), all[me.Id].Until);
        var person = (await CalendarLeaveLookup.ComputeAsync(t.Db, [me.Id], Now, default))[me.Id];
        Assert.Equal((new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21)), (person.Until, person.BackOn));   // person page too

        // On the hidden day itself: no "leave" for colleagues, and its own run never borrows the Cuti either.
        var hiddenDay = await CalendarLeaveLookup.ComputeEveryoneAsync(t.Db, D(2026, 12, 22, 3), default);
        Assert.Equal((false, (DateOnly?)null), hiddenDay.For(me.Id));
        Assert.Equal(new DateOnly(2026, 12, 21), hiddenDay[me.Id].From);
    }

    [Fact]
    public async Task Changed_and_deleted_leave_refresh_through_invalidate()
    {
        using var t = new TestDb();
        var me = Person(t, "M1");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new CalendarLeaveLookup(t.Db, cache, new Clock(Now));
        Assert.Empty(await svc.GetEveryoneOnLeaveAsync(default));
        var ev = Leave(t, me.Id, D(2026, 12, 16), D(2026, 12, 19));
        Assert.Empty(await svc.GetEveryoneOnLeaveAsync(default));          // cached for a minute…
        svc.Invalidate();                                                  // …until a calendar write drops it
        Assert.True((await svc.GetEveryoneOnLeaveAsync(default)).For(me.Id).OnLeave);
        Assert.True((await svc.GetAsync(me.Id, default)).OnLeave);

        // Moved to next week: not on leave today any more.
        ev.StartAt = D(2026, 12, 21); ev.EndAt = D(2026, 12, 23); t.Db.SaveChanges();
        svc.Invalidate();
        Assert.False((await svc.GetEveryoneOnLeaveAsync(default)).For(me.Id).OnLeave);

        ev.StartAt = D(2026, 12, 16); ev.EndAt = D(2026, 12, 19); t.Db.SaveChanges();
        svc.Invalidate();
        Assert.True((await svc.GetEveryoneOnLeaveAsync(default)).For(me.Id).OnLeave);
        Assert.Equal(SaveResult.Ok, (await DeleteEventAsync(t.Db, ev.Id, me.Id, default)).Item1);
        svc.Invalidate();
        Assert.False((await svc.GetEveryoneOnLeaveAsync(default)).For(me.Id).OnLeave);
        Assert.False((await svc.GetAsync(me.Id, default)).OnLeave);
    }

    [Fact]
    public void Calendar_writes_invalidate_and_kick_the_sweep_but_reads_do_not()
    {
        var leave = new CountingLeave();
        var signal = new PresenceSweepSignal();
        var sp = new ServiceCollection().AddSingleton<ICalendarLeaveService>(leave).AddSingleton(signal).BuildServiceProvider();
        foreach (var method in new[] { "GET", "HEAD", "POST", "PUT", "DELETE" })
            LeavePresence.AfterWrite(new DefaultHttpContext { RequestServices = sp, Request = { Method = method } });
        Assert.Equal(3, leave.Invalidations);
        Assert.True(signal.WaitAsync(TimeSpan.Zero, default).Result);      // kicked (once is enough)
        Assert.False(signal.WaitAsync(TimeSpan.Zero, default).Result);
    }

    private sealed class CountingLeave : ICalendarLeaveService
    {
        public int Invalidations;
        public void Invalidate() => Invalidations++;
        public Task<LeaveStatus> GetAsync(Guid userId, CancellationToken ct) => Task.FromResult(LeaveStatus.None);
        public Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetManyAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, LeaveStatus>>(new Dictionary<Guid, LeaveStatus>());
        public Task<IReadOnlyDictionary<Guid, LeaveStatus>> GetEveryoneOnLeaveAsync(CancellationToken ct) => GetManyAsync([], ct);
    }

    // ── Sweep + broadcaster ──

    [Fact]
    public async Task Sweep_broadcasts_leave_for_offline_and_busy_people_and_back_when_it_is_cancelled()
    {
        using var t = new TestDb();
        var offline = Person(t, "O1");
        var busy = Person(t, "B1"); busy.PresenceLastSeenAt = Now; busy.PresenceManualStatus = "busy"; t.Db.SaveChanges();
        var rt = new FakeRealtime();
        var presence = new PresenceBroadcaster(rt);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new CalendarLeaveLookup(t.Db, cache, new Clock(Now));

        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, Now, default);
        Assert.Empty(rt.Sent);                                              // first snapshot is silent

        var a = Leave(t, offline.Id, D(2026, 12, 16), D(2026, 12, 19));
        var b = Leave(t, busy.Id, D(2026, 12, 16), D(2026, 12, 19));
        svc.Invalidate();
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, Now, default);
        Assert.Contains(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChanged && s.Args.SequenceEqual(new object?[] { "O1", "leave" }));
        Assert.Contains(rt.Sent, s => s.Args.SequenceEqual(new object?[] { "B1", "leave" }));
        Assert.Equal(2, rt.Sent.Count(s => s.Evt == RealtimeEvents.PresenceChanged));
        // Item 230 step B: each change also goes out keyed by user id, without the NIK.
        Assert.Contains(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChangedById && s.Args.SequenceEqual(new object?[] { offline.Id, "leave" }));
        Assert.Contains(rt.Sent, s => s.Evt == RealtimeEvents.PresenceChangedById && s.Args.SequenceEqual(new object?[] { busy.Id, "leave" }));
        Assert.Equal(4, rt.Sent.Count);

        rt.Sent.Clear();
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, Now, default);
        Assert.Empty(rt.Sent);                                              // no change, no broadcast

        t.Db.CalendarEvents.RemoveRange(a, b); t.Db.SaveChanges();
        svc.Invalidate();
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, Now, default);
        Assert.Contains(rt.Sent, s => s.Args.SequenceEqual(new object?[] { "O1", "off" }));
        Assert.Contains(rt.Sent, s => s.Args.SequenceEqual(new object?[] { "B1", "busy" }));   // manual Busy is back
    }

    [Fact]
    public async Task Sweep_flips_at_local_midnight_without_a_calendar_write()
    {
        using var t = new TestDb();
        var me = Person(t, "N1");
        Leave(t, me.Id, D(2026, 12, 17), D(2026, 12, 18));                 // Thu only
        var rt = new FakeRealtime();
        var presence = new PresenceBroadcaster(rt);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var clock = new Clock(D(2026, 12, 16, 16));                        // 23:00 Wed WIB
        var svc = new CalendarLeaveLookup(t.Db, cache, clock);
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, clock.Utc, default);
        clock.Utc = D(2026, 12, 16, 17).AddSeconds(30);                    // a new UTC hour = a fresh cache key
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, clock.Utc, default);
        Assert.Equal(new object?[] { "N1", "leave" }, rt.Sent.Single(s => s.Evt == RealtimeEvents.PresenceChanged).Args);
        clock.Utc = D(2026, 12, 17, 17).AddSeconds(30);                    // 00:00 Fri WIB
        await PresenceSweepWorker.SweepOnceAsync(t.Db, svc, presence, clock.Utc, default);
        Assert.Equal(new object?[] { "N1", "off" }, rt.Sent.Last(s => s.Evt == RealtimeEvents.PresenceChanged).Args);
        Assert.Equal(new object?[] { me.Id, "off" }, rt.Sent.Last(s => s.Evt == RealtimeEvents.PresenceChangedById).Args);
    }
}
