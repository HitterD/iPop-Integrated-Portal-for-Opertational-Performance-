using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Xunit.Abstractions;
using static IPop.Api.Endpoints.CalendarEndpoints;
using static IPop.Api.Endpoints.CalendarSharingEndpoints;

namespace IPop.Tests;

/// #206 Admin event types: the seed of four built-ins, what a Cuti / Sakit / Dinas luar / WFH event does to saving, to colleagues'
/// view and to Find a time, and the "on leave today · back …" lookup.
public class CalendarEventTypeTests(ITestOutputHelper output)
{
    private static readonly TimeZoneInfo Wib = ResolveTimeZone("SE Asia Standard Time");
    private static DateTime D(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime Day(int offset) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(offset), DateTimeKind.Utc);

    /// The next Monday at least a week ahead (so suggestions are never in the past and a whole working week follows).
    private static DateTime NextMonday()
    {
        var d = DateTime.UtcNow.Date.AddDays(7);
        while (d.DayOfWeek != DayOfWeek.Monday) d = d.AddDays(1);
        return DateTime.SpecifyKind(d, DateTimeKind.Utc);
    }

    private static async Task<CalendarEvent> Typed(TestDb t, Guid owner, Guid type, DateTime start, DateTime end, bool allDay = true, string? visibility = null,
        string title = "Away")
    {
        var (r, ev, _) = await CreateEventAsync(t.Db, owner, new SaveEventRequest(title, start, end, AllDay: allDay, Visibility: visibility, CustomTypeId: type), default);
        Assert.Equal(SaveResult.Ok, r);
        return ev!;
    }

    // ── Seed + migration ──

    [Fact]
    public void Seed_has_the_four_built_ins_with_the_owner_approved_rules()
    {
        using var t = new TestDb();
        var types = t.Db.CalendarEventTypes.AsNoTracking().OrderBy(x => x.SortOrder).ToList();
        Assert.Equal(["cuti", "sakit", "dinas-luar", "wfh"], types.Select(x => x.Slug));
        Assert.Equal(["Cuti", "Sakit", "Dinas luar", "WFH"], types.Select(x => x.Name));
        Assert.All(types, x => { Assert.True(x.IsBuiltIn); Assert.True(x.IsEnabled); Assert.True(CalendarEventTypes.IsIcon(x.Icon)); Assert.True(CalendarEventTypes.IsColor(x.Color)); });
        var cuti = types[0];
        Assert.Equal(("palmtree", "#e8590c"), (cuti.Icon, cuti.Color));
        Assert.True(cuti.CountsAsBusy && cuti.AutoAllDay && cuti.ShowLabelToColleagues && cuti.SetChatOnLeave);
        Assert.All(types.Skip(1), x => Assert.False(x.AutoAllDay || x.ShowLabelToColleagues || x.SetChatOnLeave));
        Assert.True(types[1].CountsAsBusy); Assert.True(types[2].CountsAsBusy); Assert.False(types[3].CountsAsBusy);
    }

