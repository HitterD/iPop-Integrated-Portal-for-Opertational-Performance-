using System.Net;
using IPop.Api.Endpoints;
using IPop.Application.Calendar;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Calendar.External;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Tests;

/// Settings v2 › Connected calendars: each calendar keeps its Google colour and its own sync status (Synced / Pending / Failed + a short
/// reason) inside CalendarsJson (no migration); the API reports the total event count; double holiday calendars are recognised; holidays
/// are flagged on the feed so the grid can show them as one red label.
public class ExternalCalendarStatusTests
{
    private static readonly IDataProtectionProvider Dp = new EphemeralDataProtectionProvider();
    private static ExternalCalendarSecrets Secrets() => new(Dp);
    private static DateTime Today => DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
    private const string Family = "family#x";

    private sealed class FakeGoogle : IGoogleCalendarClient
    {
        /// Calendar id → what reading its events does (throws when set).
        public Dictionary<string, Exception> Fail { get; } = [];
        public Dictionary<string, List<ICalEvent>> Events { get; } = [];
        public bool IsConfigured => true;
        public string AuthorizeUrl(string state, string codeChallenge) => "https://accounts.google.com/";
        public Task<(string? RefreshToken, string AccessToken)> ExchangeCodeAsync(string code, string v, CancellationToken ct) => Task.FromResult<(string?, string)>(("r", "a"));
        public Task<string> RefreshAsync(string refreshToken, CancellationToken ct) => Task.FromResult("access");
        public Task<IReadOnlyList<GoogleCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GoogleCalendarInfo>>([new("me@gmail.com", "me@gmail.com", true, "#039be5"), new(Family, "Family", false, "#0b8043")]);
        /// Calendar id → a gate its read waits on (a sync that is busy on the network); <see cref="Reading"/> fires when one is reached.
        public Dictionary<string, TaskCompletionSource> Gate { get; } = [];
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<ICalEvent>> ListEventsAsync(string accessToken, string calendarId, DateTime f, DateTime t, CancellationToken ct)
        {
            if (Gate.TryGetValue(calendarId, out var gate)) { Reading.TrySetResult(); await gate.Task; }
            return Fail.TryGetValue(calendarId, out var ex) ? throw ex : Events.GetValueOrDefault(calendarId) ?? [];
        }
        public Task RevokeAsync(string token, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NoCalDav : ICalDavClient
    {
        public Uri? BaseUrl => null;
        public Task<IReadOnlyList<CalDavCollection>> DiscoverAsync(string email, string password, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> QueryAsync(string email, string password, string href, DateTime from, DateTime to, CancellationToken ct) => throw new NotSupportedException();
    }

    private static ICalEvent Ev(string uid, DateTime start, string title = "Trip") =>
        new(uid, null, title, null, null, start, start.AddHours(1), false, false, false, false, false);

    private static ExternalCalendarAccount AddGoogle(TestDb t, Guid userId, params ExternalCalendarEntry[] calendars)
    {
        var a = new ExternalCalendarAccount
        {
            Id = Guid.NewGuid(), UserId = userId, Provider = ExternalCalendarProviders.Google, AccountEmail = "me@gmail.com",
            ProtectedSecret = Secrets().Protect("refresh"), CalendarsJson = ExternalCalendarSync.CalendarsToJson(calendars),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        t.Db.ExternalCalendarAccounts.Add(a);
        t.Db.SaveChanges();
        return a;
    }

    private static ExternalCalendarSync Sync(TestDb t, FakeGoogle g) => new(t.Db, new NoCalDav(), g, Secrets());

    // ── JSON ──

    [Fact]
    public void Calendar_json_written_before_colour_and_status_still_reads_and_empty_fields_are_not_written()
    {
        var old = ExternalCalendarSync.ParseCalendars("""[{"id":"a","name":"Personal","selected":true}]""");
        var e = Assert.Single(old);
        Assert.Null(e.Color); Assert.Null(e.Status); Assert.Null(e.Error);

        var json = ExternalCalendarSync.CalendarsToJson([new("a", "Personal", true)]);
        Assert.DoesNotContain("color", json);
        Assert.DoesNotContain("status", json);

        var full = ExternalCalendarSync.CalendarsToJson([new("b", "Family", true, "#0b8043", ExternalCalendarStatus.Failed, "Permission denied")]);
        var back = Assert.Single(ExternalCalendarSync.ParseCalendars(full));
        Assert.Equal(("#0b8043", "failed", "Permission denied"), (back.Color, back.Status, back.Error));
    }

    [Theory]
    [InlineData("#039BE5", "#039be5")]
    [InlineData("#0b8043", "#0b8043")]
    [InlineData("red", null)]
    [InlineData("#12345", null)]
    [InlineData("#12345g", null)]
    [InlineData("#fff;background:url(x)", null)]
    [InlineData(null, null)]
    public void Only_a_plain_hex_colour_from_google_is_kept(string? input, string? expected) =>
        Assert.Equal(expected, HttpGoogleCalendarClient.HexColor(input));

    // ── Sync ──

    [Fact]
    public async Task Sync_stores_the_google_colour_and_marks_every_picked_calendar_synced()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true, null, ExternalCalendarStatus.Pending), new ExternalCalendarEntry(Family, "Family", true), new ExternalCalendarEntry("off#x", "Birthdays", false));
        var google = new FakeGoogle();
        google.Events["me@gmail.com"] = [Ev("e1", Today.AddDays(2).AddHours(2))];

        Assert.Equal(ExternalSyncOutcome.Synced, await Sync(t, google).SyncAsync(a.Id, default));

        var cals = ExternalCalendarSync.Calendars(await t.Verify().ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id)).ToDictionary(c => c.Id);
        Assert.Equal(("#039be5", "synced"), (cals["me@gmail.com"].Color, cals["me@gmail.com"].Status));
        Assert.Equal(("#0b8043", "synced"), (cals[Family].Color, cals[Family].Status));
        Assert.Null(cals["off#x"].Status);
    }

