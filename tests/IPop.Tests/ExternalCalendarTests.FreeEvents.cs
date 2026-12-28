using System.Globalization;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Tests;

/// Item #155: Google holiday calendars mark every event "transparency": "transparent" (Show as Free). Those used to
/// be skipped by the sync, so "Holidays in Indonesia" showed nothing. Now they are imported with IsFree = true,
/// stay on the owner's calendar on the right date, and never make the owner busy for anyone.
public partial class ExternalCalendarTests
{
    private const string HolidayCalendar = "en.indonesian#holiday@group.v.calendar.google.com";

    private static ExternalCalendarAccount AddHolidayAccount(TestDb t, Guid userId)
    {
        var a = new ExternalCalendarAccount
        {
            Id = Guid.NewGuid(), UserId = userId, Provider = ExternalCalendarProviders.Google, AccountEmail = "me@gmail.com",
            ProtectedSecret = Secrets().Protect("refresh-token"), DefaultPrivate = false,
            CalendarsJson = ExternalCalendarSync.CalendarsToJson([new(HolidayCalendar, "Holidays in Indonesia", true)]),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        t.Db.ExternalCalendarAccounts.Add(a);
        t.Db.SaveChanges();
        return a;
    }

    /// One Google events.list item, parsed by the real client.
    private static ICalEvent GoogleEvent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return HttpGoogleCalendarClient.ParseEvent(doc.RootElement)!;
    }