    private static IReadOnlyList<MigrationOperation> UpOps(out string id)
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_CalendarEventTypes")));
        id = entry.Key;
        return migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;
    }

    [Fact]
    public void Migration_is_additive_seeds_four_rows_and_sets_null_on_delete()
    {
        var ops = UpOps(out var id);
        Assert.True(string.CompareOrdinal(id, "20261217111522_CompanyHolidaySources") > 0, id);
        Assert.All(ops, op => Assert.True(op is AddColumnOperation or CreateTableOperation or InsertDataOperation or CreateIndexOperation or AddForeignKeyOperation, op.GetType().Name));
        var col = Assert.Single(ops.OfType<AddColumnOperation>());
        Assert.Equal(("CalendarEvents", "CustomTypeId", true), (col.Table, col.Name, col.IsNullable));
        Assert.Equal("CalendarEventTypes", Assert.Single(ops.OfType<CreateTableOperation>()).Name);
        Assert.Equal(4, Assert.Single(ops.OfType<InsertDataOperation>()).Values.GetLength(0));
        Assert.Equal(ReferentialAction.SetNull, Assert.Single(ops.OfType<AddForeignKeyOperation>()).OnDelete);
        Assert.Contains(ops.OfType<CreateIndexOperation>(), i => i.Table == "CalendarEventTypes" && i.IsUnique && i.Columns.SequenceEqual(["Slug"]));
    }

    /// Runs the real migrations on a throwaway Postgres database twice (the k3s migrate Job runs on every Sync). Set IPOP_TEST_PG to
    /// a server connection string; without it the test only says it was skipped.
    [Fact]
    public async Task Migration_on_postgres_seeds_once_and_a_second_migrate_changes_nothing()
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) { output.WriteLine("SKIPPED: IPOP_TEST_PG is not set."); return; }
        var name = "cal206_mig_" + Guid.NewGuid().ToString("N")[..8];
        var opts = new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql($"{server};Database={name}").Options;
        await using var db = new IPopDbContext(opts);
        try
        {
            await db.Database.MigrateAsync();
            var edited = await db.CalendarEventTypes.FirstAsync(x => x.Slug == "cuti");
            edited.Color = "#d9480f";                    // an admin's change must survive the next migrate
            await db.SaveChangesAsync();
            await db.Database.MigrateAsync();
            db.ChangeTracker.Clear();
            Assert.Equal(4, await db.CalendarEventTypes.CountAsync());
            Assert.Equal("#d9480f", (await db.CalendarEventTypes.FirstAsync(x => x.Slug == "cuti")).Color);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    // ── Saving ──

    [Fact]
    public async Task Cuti_is_saved_all_day_even_when_the_form_sends_times()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1");
        var start = Day(3).AddHours(9);
        var ev = await Typed(t, me.Id, CalendarEventTypes.CutiId, start, start.AddHours(2), allDay: false);
        Assert.True(ev.AllDay);
        Assert.Equal(CalendarEventTypes.CutiId, ev.CustomTypeId);
        Assert.Equal(Day(3), ev.StartAt); Assert.Equal(Day(4), ev.EndAt);
        var detail = await LoadDetailAsync(t.Db, ev.Id, me.Id, default);
        Assert.Equal(("cuti", "Cuti", "palmtree"), (detail!.Type!.Slug, detail.Type.Name, detail.Type.Icon));
        Assert.Equal(CalendarEventTypes.CutiId, detail.CustomTypeId);
        // Sakit is not auto all-day: its times stay.
        var sakit = await Typed(t, me.Id, CalendarEventTypes.SakitId, start, start.AddHours(2), allDay: false);
        Assert.False(sakit.AllDay);
    }

    [Fact]
    public async Task A_type_is_only_for_a_personal_event_and_a_new_pick_must_be_enabled()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1"); var other = t.AddUser("S2");
        var start = Day(2);
        var (withPeople, _, _) = await CreateEventAsync(t.Db, me.Id, new SaveEventRequest("Trip", start, start.AddDays(1), AllDay: true,
            AttendeeIds: [other.Id], CustomTypeId: CalendarEventTypes.DinasLuarId), default);
        Assert.Equal(SaveResult.EventTypePersonal, withPeople);
        var (unknown, _, _) = await CreateEventAsync(t.Db, me.Id, new SaveEventRequest("X", start, start.AddDays(1), AllDay: true, CustomTypeId: Guid.NewGuid()), default);
        Assert.Equal(SaveResult.InvalidEventType, unknown);

        var wfh = await Typed(t, me.Id, CalendarEventTypes.WfhId, start.AddHours(1), start.AddHours(9), allDay: false);
        await t.Db.CalendarEventTypes.Where(x => x.Id == CalendarEventTypes.WfhId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        // The old event keeps its disabled type and still saves …
        var (keep, kept, _) = await UpdateEventAsync(t.Db, wfh.Id, me.Id, new SaveEventRequest("WFH (moved)", start.AddHours(2), start.AddHours(10), CustomTypeId: CalendarEventTypes.WfhId), default);
        Assert.Equal(SaveResult.Ok, keep);
        Assert.Equal(CalendarEventTypes.WfhId, kept!.CustomTypeId);
        // … but nobody can pick it anew.
        var (fresh, _, _) = await CreateEventAsync(t.Db, me.Id, new SaveEventRequest("WFH", start, start.AddHours(8), CustomTypeId: CalendarEventTypes.WfhId), default);
        Assert.Equal(SaveResult.InvalidEventType, fresh);
        // Clearing the type makes it a plain event again.
        var (cleared, plain, _) = await UpdateEventAsync(t.Db, wfh.Id, me.Id, new SaveEventRequest("Desk day", start.AddHours(2), start.AddHours(10)), default);
        Assert.Equal(SaveResult.Ok, cleared);
        Assert.Null(plain!.CustomTypeId);
    }

    [Fact]
    public async Task The_owners_feed_carries_the_type_of_each_event()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1");
        await Typed(t, me.Id, CalendarEventTypes.CutiId, Day(2), Day(3), title: "Family trip");
        var feed = await BuildFeedAsync(t.Db, me.Id, Day(0), Day(10), FeedAccess.All, default);
        var item = Assert.Single(feed, i => i.Source == "personal");
        Assert.Equal("Family trip", item.Title);
        Assert.Equal(("cuti", "#e8590c"), (item.Type!.Slug, item.Type.Color));
    }

    // ── Colleagues ──

    [Fact]
    public async Task Colleagues_see_Cuti_by_name_but_Private_Cuti_and_Sakit_stay_Busy_and_WFH_is_free()
    {
        using var t = new TestDb();
        var owner = t.AddUser("S1"); var viewer = t.AddUser("S2");
        await Typed(t, owner.Id, CalendarEventTypes.CutiId, Day(2), Day(4), title: "Bali with family");
        await Typed(t, owner.Id, CalendarEventTypes.CutiId, Day(6), Day(7), visibility: "private", title: "Secret leave");
        await Typed(t, owner.Id, CalendarEventTypes.SakitId, Day(8), Day(9), title: "Flu");
        await Typed(t, owner.Id, CalendarEventTypes.DinasLuarId, Day(9), Day(10), title: "Plant visit");
        await Typed(t, owner.Id, CalendarEventTypes.WfhId, Day(5).AddHours(2), Day(5).AddHours(10), allDay: false, title: "WFH");

        var items = await BuildPeopleAsync(t.Db, viewer.Id, [owner.Id], Day(1), Day(12), default);
        Assert.Equal(4, items.Count);                                   // WFH is free: not a block at all
        var cuti = items[0];
        Assert.Equal("Cuti", cuti.Type!.Name);
        Assert.Null(cuti.Title); Assert.Null(cuti.Location);             // the private title never leaks
        Assert.All(items.Skip(1), i => { Assert.Null(i.Type); Assert.Null(i.Title); });
        Assert.Equal("private", items[1].Visibility);

        var preview = await BuildPreviewAsync(t.Db, owner.Id, null, Day(1), Day(12), default);
        Assert.Equal("Cuti", preview[0].TheySee);
        Assert.Null(preview[1].TheySee);
        Assert.Null(preview[2].TheySee);
    }

    [Fact]
    public async Task Someone_with_titles_access_sees_the_title_and_the_type()
    {
        using var t = new TestDb();
        var owner = t.AddUser("S1"); var viewer = t.AddUser("S2");
        await Typed(t, owner.Id, CalendarEventTypes.SakitId, Day(2), Day(3), title: "Dentist");
        await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, owner.Id, "S2", DelegateLevel.Titles, owner.Id, default);
        var item = Assert.Single(await BuildPeopleAsync(t.Db, viewer.Id, [owner.Id], Day(1), Day(5), default));
        Assert.Equal("Dentist", item.Title);
        Assert.Equal("Sakit", item.Type!.Name);
    }

    // ── Find a time ──

    [Fact]
    public async Task Cuti_blocks_Find_a_time_for_its_days_but_WFH_does_not()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1"); var rina = t.AddUser("S2"); var budi = t.AddUser("S3");
        var mon = NextMonday();
        // Rina: Cuti Mon–Wed. Budi: WFH all Monday (timed) — still free for meetings.
        await Typed(t, rina.Id, CalendarEventTypes.CutiId, mon, mon.AddDays(3), title: "Bali");
        await Typed(t, budi.Id, CalendarEventTypes.WfhId, mon.AddHours(0), mon.AddHours(11), allDay: false);

        var withRina = await BuildFreeBusyAsync(t.Db, me.Id, [me.Id, rina.Id], mon, mon.AddDays(5), 60, Wib, DateTime.UtcNow, default, null, CalendarSharingTests.NikKeys(me, rina));
        var first = TimeZoneInfo.ConvertTimeFromUtc(withRina.Suggestions[0], Wib);
        Assert.Equal(mon.AddDays(3).Date, first.Date);                  // Thursday: Mon–Wed are skipped
        var band = Assert.Single(withRina.Lanes.Single(l => l.Nik == "S2").Blocks);
        Assert.Equal("Cuti", band.Type!.Name);
        Assert.Equal(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(mon, DateTimeKind.Unspecified), Wib), band.StartAt);

        var withBudi = await BuildFreeBusyAsync(t.Db, me.Id, [me.Id, budi.Id], mon, mon.AddDays(5), 60, Wib, DateTime.UtcNow, default, null, CalendarSharingTests.NikKeys(me, budi));
        Assert.Equal(mon.Date, TimeZoneInfo.ConvertTimeFromUtc(withBudi.Suggestions[0], Wib).Date);
        Assert.Empty(withBudi.Lanes.Single(l => l.Nik == "S3").Blocks);
    }

    [Fact]
    public async Task Sakit_blocks_Find_a_time_but_shows_only_Busy_and_plain_all_day_events_still_do_not_block()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1"); var rina = t.AddUser("S2");
        var mon = NextMonday();
        await Typed(t, rina.Id, CalendarEventTypes.SakitId, mon, mon.AddDays(1), title: "Flu");
        await CreateEventAsync(t.Db, rina.Id, new SaveEventRequest("Birthday", mon.AddDays(1), mon.AddDays(2), AllDay: true), default);
        var fb = await BuildFreeBusyAsync(t.Db, me.Id, [me.Id, rina.Id], mon, mon.AddDays(5), 60, Wib, DateTime.UtcNow, default, null, CalendarSharingTests.NikKeys(me, rina));
        Assert.Equal(mon.AddDays(1).Date, TimeZoneInfo.ConvertTimeFromUtc(fb.Suggestions[0], Wib).Date);
        var block = Assert.Single(fb.Lanes.Single(l => l.Nik == "S2").Blocks);
        Assert.Null(block.Type);                                         // Sakit's label stays hidden
    }

    // ── On leave today ──

    [Fact]
    public async Task Leave_lookup_uses_the_users_time_zone_and_skips_the_weekend_for_back_on()
    {
        using var t = new TestDb();
        var wib = t.AddUser("S1"); wib.TimeZoneId = "SE Asia Standard Time";
        var utc = t.AddUser("S2"); utc.TimeZoneId = "UTC";
        t.Db.SaveChanges();
        // Cuti Thu 17 – Fri 18 Dec 2026 for both. 16 Dec 18:00 UTC is already Thu 17 Dec 01:00 in WIB, still Wed 16 in UTC.
        foreach (var u in new[] { wib, utc })
            t.Db.CalendarEvents.Add(new CalendarEvent { Id = Guid.NewGuid(), Title = "Bali", OwnerId = u.Id, StartAt = D(2026, 12, 17), EndAt = D(2026, 12, 19),
                AllDay = true, CustomTypeId = CalendarEventTypes.CutiId, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        var now = new DateTime(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc);
        var status = await CalendarLeaveLookup.ComputeAsync(t.Db, [wib.Id, utc.Id], now, default);
        var s1 = status[wib.Id];
        Assert.True(s1.OnLeave);
        Assert.Equal((new DateOnly(2026, 12, 17), new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21)), (s1.From, s1.Until, s1.BackOn));
        Assert.Equal(("Cuti", "palmtree", true), (s1.TypeName, s1.Icon, s1.ShowLabel));
        Assert.False(status[utc.Id].OnLeave);
    }

    [Fact]
    public async Task Leave_runs_join_across_a_weekend_and_a_holiday_and_ignore_private_and_non_leave_types()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1"); me.TimeZoneId = "SE Asia Standard Time";
        var other = t.AddUser("S2"); other.TimeZoneId = "SE Asia Standard Time";
        t.Db.SaveChanges();
        void Add(Guid owner, Guid type, DateTime from, DateTime to, string vis = "busy") => t.Db.CalendarEvents.Add(new CalendarEvent
        {
            Id = Guid.NewGuid(), Title = "x", OwnerId = owner, StartAt = from, EndAt = to, AllDay = true, CustomTypeId = type, Visibility = vis, CreatedAt = DateTime.UtcNow,
        });
        Add(me.Id, CalendarEventTypes.CutiId, D(2026, 12, 17), D(2026, 12, 19));      // Thu–Fri
        Add(me.Id, CalendarEventTypes.CutiId, D(2026, 12, 21), D(2026, 12, 24));      // Mon–Wed after the weekend
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 24), Title = "Cuti bersama", Kind = "cuti", CreatedAt = DateTime.UtcNow });
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 25), Title = "Natal", Kind = "national", CreatedAt = DateTime.UtcNow });
        Add(other.Id, CalendarEventTypes.CutiId, D(2026, 12, 17), D(2026, 12, 18), "private");
        Add(other.Id, CalendarEventTypes.SakitId, D(2026, 12, 17), D(2026, 12, 18));
        t.Db.SaveChanges();
        var now = new DateTime(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);
        var status = await CalendarLeaveLookup.ComputeAsync(t.Db, [me.Id, other.Id], now, default);
        Assert.Equal(new DateOnly(2026, 12, 23), status[me.Id].Until);
        Assert.Equal(new DateOnly(2026, 12, 28), status[me.Id].BackOn);    // 24 cuti bersama, 25 Natal, 26–27 weekend
        Assert.False(status[other.Id].OnLeave);
    }

    [Fact]
    public async Task Leave_service_caches_per_user_for_a_minute()
    {
        using var t = new TestDb();
        var me = t.AddUser("S1");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var svc = new CalendarLeaveLookup(t.Db, cache);
        Assert.False((await svc.GetAsync(me.Id, default)).OnLeave);
        await Typed(t, me.Id, CalendarEventTypes.CutiId, Day(-1), Day(2));
        Assert.False((await svc.GetAsync(me.Id, default)).OnLeave);         // still the cached answer
        var fresh = new CalendarLeaveLookup(t.Db, new MemoryCache(new MemoryCacheOptions()));
        Assert.True((await fresh.GetAsync(me.Id, default)).OnLeave);
    }

    [Fact]
    public async Task Person_page_says_on_leave_and_when_they_are_back()
    {
        using var t = new TestDb();
        var owner = t.AddUser("S1"); var viewer = t.AddUser("S2");
        await Typed(t, owner.Id, CalendarEventTypes.CutiId, Day(-1), Day(2));
        var p = await LoadPersonAsync(t.Db, viewer.Id, "S1", default);
        Assert.NotNull(p!.Leave);
        Assert.Equal("Cuti", p.Leave!.Name);
        Assert.True(p.Leave.BackOn >= DateOnly.FromDateTime(Day(2)));
    }
}