    [Fact]
    public async Task One_unreadable_calendar_is_failed_with_a_reason_and_keeps_its_events_while_the_others_sync()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true), new ExternalCalendarEntry(Family, "Family", true));
        var google = new FakeGoogle();
        google.Events["me@gmail.com"] = [Ev("p1", Today.AddDays(1).AddHours(3))];
        google.Events[Family] = [Ev("f1", Today.AddDays(2).AddHours(3), "Family dinner")];
        await Sync(t, google).SyncAsync(a.Id, default);
        Assert.Equal(2, await t.Verify().CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));

        google.Fail[Family] = new HttpRequestException("403", null, HttpStatusCode.Forbidden);
        google.Events["me@gmail.com"] = [Ev("p1", Today.AddDays(1).AddHours(3)), Ev("p2", Today.AddDays(3).AddHours(3))];
        using var db2 = t.Verify();
        Assert.Equal(ExternalSyncOutcome.Synced, await new ExternalCalendarSync(db2, new NoCalDav(), google, Secrets()).SyncAsync(a.Id, default));

        using var v = t.Verify();
        var cals = ExternalCalendarSync.Calendars(await v.ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id)).ToDictionary(c => c.Id);
        Assert.Equal("synced", cals["me@gmail.com"].Status);
        Assert.Equal(("failed", "Permission denied"), (cals[Family].Status, cals[Family].Error));
        var rows = await v.CalendarEvents.Where(e => e.ExternalAccountId == a.Id).Select(e => e.Title).ToListAsync();
        Assert.Equal(3, rows.Count);                       // p1 + p2 + the Family event that could not be re-read
        Assert.Contains("Family dinner", rows);

        // The API shows it as a failed calendar with the reason, the others as synced.
        var dto = Assert.Single(await ExternalCalendarEndpoints.ListAsync(v, me.Id, default));
        var fam = dto.Calendars.Single(c => c.Id == Family);
        Assert.Equal(("failed", "Permission denied", 1), (fam.Status, fam.Error, fam.Count));
        Assert.Equal("synced", dto.Calendars.Single(c => c.Id == "me@gmail.com").Status);
    }

    [Fact]
    public async Task When_every_picked_calendar_fails_the_account_reports_failed_and_keeps_all_events()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true));
        var google = new FakeGoogle();
        google.Events["me@gmail.com"] = [Ev("p1", Today.AddDays(1).AddHours(3))];
        await Sync(t, google).SyncAsync(a.Id, default);

        google.Fail["me@gmail.com"] = new TaskCanceledException("timeout");
        using var db2 = t.Verify();
        Assert.Equal(ExternalSyncOutcome.Failed, await new ExternalCalendarSync(db2, new NoCalDav(), google, Secrets()).SyncAsync(a.Id, default));

        using var v = t.Verify();
        var acc = await v.ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id);
        Assert.NotNull(acc.LastError);
        Assert.Equal(("failed", "Network timeout"), (ExternalCalendarSync.Calendars(acc)[0].Status, ExternalCalendarSync.Calendars(acc)[0].Error));
        Assert.Equal(1, await v.CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));
    }

    [Fact]
    public void Failure_reasons_are_short_and_plain()
    {
        Assert.Equal("Permission denied", ExternalCalendarSync.FailureReason(new HttpRequestException("x", null, HttpStatusCode.Forbidden)));
        Assert.Equal("Server error", ExternalCalendarSync.FailureReason(new HttpRequestException("x", null, HttpStatusCode.BadGateway)));
        Assert.Equal("Network timeout", ExternalCalendarSync.FailureReason(new TaskCanceledException()));
        Assert.Equal("Couldn't reach server", ExternalCalendarSync.FailureReason(new HttpRequestException("down")));
    }

    // ── A pick made while a sync is reading ──

    private static async Task<(ExternalCalendarAccount Account, FakeGoogle Google, TestDb Db, User Me)> SyncedWithFamilyAsync()
    {
        var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true), new ExternalCalendarEntry(Family, "Family", true));
        var google = new FakeGoogle();
        google.Events["me@gmail.com"] = [Ev("p1", Today.AddDays(1).AddHours(3))];
        google.Events[Family] = [Ev("f1", Today.AddDays(2).AddHours(3), "Family dinner")];
        await Sync(t, google).SyncAsync(a.Id, default);
        return (a, google, t, me);
    }

    private static async Task<(string Name, bool Selected, string? Status)[]> PicksAsync(TestDb t, Guid accountId) =>
        ExternalCalendarSync.Calendars(await t.Verify().ExternalCalendarAccounts.SingleAsync(x => x.Id == accountId))
            .Select(c => (c.Name, c.Selected, c.Status)).ToArray();

    [Fact]
    public async Task Switching_a_calendar_off_while_a_sync_is_reading_waits_for_it_and_is_not_written_back()
    {
        var (a, google, t, me) = await SyncedWithFamilyAsync();
        using var _t = t;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        google.Gate[Family] = release;
        using var syncDb = t.Verify();
        var sync = new ExternalCalendarSync(syncDb, new NoCalDav(), google, Secrets()).SyncAsync(a.Id, default);
        await google.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var patchDb = t.Verify();
        var patch = ExternalCalendarEndpoints.PatchAsync(patchDb, me.Id, a.Id, new(SelectedCalendarIds: ["me@gmail.com"]), default);
        await Task.Delay(300);
        Assert.False(patch.IsCompleted);   // takes the same per-account lock as the sync

        release.SetResult();
        Assert.Equal(ExternalSyncOutcome.Synced, await sync.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True((await patch.WaitAsync(TimeSpan.FromSeconds(10))).Found);

        var picks = await PicksAsync(t, a.Id);
        Assert.Equal(("Family", false, (string?)null), picks.Single(p => p.Name == "Family"));
        Assert.Equal("synced", picks.Single(p => p.Name == "Personal").Status);
        Assert.DoesNotContain("Family dinner", await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).Select(e => e.Title).ToListAsync());
    }

    [Fact]
    public async Task A_sync_never_re_picks_or_re_imports_a_calendar_switched_off_meanwhile_even_without_the_lock()
    {
        var (a, google, t, me) = await SyncedWithFamilyAsync();
        using var _t = t;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        google.Gate[Family] = release;
        google.Events[Family] = [Ev("f1", Today.AddDays(2).AddHours(3), "Family dinner"), Ev("f2", Today.AddDays(4).AddHours(3), "Family picnic")];
        using var syncDb = t.Verify();
        var sync = new ExternalCalendarSync(syncDb, new NoCalDav(), google, Secrets()).SyncAsync(a.Id, default);
        await google.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Another writer (not taking the lock) switches Family off and removes its mirrors while the sync is still on the network.
        using (var other = t.Verify())
        {
            var acc = await other.ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id);
            acc.CalendarsJson = ExternalCalendarSync.CalendarsToJson(ExternalCalendarSync.Calendars(acc).Select(c => c.Id == Family ? c with { Selected = false, Status = null } : c));
            await other.SaveChangesAsync();
            await other.CalendarEvents.Where(e => e.ExternalAccountId == a.Id && e.Title == "Family dinner").ExecuteDeleteAsync();
        }
        release.SetResult();
        Assert.Equal(ExternalSyncOutcome.Synced, await sync.WaitAsync(TimeSpan.FromSeconds(10)));

        var picks = await PicksAsync(t, a.Id);
        Assert.Equal(("Family", false, (string?)null), picks.Single(p => p.Name == "Family"));
        Assert.Equal("synced", picks.Single(p => p.Name == "Personal").Status);
        var titles = await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).Select(e => e.Title).ToListAsync();
        Assert.DoesNotContain("Family dinner", titles);
        Assert.DoesNotContain("Family picnic", titles);
        Assert.Single(titles);
    }

    // ── API list + patch ──

    [Fact]
    public async Task List_counts_every_event_of_a_calendar_and_reports_pending_synced_and_off()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true, "#039be5"), new ExternalCalendarEntry(Family, "Family", true), new ExternalCalendarEntry("off#x", "Birthdays", false));
        var dto = Assert.Single(await ExternalCalendarEndpoints.ListAsync(t.Db, me.Id, default));
        // Never synced yet: a picked calendar is Pending, an unpicked one Off.
        Assert.Equal(["pending", "pending", "off"], dto.Calendars.Select(c => c.Status));
        Assert.Equal("#039be5", dto.Calendars[0].Color);

        var key = ExternalCalendarSync.CalendarKey("me@gmail.com");
        for (var i = 0; i < 14; i++)   // far outside "this week": still counted
            t.Db.CalendarEvents.Add(new CalendarEvent
            {
                Id = Guid.NewGuid(), OwnerId = me.Id, Title = "e" + i, Type = "kerja", Source = CalendarSources.Google, ExternalAccountId = a.Id,
                ExternalId = $"{key}:u{i}", StartAt = Today.AddDays(10 + i * 3), EndAt = Today.AddDays(10 + i * 3).AddHours(1), CreatedAt = DateTime.UtcNow,
            });
        a.LastSyncedAt = DateTime.UtcNow;   // older rows without a recorded status read as Synced once the account synced
        await t.Db.SaveChangesAsync();

        dto = Assert.Single(await ExternalCalendarEndpoints.ListAsync(t.Verify(), me.Id, default));
        Assert.Equal(14, dto.Calendars[0].Count);
        Assert.Equal(["synced", "synced", "off"], dto.Calendars.Select(c => c.Status));
    }

    [Fact]
    public async Task Picking_a_calendar_makes_it_pending_and_unpicking_clears_its_status()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true, null, ExternalCalendarStatus.Synced), new ExternalCalendarEntry(Family, "Family", false));

        await ExternalCalendarEndpoints.PatchAsync(t.Db, me.Id, a.Id, new(SelectedCalendarIds: ["me@gmail.com", Family]), default);
        var after = ExternalCalendarSync.Calendars(await t.Verify().ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id)).ToDictionary(c => c.Id);
        Assert.Equal("synced", after["me@gmail.com"].Status);   // already picked: unchanged
        Assert.Equal("pending", after[Family].Status);

        using var db2 = t.Verify();
        await ExternalCalendarEndpoints.PatchAsync(db2, me.Id, a.Id, new(SelectedCalendarIds: ["me@gmail.com"]), default);
        var last = ExternalCalendarSync.Calendars(await t.Verify().ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id)).ToDictionary(c => c.Id);
        Assert.Null(last[Family].Status);
    }

    // ── Holiday calendars + feed ──

    [Theory]
    [InlineData("id.indonesian#holiday@group.v.calendar.google.com", "Anything", true)]
    [InlineData("en.indonesian#holiday@group.v.calendar.google.com", null, true)]
    [InlineData("x", "Holidays in Indonesia", true)]
    [InlineData("x", "Hari libur di Indonesia", true)]
    [InlineData("x", "  hari libur nasional", true)]
    [InlineData("x", "Public holidays", true)]
    [InlineData("x", "Team Offsite", false)]
    [InlineData("x", "My holiday plans", false)]
    [InlineData("me@gmail.com", "Personal", false)]
    [InlineData(null, null, false)]
    public void Holiday_calendars_are_found_by_id_or_name(string? id, string? name, bool expected) =>
        Assert.Equal(expected, HolidayCalendars.IsHoliday(id, name));

    [Fact]
    public async Task Feed_flags_national_holidays_and_events_of_connected_holiday_calendars()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddGoogle(t, me.Id, new ExternalCalendarEntry("me@gmail.com", "Personal", true), new ExternalCalendarEntry("en.indonesian#holiday@group.v.calendar.google.com", "Libur", true));
        var xmas = Today.AddDays(5);
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = xmas, Title = "Christmas Day", Kind = "national", CreatedAt = DateTime.UtcNow });
        void Mirror(string calendarId, string name, string title) => t.Db.CalendarEvents.Add(new CalendarEvent
        {
            Id = Guid.NewGuid(), OwnerId = me.Id, Title = title, Type = "kerja", Source = CalendarSources.Google, ExternalAccountId = a.Id, AllDay = true,
            ExternalCalendarName = name, ExternalId = ExternalCalendarSync.ExternalIdFor(calendarId, title, null), StartAt = xmas, EndAt = xmas.AddDays(1), CreatedAt = DateTime.UtcNow,
        });
        Mirror("en.indonesian#holiday@group.v.calendar.google.com", "Libur", "Hari Natal");   // flagged by the calendar id (name alone would not match)
        Mirror("me@gmail.com", "Personal", "Dinner");                                          // an ordinary event
        Mirror("x", "Holidays in Indonesia", "Christmas Day");                                  // flagged by the calendar name
        await t.Db.SaveChangesAsync();

        var feed = await CalendarFeedService.BuildAsync(t.Db, me.Id, xmas.AddDays(-1), xmas.AddDays(2), CalendarFeedAccess.All, default);

        Assert.Equal(["Christmas Day", "Christmas Day", "Hari Natal"], feed.Where(i => i.IsHoliday).Select(i => i.Title).Order());
        Assert.False(feed.Single(i => i.Title == "Dinner").IsHoliday);
        Assert.True(feed.Single(i => i.Source == "holidays").IsHoliday);
    }

    // ── Red labels on the grid: one label per title, one calendar when two overlap ──

    private static CalendarPage.FeedItem Hol(string title, string? ext) =>
        new($"h-{title}-{ext}", ext is null ? "holidays" : "ext-google", "holiday", title, new DateTime(2026, 12, 25), new DateTime(2026, 12, 26), true,
            null, null, null, null, null, false, null, null, ExtKey: ext, IsHoliday: true);

    [Fact]
    public void Identical_holiday_titles_on_a_date_show_once_whatever_the_case_or_spaces()
    {
        var list = CalendarPage.DistinctHolidays([Hol("Christmas Day", null), Hol("  christmas day ", "ext:1:A"), Hol("CHRISTMAS DAY", "ext:1:A")]);
        var one = Assert.Single(list);
        Assert.Equal("Christmas Day", one.Title);
    }

    [Fact]
    public void Two_holiday_calendars_with_different_names_for_the_same_day_show_only_the_first_calendar()
    {
        var list = CalendarPage.DistinctHolidays([Hol("Hari Natal", "ext:1:Hari libur di Indonesia"), Hol("Christmas Day", "ext:1:Holidays in Indonesia")]);
        Assert.Equal("Hari Natal", Assert.Single(list).Title);   // the calendar that sorts first wins; the other calendar's label is dropped

        // iPop's own holiday list wins over a connected holiday calendar that sends the same day.
        Assert.Equal("Libur Nasional", Assert.Single(CalendarPage.DistinctHolidays([Hol("Libur Nasional", null), Hol("Christmas Day", "ext:1:Holidays in Indonesia")])).Title);

        // Two different holidays of the same calendar both stay.
        Assert.Equal(2, CalendarPage.DistinctHolidays([Hol("Cuti Bersama", "ext:1:A"), Hol("Hari Natal", "ext:1:A")]).Count);
    }
}