    private static string Date(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Holiday(string id, DateTime day, string transparency = "\"transparency\":\"transparent\",", string extra = "") =>
        $$$"""{"id":"{{{id}}}","summary":"Christmas Day",{{{transparency}}}{{{extra}}}"start":{"date":"{{{Date(day)}}}"},"end":{"date":"{{{Date(day.AddDays(1))}}}"}}""";

    [Fact]
    public void Google_holiday_json_is_transparent_all_day_and_not_skipped()
    {
        var ev = GoogleEvent("""{"id":"20261225_x","summary":"Christmas Day","transparency":"transparent","start":{"date":"2026-12-25"},"end":{"date":"2026-12-26"}}""");
        Assert.True(ev.Transparent);
        Assert.False(ev.Skip);
        Assert.True(ev.AllDay);
        Assert.Equal(new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc), ev.StartUtc);
        Assert.Equal(new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc), ev.EndUtc);
        // "opaque" and no transparency at all are Busy.
        Assert.False(GoogleEvent(Holiday("o", new DateTime(2026, 12, 25), "\"transparency\":\"opaque\",")).Transparent);
        Assert.False(GoogleEvent(Holiday("n", new DateTime(2026, 12, 25), "")).Transparent);
    }

    [Fact]
    public async Task Google_holiday_calendar_is_imported_as_free_all_day_events()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddHolidayAccount(t, me.Id);
        var day = Today.AddDays(8);
        var google = new FakeGoogle { Events = [GoogleEvent(Holiday("xmas", day))] };
        Assert.Equal(ExternalSyncOutcome.Synced, await Sync(t, google: google).SyncAsync(a.Id, default));

        var row = Assert.Single(await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).ToListAsync());
        Assert.True(row.IsFree);
        Assert.True(row.AllDay);
        Assert.Equal(day, row.StartAt);
        Assert.Equal(day.AddDays(1), row.EndAt);
        Assert.Equal(CalendarSources.Google, row.Source);
        Assert.Equal("Holidays in Indonesia", row.ExternalCalendarName);

        // On my own calendar, with a quiet "Free" cue in the subtitle and the detail drawer.
        var feed = await CalendarEndpoints.BuildFeedAsync(t.Db, me.Id, day.AddDays(-1), day.AddDays(2), CalendarEndpoints.FeedAccess.All, default);
        var item = Assert.Single(feed, i => i.EventId == row.Id);
        Assert.Equal("Google · Holidays in Indonesia · Free · Read-only", item.Subtitle);
        Assert.True(item.AllDay);
        var detail = await CalendarEndpoints.LoadDetailAsync(t.Db, row.Id, me.Id, default);
        Assert.True(detail!.External!.IsFree);
    }

    [Fact]
    public async Task Resync_follows_show_as_changes_between_free_and_busy()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddHolidayAccount(t, me.Id);
        var day = Today.AddDays(3);
        var google = new FakeGoogle { Events = [GoogleEvent(Holiday("e1", day, "\"transparency\":\"opaque\","))] };
        await Sync(t, google: google).SyncAsync(a.Id, default);
        Assert.False((await t.Verify().CalendarEvents.SingleAsync(e => e.ExternalAccountId == a.Id)).IsFree);

        google.Events = [GoogleEvent(Holiday("e1", day))];
        using (var v = t.Verify()) await new ExternalCalendarSync(v, new FakeCalDav(), google, Secrets()).SyncAsync(a.Id, default);
        var row = await t.Verify().CalendarEvents.SingleAsync(e => e.ExternalAccountId == a.Id);
        Assert.True(row.IsFree);

        google.Events = [GoogleEvent(Holiday("e1", day, ""))];
        using (var v = t.Verify()) await new ExternalCalendarSync(v, new FakeCalDav(), google, Secrets()).SyncAsync(a.Id, default);
        var again = await t.Verify().CalendarEvents.SingleAsync(e => e.ExternalAccountId == a.Id);
        Assert.False(again.IsFree);
        Assert.Equal(row.Id, again.Id);
    }

    [Fact]
    public async Task Cancelled_and_declined_events_are_still_not_imported()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddHolidayAccount(t, me.Id);
        var day = Today.AddDays(4);
        var google = new FakeGoogle
        {
            Events =
            [
                GoogleEvent(Holiday("kept", day)),
                GoogleEvent(Holiday("cancelled", day, extra: "\"status\":\"cancelled\",")),
                GoogleEvent(Holiday("declined", day, extra: "\"attendees\":[{\"email\":\"me@gmail.com\",\"self\":true,\"responseStatus\":\"declined\"}],")),
            ],
        };
        await Sync(t, google: google).SyncAsync(a.Id, default);
        var row = Assert.Single(await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).ToListAsync());
        Assert.EndsWith(":kept", row.ExternalId);
    }

    [Fact]
    public async Task Caldav_transp_transparent_all_day_is_imported_as_free()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        var day = Today.AddDays(5);
        var d = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var caldav = new FakeCalDav
        {
            Resources =
            [
                VEvent("h1", "DTSTART;VALUE=DATE:" + d, "DTEND;VALUE=DATE:" + day.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture), "Holiday", "TRANSP:TRANSPARENT\r\n"),
                VEvent("b1", "DTSTART:" + Ics(day.AddHours(2)), "DTEND:" + Ics(day.AddHours(3)), "Review", "TRANSP:OPAQUE\r\n"),
            ],
        };
        await Sync(t, caldav).SyncAsync(a.Id, default);
        var rows = await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).ToListAsync();
        var holiday = rows.Single(r => r.Title == "Holiday");
        Assert.True(holiday.IsFree);
        Assert.True(holiday.AllDay);
        Assert.False(rows.Single(r => r.Title == "Review").IsFree);
    }

    /// DB → feed → API JSON → Blazor FeedItem → the Month/Week/Day day test: a 1-day Google holiday 2026-12-25..26
    /// shows on the 25th only. All-day items are dates (UTC midnight), never converted with ToLocalTime, so a
    /// browser in Asia/Jakarta (UTC+7) does not push it onto the 26th.
    [Fact]
    public void One_day_holiday_shows_on_its_date_only_through_the_api_json()
    {
        var row = new CalendarEvent
        {
            Id = Guid.NewGuid(), Title = "Christmas Day", AllDay = true, IsFree = true, Source = CalendarSources.Google,
            StartAt = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc), EndAt = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc),
            ExternalCalendarName = "Holidays in Indonesia", ExternalAccountId = Guid.NewGuid(),
        };
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(IPop.Infrastructure.Calendar.CalendarFeedService.ConnectedItem(row), web);
        Assert.Contains("\"startAt\":\"2026-12-25T00:00:00Z\"", json);
        var item = JsonSerializer.Deserialize<CalendarPage.FeedItem>(json, web)!;

        Assert.Equal(new DateTime(2026, 12, 25), item.Start);
        Assert.Equal(new DateTime(2026, 12, 26), item.End);
        Assert.True(CalendarPage.IsAllDayLike(item));
        Assert.False(CalendarPage.OccursOn(item, new DateTime(2026, 12, 24)));
        Assert.True(CalendarPage.OccursOn(item, new DateTime(2026, 12, 25)));
        Assert.False(CalendarPage.OccursOn(item, new DateTime(2026, 12, 26)));
    }
}
