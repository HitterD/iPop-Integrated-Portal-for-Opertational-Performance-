using System.Xml.Linq;
using IPop.Api.Endpoints;
using IPop.Core.Entities;

using IPop.Infrastructure.Calendar.External;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// #110 connected calendars: secrets at rest, the iCalendar reader (Windows TZID, all-day, free/cancelled/declined),
/// sync + reconcile, a rejected credential stopping the account and deleting its mirrors, the owner's
/// Private/Normal-only control, free/busy for others, Google OAuth state binding, SSRF guard and the ICS feed.
public partial class ExternalCalendarTests
{
    private const string Email = "bagas@kapalapi.co.id";
    private const string CalHref = "/webdav/caldav/kapalapi.co.id/bagas/b64=Q2FsZW5kYXI/";

    private static readonly IDataProtectionProvider Dp = new EphemeralDataProtectionProvider();
    private static ExternalCalendarSecrets Secrets() => new(Dp);
    private static DateTime Today => DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
    private static string Ics(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'");

    private sealed class FakeCalDav : ICalDavClient
    {
        public Uri? BaseUrl { get; init; } = new("https://mail.kapalapi.co.id/");
        public List<string> Resources { get; set; } = [];
        public bool Reject { get; set; }
        public IReadOnlyList<CalDavCollection> Collections { get; set; } =
            [new(CalHref, "Calendar", true), new("/webdav/caldav/kapalapi.co.id/bagas/b64=VGFza3M/", "Tasks", false)];
        public int Queries { get; private set; }

        public Task<IReadOnlyList<CalDavCollection>> DiscoverAsync(string email, string password, CancellationToken ct) =>
            Reject ? throw new ExternalAuthException("App Password rejected (401)") : Task.FromResult(Collections);

        public Task<IReadOnlyList<string>> QueryAsync(string email, string password, string href, DateTime from, DateTime to, CancellationToken ct)
        {
            Queries++;
            if (Reject) throw new ExternalAuthException("App Password rejected (401)");
            return Task.FromResult<IReadOnlyList<string>>(Resources);
        }
    }

    private sealed class FakeGoogle : IGoogleCalendarClient
    {
        public bool Revoked { get; set; }
        public string Account { get; set; } = "me@gmail.com";
        public List<ICalEvent> Events { get; set; } = [];
        public bool IsConfigured => true;
        public string AuthorizeUrl(string state, string codeChallenge) => "https://accounts.google.com/o/oauth2/v2/auth?state=" + state;
        public Task<(string? RefreshToken, string AccessToken)> ExchangeCodeAsync(string code, string v, CancellationToken ct) => Task.FromResult<(string?, string)>(("r", "a"));
        public Task<string> RefreshAsync(string refreshToken, CancellationToken ct) =>
            Revoked ? throw new ExternalAuthException("Google access was revoked or expired (invalid_grant)") : Task.FromResult("access");
        public Task<IReadOnlyList<GoogleCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GoogleCalendarInfo>>([new(Account, Account, true), new("family#x", "Family", false)]);
        public Task<IReadOnlyList<ICalEvent>> ListEventsAsync(string accessToken, string calendarId, DateTime f, DateTime t, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ICalEvent>>(Events);
        public Task RevokeAsync(string token, CancellationToken ct) => Task.CompletedTask;
    }

    private static string VEvent(string uid, string start, string end, string summary = "Supplier call", string extra = "") =>
        $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//MDaemon Technologies Ltd//MDaemon 26.5.0\r\nBEGIN:VEVENT\r\nUID:{uid}\r\n{start}\r\n{end}\r\nSUMMARY:{summary}\r\n{extra}END:VEVENT\r\nEND:VCALENDAR\r\n";

    private static ExternalCalendarAccount AddAccount(TestDb t, Guid userId, string provider = ExternalCalendarProviders.Mdaemon, bool defaultPrivate = true)
    {
        var calId = provider == ExternalCalendarProviders.Google ? "me@gmail.com" : CalHref;
        var a = new ExternalCalendarAccount
        {
            Id = Guid.NewGuid(), UserId = userId, Provider = provider, AccountEmail = provider == ExternalCalendarProviders.Google ? "me@gmail.com" : Email,
            ProtectedSecret = Secrets().Protect("secret-app-password"), DefaultPrivate = defaultPrivate,
            CalendarsJson = ExternalCalendarSync.CalendarsToJson([new(calId, provider == ExternalCalendarProviders.Google ? "Personal" : "Calendar", true)]),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        t.Db.ExternalCalendarAccounts.Add(a);
        t.Db.SaveChanges();
        return a;
    }

    private static ExternalCalendarSync Sync(TestDb t, ICalDavClient? caldav = null, IGoogleCalendarClient? google = null) =>
        new(t.Db, caldav ?? new FakeCalDav(), google ?? new FakeGoogle(), Secrets());

    // ── Secrets ──

    [Fact]
    public void App_password_is_encrypted_at_rest_with_its_own_purpose()
    {
        var protectedSecret = Secrets().Protect("abcd-efgh-ijkl");
        Assert.DoesNotContain("abcd-efgh-ijkl", protectedSecret);
        Assert.Equal("abcd-efgh-ijkl", Secrets().Unprotect(protectedSecret));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => Dp.CreateProtector("synology-credential").Unprotect(protectedSecret));
    }

    // ── iCalendar reader ──

    [Fact]
    public void Reader_maps_windows_tzid_all_day_duration_and_text()
    {
        var ics = "BEGIN:VCALENDAR\r\nBEGIN:VTIMEZONE\r\nTZID:SE Asia Standard Time\r\nBEGIN:STANDARD\r\nTZOFFSETTO:+0700\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n"
            + "BEGIN:VEVENT\r\nUID:a1\r\nDTSTART;TZID=SE Asia Standard Time:20261217T090000\r\nDTEND;TZID=\"SE Asia Standard Time\":20261217T103000\r\n"
            + "SUMMARY:Vendor\\, visit\\; Lobby\r\nLOCATION:Gedung A\r\nDESCRIPTION:Line one\\nLine \r\n two\r\nBEGIN:VALARM\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\n"
            + "BEGIN:VEVENT\r\nUID:a2\r\nDTSTART;VALUE=DATE:20261218\r\nSUMMARY:Office closed\r\nEND:VEVENT\r\n"
            + "BEGIN:VEVENT\r\nUID:a3\r\nDTSTART:20261219T020000Z\r\nDURATION:PT1H30M\r\nRECURRENCE-ID:20261219T020000Z\r\nSUMMARY:Weekly\r\nEND:VEVENT\r\n"
            + "END:VCALENDAR\r\n";
        var list = ICalendarReader.Read(ics, Email);
        Assert.Equal(3, list.Count);
        var a1 = list[0];
        Assert.Equal(new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc), a1.StartUtc);
        Assert.Equal(new DateTime(2026, 12, 17, 3, 30, 0, DateTimeKind.Utc), a1.EndUtc);
        Assert.Equal("Vendor, visit; Lobby", a1.Summary);
        Assert.Equal("Line one\nLine two", a1.Description);
        Assert.Equal("Gedung A", a1.Location);
        var a2 = list[1];
        Assert.True(a2.AllDay);
        Assert.Equal(new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc), a2.StartUtc);
        Assert.Equal(new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc), a2.EndUtc);
        Assert.Equal(TimeSpan.FromMinutes(90), list[2].EndUtc - list[2].StartUtc);
        Assert.Equal("20261219T020000Z", list[2].RecurrenceId);
    }

    [Fact]
    public void Reader_flags_free_cancelled_and_declined_by_me_only()
    {
        string E(string uid, string extra) => $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART:20261217T020000Z\r\nDTEND:20261217T030000Z\r\n{extra}END:VEVENT\r\n";
        var ics = "BEGIN:VCALENDAR\r\n" + E("free", "TRANSP:TRANSPARENT\r\n") + E("cancel", "STATUS:CANCELLED\r\n")
            + E("declined", "ATTENDEE;CN=Bagas;PARTSTAT=DECLINED:mailto:BAGAS@kapalapi.co.id\r\n")
            + E("other-declined", "ATTENDEE;PARTSTAT=DECLINED:mailto:someone@kapalapi.co.id\r\nATTENDEE;PARTSTAT=ACCEPTED:mailto:bagas@kapalapi.co.id\r\n")
            + E("busy", "TRANSP:OPAQUE\r\n") + "END:VCALENDAR\r\n";
        var list = ICalendarReader.Read(ics, Email).ToDictionary(e => e.Uid);
        // Free time is imported (IsFree), never skipped; only cancelled and declined-by-me are.
        Assert.True(list["free"].Transparent);
        Assert.False(list["free"].Skip);
        Assert.False(list["busy"].Transparent);
        Assert.True(list["cancel"].Skip);
        Assert.True(list["declined"].Skip);
        Assert.False(list["other-declined"].Skip);
        Assert.False(list["busy"].Skip);
    }

    [Fact]
    public void Unknown_tzid_falls_back_to_wib_and_floating_time_is_wib()
    {
        var local = new DateTime(2026, 12, 17, 9, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 17, 2, 0, 0), ICalendarReader.ToUtc(local, "Nowhere/Atlantis"));
        Assert.Equal(new DateTime(2026, 12, 17, 2, 0, 0), ICalendarReader.ToUtc(local, null));
        Assert.Equal(new DateTime(2026, 12, 17, 8, 0, 0), ICalendarReader.ToUtc(local, "UTC+1 custom", new Dictionary<string, TimeSpan> { ["UTC+1 custom"] = TimeSpan.FromHours(1) }));
        Assert.Equal(new DateTime(2026, 12, 17, 2, 0, 0), ICalendarReader.ToUtc(local, "Asia/Jakarta"));
    }

    [Fact]
    public void CalDav_collections_parse_and_hosts_stay_on_the_configured_server()
    {
        var xml = XDocument.Parse("""
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response><d:href>/webdav/caldav/kapalapi.co.id/bagas/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
              <d:response><d:href>/webdav/caldav/kapalapi.co.id/bagas/b64=Q2FsZW5kYXI/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Calendar</d:displayname><c:supported-calendar-component-set><c:comp name="VEVENT"/></c:supported-calendar-component-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
              <d:response><d:href>/webdav/caldav/kapalapi.co.id/bagas/b64=VGFza3M/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Tasks</d:displayname><c:supported-calendar-component-set><c:comp name="VTODO"/></c:supported-calendar-component-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
            </d:multistatus>
            """);
        var cols = HttpCalDavClient.ParseCollections(xml);
        Assert.Equal(2, cols.Count);
        Assert.True(cols.Single(c => c.Name == "Calendar").Events);
        Assert.False(cols.Single(c => c.Name == "Tasks").Events);

        var client = new HttpCalDavClient(new HttpClient(), new ExternalCalendarOptions { CalDavBase = new Uri("https://mail.kapalapi.co.id/") });
        Assert.Equal("https://mail.kapalapi.co.id/webdav/x/", client.Resolve("/webdav/x/").ToString());
        Assert.Throws<HttpRequestException>(() => client.Resolve("https://evil.example/steal"));
        Assert.Throws<HttpRequestException>(() => client.Resolve("http://mail.kapalapi.co.id/plain"));
        Assert.Throws<HttpRequestException>(() => client.Resolve("//169.254.169.254/latest"));
        Assert.Null(ExternalCalendarOptions.HttpsBase("http://mail.kapalapi.co.id"));
        Assert.Null(ExternalCalendarOptions.HttpsBase("https://user:pw@mail.kapalapi.co.id"));
        Assert.Equal("https://mail.kapalapi.co.id/", ExternalCalendarOptions.HttpsBase("https://mail.kapalapi.co.id/some/path")!.ToString());
    }

    // ── Sync ──

    [Fact]
    public async Task Sync_imports_busy_and_free_events_private_by_default()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        var start = Today.AddDays(1).AddHours(2);
        var caldav = new FakeCalDav
        {
            Resources =
            [
                VEvent("u1", "DTSTART:" + Ics(start), "DTEND:" + Ics(start.AddHours(1)), extra: "LOCATION:Lobby\r\n"),
                VEvent("u2", "DTSTART:" + Ics(start), "DTEND:" + Ics(start.AddHours(1)), "Lunch", "TRANSP:TRANSPARENT\r\n"),
                VEvent("u3", "DTSTART:" + Ics(Today.AddDays(200)), "DTEND:" + Ics(Today.AddDays(200).AddHours(1)), "Too far"),
            ],
        };
        Assert.Equal(ExternalSyncOutcome.Synced, await Sync(t, caldav).SyncAsync(a.Id, default));

        var rows = await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        var free = rows.Single(r => r.Title == "Lunch");
        Assert.True(free.IsFree);
        var row = rows.Single(r => r.Title == "Supplier call");
        Assert.False(row.IsFree);
        Assert.Equal(CalendarSources.Mdaemon, row.Source);
        Assert.Equal(CalendarVisibility.Private, row.Visibility);
        Assert.Equal("Calendar", row.ExternalCalendarName);
        Assert.Equal("Lobby", row.Location);
        Assert.Null(row.ReminderMinutes);
        Assert.StartsWith(ExternalCalendarSync.CalendarKey(CalHref) + ":u1", row.ExternalId);
        Assert.NotNull((await t.Verify().ExternalCalendarAccounts.FindAsync(a.Id))!.LastSyncedAt);
    }

    [Fact]
    public async Task Resync_removes_vanished_events_and_keeps_the_owners_visibility_choice()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(2).AddHours(2);
        var caldav = new FakeCalDav { Resources = [VEvent("keep", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1))), VEvent("gone", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(2)))] };
        await Sync(t, caldav).SyncAsync(a.Id, default);
        var keep = await t.Db.CalendarEvents.SingleAsync(e => e.ExternalId!.EndsWith(":keep"));
        Assert.Equal(SaveResultOk, await CalendarEndpoints.SetExternalVisibilityAsync(t.Db, keep.Id, me.Id, CalendarVisibility.Busy, default));

        caldav.Resources = [VEvent("keep", "DTSTART:" + Ics(s1.AddHours(1)), "DTEND:" + Ics(s1.AddHours(2)), "Moved")];
        using var t2 = t.Verify();
        await new ExternalCalendarSync(t2, caldav, new FakeGoogle(), Secrets()).SyncAsync(a.Id, default);

        var rows = await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("Moved", row.Title);
        Assert.Equal(s1.AddHours(1), row.StartAt);
        Assert.Equal(CalendarVisibility.Busy, row.Visibility);
    }

    private const CalendarEndpoints.SaveResult SaveResultOk = CalendarEndpoints.SaveResult.Ok;

    [Fact]
    public async Task Caldav_401_stops_sync_marks_invalid_and_deletes_every_mirror()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(1).AddHours(3);
        var caldav = new FakeCalDav { Resources = [VEvent("u1", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1)))] };
        await Sync(t, caldav).SyncAsync(a.Id, default);
        Assert.Equal(1, await t.Verify().CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));

        caldav.Reject = true;
        using (var db2 = t.Verify())
            Assert.Equal(ExternalSyncOutcome.Invalid, await new ExternalCalendarSync(db2, caldav, new FakeGoogle(), Secrets()).SyncAsync(a.Id, default));

        using var v = t.Verify();
        var acc = await v.ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id);
        Assert.True(acc.IsInvalid);
        Assert.NotNull(acc.InvalidatedAt);
        Assert.Equal("App Password rejected (401)", acc.LastError);
        Assert.Equal(0, await v.CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));

        // An invalid account is never tried again (no MDaemon lockout) until the user reconnects.
        var before = caldav.Queries;
        Assert.Equal(ExternalSyncOutcome.Skipped, await new ExternalCalendarSync(v, caldav, new FakeGoogle(), Secrets()).SyncAsync(a.Id, default));
        Assert.Equal(before, caldav.Queries);
    }

    [Fact]
    public async Task Google_invalid_grant_stops_sync_and_deletes_every_mirror()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id, ExternalCalendarProviders.Google);
        var s1 = Today.AddDays(3).AddHours(1);
        var google = new FakeGoogle { Events = [new ICalEvent("ev_20261219T010000Z", null, "Dentist", null, null, s1, s1.AddHours(1), false, false, false, false, false)] };
        await Sync(t, google: google).SyncAsync(a.Id, default);
        var row = await t.Verify().CalendarEvents.SingleAsync(e => e.ExternalAccountId == a.Id);
        Assert.Equal(CalendarSources.Google, row.Source);
        Assert.Equal("Personal", row.ExternalCalendarName);

        google.Revoked = true;
        using (var db2 = t.Verify())
            Assert.Equal(ExternalSyncOutcome.Invalid, await new ExternalCalendarSync(db2, new FakeCalDav(), google, Secrets()).SyncAsync(a.Id, default));
        using var v = t.Verify();
        Assert.True((await v.ExternalCalendarAccounts.SingleAsync(x => x.Id == a.Id)).IsInvalid);
        Assert.Equal(0, await v.CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));
    }

    [Fact]
    public void Google_event_json_maps_all_day_free_and_declined()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"items":[
              {"id":"a","summary":"Trip","start":{"date":"2026-12-24"},"end":{"date":"2026-12-26"}},
              {"id":"b","summary":"Gym","transparency":"transparent","start":{"dateTime":"2026-12-17T07:00:00+07:00"},"end":{"dateTime":"2026-12-17T08:00:00+07:00"}},
              {"id":"c","summary":"Party","attendees":[{"email":"me@gmail.com","self":true,"responseStatus":"declined"}],"start":{"dateTime":"2026-12-17T12:00:00Z"},"end":{"dateTime":"2026-12-17T13:00:00Z"}}
            ]}
            """);
        var items = doc.RootElement.GetProperty("items").EnumerateArray().Select(HttpGoogleCalendarClient.ParseEvent).ToList();
        Assert.True(items[0]!.AllDay);
        Assert.Equal(2, (items[0]!.EndUtc - items[0]!.StartUtc).TotalDays);
        Assert.True(items[1]!.Transparent);
        Assert.False(items[1]!.Skip);
        Assert.False(items[0]!.Transparent);
        Assert.Equal(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc), items[1]!.StartUtc);
        Assert.True(items[2]!.DeclinedByMe);
    }

    // ── Account management ──

    [Fact]
    public async Task Connect_mdaemon_checks_the_app_password_and_stores_it_encrypted()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var (rejected, none) = await ExternalCalendarEndpoints.ConnectMdaemonAsync(t.Db, new FakeCalDav { Reject = true }, Secrets(), me.Id, Email, "wrong", default);
        Assert.Equal(ExternalCalendarEndpoints.ConnectResult.Rejected, rejected);
        Assert.Null(none);
        Assert.Equal(0, await t.Db.ExternalCalendarAccounts.CountAsync());

        var (ok, account) = await ExternalCalendarEndpoints.ConnectMdaemonAsync(t.Db, new FakeCalDav(), Secrets(), me.Id, Email, "abcd-efgh", default);
        Assert.Equal(ExternalCalendarEndpoints.ConnectResult.Ok, ok);
        Assert.NotEqual("abcd-efgh", account!.ProtectedSecret);
        Assert.DoesNotContain("abcd-efgh", account.ProtectedSecret);
        Assert.Equal("abcd-efgh", Secrets().Unprotect(account.ProtectedSecret));
        var cal = Assert.Single(ExternalCalendarSync.Calendars(account));   // VTODO-only "Tasks" is not offered
        Assert.True(cal.Selected);
        Assert.Equal("Calendar", cal.Name);

        var dtos = await ExternalCalendarEndpoints.ListAsync(t.Db, me.Id, default);
        // As JSON, like the API sends it: AccountDto.ToString() prints the calendar list as only its type name.
        // Search for the whole test password: "abcd" is valid hex and can turn up in the random account Id.
        var sent = System.Text.Json.JsonSerializer.Serialize(dtos);
        Assert.Contains("\"Name\":\"Calendar\"", sent);   // the nested calendars are really in the text
        Assert.DoesNotContain("abcd-efgh", sent);
        Assert.DoesNotContain(account.ProtectedSecret, sent);
        Assert.Equal(ExternalCalendarEndpoints.ConnectResult.InvalidInput,
            (await ExternalCalendarEndpoints.ConnectMdaemonAsync(t.Db, new FakeCalDav(), Secrets(), me.Id, "not an email", "x", default)).Item1);
    }

    [Fact]
    public async Task Patch_deselect_removes_mirrors_and_default_private_moves_existing_ones()
    {
        using var t = new TestDb();
        var me = t.AddUser("100"); var other = t.AddUser("200");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(1).AddHours(2);
        await Sync(t, new FakeCalDav { Resources = [VEvent("u1", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1)))] }).SyncAsync(a.Id, default);

        Assert.False((await ExternalCalendarEndpoints.PatchAsync(t.Db, other.Id, a.Id, new(DefaultPrivate: false), default)).Found);
        await ExternalCalendarEndpoints.PatchAsync(t.Db, me.Id, a.Id, new(DefaultPrivate: false), default);
        Assert.Equal(CalendarVisibility.Busy, (await t.Verify().CalendarEvents.SingleAsync(e => e.ExternalAccountId == a.Id)).Visibility);

        using var db2 = t.Verify();
        await ExternalCalendarEndpoints.PatchAsync(db2, me.Id, a.Id, new(SelectedCalendarIds: []), default);
        Assert.Equal(0, await t.Verify().CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));
    }

    [Fact]
    public async Task Disconnect_deletes_account_and_mirrors_only_for_the_owner()
    {
        using var t = new TestDb();
        var me = t.AddUser("100"); var other = t.AddUser("200");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(1).AddHours(2);
        await Sync(t, new FakeCalDav { Resources = [VEvent("u1", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1)))] }).SyncAsync(a.Id, default);
        Assert.False(await ExternalCalendarEndpoints.DisconnectAsync(t.Db, other.Id, a.Id, default));
        Assert.True(await ExternalCalendarEndpoints.DisconnectAsync(t.Db, me.Id, a.Id, default));
        using var v = t.Verify();
        Assert.Equal(0, await v.ExternalCalendarAccounts.CountAsync());
        Assert.Equal(0, await v.CalendarEvents.CountAsync(e => e.Source == CalendarSources.Mdaemon));
    }

    // ── Mirrors in iPop: read-only, Private/Normal only, Busy for others ──

    [Fact]
    public async Task Mirror_is_read_only_only_visibility_changes_and_others_see_busy()
    {
        using var t = new TestDb();
        var me = t.AddUser("100"); var colleague = t.AddUser("200");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(1).AddHours(2);
        await Sync(t, new FakeCalDav { Resources = [VEvent("u1", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1)), "Dentist")] }).SyncAsync(a.Id, default);
        var row = await t.Db.CalendarEvents.AsNoTracking().SingleAsync(e => e.ExternalAccountId == a.Id);

        var detail = await CalendarEndpoints.LoadDetailAsync(t.Db, row.Id, me.Id, default);
        Assert.False(detail!.CanEdit);
        Assert.Equal("MDaemon · Calendar", detail.External!.Label);
        Assert.True(detail.External.CanSetPrivacy);

        Assert.Equal(CalendarEndpoints.SaveResult.Forbidden, await CalendarEndpoints.SetExternalVisibilityAsync(t.Db, row.Id, colleague.Id, "busy", default));
        Assert.Equal(CalendarEndpoints.SaveResult.External, await CalendarEndpoints.SetExternalVisibilityAsync(t.Db, row.Id, me.Id, "hidden", default));
        Assert.Null(await CalendarEndpoints.SetExternalVisibilityAsync(t.Db, Guid.NewGuid(), me.Id, "busy", default));
        var (del, _, _) = await CalendarEndpoints.DeleteEventAsync(t.Db, row.Id, me.Id, default);
        Assert.NotEqual(CalendarEndpoints.SaveResult.Ok, del);

        // Free/busy: the colleague sees a Busy block without the title (Private by default).
        var seen = await CalendarSharingEndpoints.BuildPeopleAsync(t.Db, colleague.Id, [me.Id], Today, Today.AddDays(3), default);
        var block = Assert.Single(seen);
        Assert.Null(block.Title);
        Assert.Equal(s1, block.StartAt);

        // My own feed: read-only item with source colour, badge subtitle and per-calendar key.
        var feed = await CalendarEndpoints.BuildFeedAsync(t.Db, me.Id, Today, Today.AddDays(3), CalendarEndpoints.FeedAccess.All, default);
        var item = Assert.Single(feed, i => i.EventId == row.Id);
        Assert.Equal("ext-mdaemon", item.Source);
        Assert.False(item.CanEdit);
        Assert.Equal("MDaemon · Calendar · Read-only", item.Subtitle);
        Assert.Equal($"ext:{a.Id}:Calendar", item.ExtKey);
    }

    // ── Google OAuth ──

    [Fact]
    public void Google_pending_sign_in_is_single_use_and_bound_to_the_browser()
    {
        var (state, verifier, challenge, bind) = GoogleCalendarConnectEndpoints.NewPending();
        Assert.True(state.Length >= 43 && verifier.Length == 43);
        Assert.Equal(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier))), challenge);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var user = Guid.NewGuid();
        void Put() => cache.Set("gcal-oauth:" + state, new GoogleCalendarConnectEndpoints.Pending(user, verifier, ExternalCalendarSync.Sha256Hex(bind)));
        Put();
        Assert.Null(GoogleCalendarConnectEndpoints.TakePending(cache, state, "other-browser"));
        Assert.Null(GoogleCalendarConnectEndpoints.TakePending(cache, state, bind));   // consumed by the failed try
        Put();
        Assert.Equal(user, GoogleCalendarConnectEndpoints.TakePending(cache, state, bind)!.UserId);
        Assert.Null(GoogleCalendarConnectEndpoints.TakePending(cache, state, bind));
        Assert.Null(GoogleCalendarConnectEndpoints.TakePending(cache, "unknown", bind));
    }

    [Fact]
    public async Task Google_save_picks_primary_as_personal_and_encrypts_refresh_token()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var google = new FakeGoogle();
        var calendars = await google.ListCalendarsAsync("a", default);
        Assert.Null(await GoogleCalendarConnectEndpoints.SaveAsync(t.Db, Secrets(), me.Id, "1//refresh", calendars, default));   // no row: reconnect only
        var acc = await GoogleCalendarConnectEndpoints.SaveAsync(t.Db, Secrets(), me.Id, "1//refresh", calendars, default, allowNew: true);
        Assert.Equal("me@gmail.com", acc!.AccountEmail);
        Assert.Equal("1//refresh", Secrets().Unprotect(acc.ProtectedSecret));
        var cals = ExternalCalendarSync.Calendars(acc);
        Assert.True(cals.Single(c => c.Name == "Personal").Selected);
        Assert.False(cals.Single(c => c.Name == "Family").Selected);
        Assert.False(new ExternalCalendarOptions { GoogleClientId = "id" }.GoogleConfigured);
    }

    // ── ICS feed ──

    [Fact]
    public async Task Ics_feed_stores_only_the_token_hash_and_excludes_private_and_imported_events()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var s1 = Today.AddDays(1).AddHours(2);
        void Ev(string title, string vis, string? source = null) => t.Db.CalendarEvents.Add(new CalendarEvent
        {
            Id = Guid.NewGuid(), OwnerId = me.Id, Title = title, StartAt = s1, EndAt = s1.AddHours(1), Visibility = vis, Location = "Room 2",
            Source = source, ExternalId = source is null ? null : Guid.NewGuid().ToString(), CreatedAt = DateTime.UtcNow,
        });
        Ev("Vendor meeting", CalendarVisibility.Busy);
        Ev("Dentist", CalendarVisibility.Private);
        Ev("Zoom from iDesk", CalendarVisibility.Busy, CalendarSources.IdeskZoom);
        Ev("Gmail thing", CalendarVisibility.Busy, CalendarSources.Google);
        t.Db.SaveChanges();

        var (raw, feed) = await CalendarIcsEndpoints.CreateAsync(t.Db, me.Id, default);
        Assert.True(raw.Length >= 22);   // ≥128-bit (256-bit) token
        Assert.Equal(CalendarIcsEndpoints.HashToken(raw), feed.TokenHash);
        Assert.DoesNotContain(raw, feed.TokenHash);
        Assert.False(feed.IncludeDetails);
        Assert.DoesNotContain(await t.Verify().CalendarIcsFeeds.Select(f => f.TokenHash).ToListAsync(), h => h == raw);

        var busy = await CalendarIcsEndpoints.RenderAsync(t.Db, raw, "ipop.santos.co.id", DateTime.UtcNow, default);
        Assert.NotNull(busy);
        Assert.StartsWith("BEGIN:VCALENDAR\r\n", busy);
        Assert.Equal(1, busy!.Split("BEGIN:VEVENT").Length - 1);
        Assert.Contains("SUMMARY:Busy", busy);
        Assert.DoesNotContain("Vendor", busy);
        Assert.DoesNotContain("Room 2", busy);
        Assert.DoesNotContain("Dentist", busy);
        Assert.NotNull((await t.Verify().CalendarIcsFeeds.SingleAsync()).LastFetchedAt);

        await t.Db.CalendarIcsFeeds.ExecuteUpdateAsync(s => s.SetProperty(f => f.IncludeDetails, true));
        var details = await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw, "ipop.santos.co.id", DateTime.UtcNow, default);
        Assert.Contains("SUMMARY:Vendor meeting", details);
        Assert.Contains("LOCATION:Room 2", details);
        Assert.DoesNotContain("Dentist", details);
        Assert.DoesNotContain("iDesk", details);
        Assert.DoesNotContain("Gmail", details);

        Assert.Null(await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw[..^1] + (raw[^1] == 'A' ? 'B' : 'A'), "h", DateTime.UtcNow, default));
        var (raw2, _) = await CalendarIcsEndpoints.CreateAsync(t.Verify(), me.Id, default);   // Regenerate keeps Details
        Assert.Null(await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw, "h", DateTime.UtcNow, default));
        Assert.Contains("Vendor meeting", await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw2, "h", DateTime.UtcNow, default));
        await CalendarIcsEndpoints.RevokeAsync(t.Verify(), me.Id, default);
        Assert.Null(await CalendarIcsEndpoints.RenderAsync(t.Verify(), raw2, "h", DateTime.UtcNow, default));
    }

    [Fact]
    public void Ics_writer_escapes_and_folds_long_lines()
    {
        var item = new CalendarIcsWriter.IcsItem("event-1", "Rapat, besar; " + new string('é', 60), new DateTime(2026, 12, 17, 2, 0, 0), new DateTime(2026, 12, 17, 3, 0, 0), false, null, "a\nb");
        var text = CalendarIcsWriter.Write([item], true, "ipop.santos.co.id", new DateTime(2026, 12, 16));
        Assert.Contains("SUMMARY:Rapat\\, besar\\; ", text);
        Assert.Contains("DESCRIPTION:a\\nb", text);
        Assert.All(text.Split("\r\n"), l => Assert.True(System.Text.Encoding.UTF8.GetByteCount(l) <= 75));
        var back = ICalendarReader.Read(text, null).Single();
        Assert.Equal("Rapat, besar; " + new string('é', 60), back.Summary);
        Assert.Equal(new DateTime(2026, 12, 17, 2, 0, 0, DateTimeKind.Utc), back.StartUtc);
    }
    // ── Web: rail rows and agenda line ──

    [Fact]
    public void Rail_rows_and_agenda_line_for_connected_calendars()
    {
        var id = Guid.NewGuid();
        var rows = IPop.Web.Models.ExternalCalendarText.Rows([
            new(id, "mdaemon", Email, [new("a", "Calendar", true, 2), new("b", "Shared", false, 0)], true, false, null, DateTime.UtcNow, null),
            new(Guid.NewGuid(), "google", "me@gmail.com", [new("me", "Personal", true, 0)], true, true, "x", null, DateTime.UtcNow),
        ]);
        Assert.Equal(["MDaemon · Calendar", "Google · Personal"], rows.Select(r => r.Label));
        Assert.Equal($"ext:{id}:Calendar", rows[0].Key);
        Assert.True(rows[1].Reconnect);
        Assert.Equal("Synced 3m ago", IPop.Web.Models.ExternalCalendarText.SyncedAgo(DateTime.UtcNow.AddMinutes(-3.2), DateTime.UtcNow));

        var item = new IPop.Web.Pages.Calendar.FeedItem("event:1", "ext-mdaemon", "mdaemon", "Vendor visit", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), false,
            null, "MDaemon · Calendar · Read-only", Guid.NewGuid(), null, null, false, "Lobby", null, "private", ExtKey: $"ext:{id}:Calendar");
        Assert.Equal("MDaemon · Calendar · Read-only · Lobby", IPop.Web.Components.Calendar.CalendarLayout.AgendaSub(item));
        Assert.Equal("M", IPop.Web.Pages.Calendar.ExtLetter(item));
    }
    // ── Review fixes: bad events, races, input hygiene ──

    [Fact]
    public async Task Extreme_or_broken_events_are_skipped_and_valid_ones_still_sync()
    {
        string E(string uid, string body) => $"BEGIN:VEVENT\r\nUID:{uid}\r\n{body}SUMMARY:{uid}\r\nEND:VEVENT\r\n";
        var ok = Today.AddDays(1).AddHours(2);
        var ics = "BEGIN:VCALENDAR\r\n"
            + E("max-date", "DTSTART;VALUE=DATE:99991231\r\n")
            + E("max-time", "DTSTART:99991231T235959Z\r\nDURATION:P99999999W\r\n")
            + E("huge-dur", $"DTSTART:{Ics(ok)}\r\nDURATION:P99999999999999999999D\r\n")
            + E("min-time", "DTSTART:00010101T000000\r\nDTEND:00010101T010000\r\n")
            + E("good", $"DTSTART:{Ics(ok)}\r\nDTEND:{Ics(ok.AddHours(1))}\r\n")
            + "END:VCALENDAR\r\n";
        var read = ICalendarReader.Read(ics, Email);
        Assert.Contains(read, e => e.Uid == "good");
        Assert.DoesNotContain(read, e => e.Uid is "max-date" or "max-time" or "min-time");
        Assert.True(read.Single(e => e.Uid == "huge-dur").EndUtc - ok <= ICalendarReader.MaxDuration);
        Assert.Equal(ICalendarReader.MaxDuration, ICalendarReader.ParseDuration("P9999999999W"));

        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        Assert.Equal(ExternalSyncOutcome.Synced, await Sync(t, new FakeCalDav { Resources = [ics] }).SyncAsync(a.Id, default));
        var titles = await t.Verify().CalendarEvents.Where(e => e.ExternalAccountId == a.Id).Select(e => e.Title).ToListAsync();
        Assert.Contains("good", titles);
        Assert.Contains("huge-dur", titles);
        Assert.Equal(2, titles.Count);
    }

    private sealed class FailOnceInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int Failures;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData e, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Failures == 0 && e.Context!.ChangeTracker.Entries<CalendarEvent>().Any(x => x.State == EntityState.Added))
            {
                Failures++;
                throw new DbUpdateException("simulated unique (OwnerId, Source, ExternalId) clash");
            }
            return base.SavingChangesAsync(e, result, ct);
        }
    }

    [Fact]
    public async Task Reconcile_conflict_is_retried_once_and_syncs_are_serialised_per_account()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var a = AddAccount(t, me.Id);
        var s1 = Today.AddDays(1).AddHours(2);
        var interceptor = new FailOnceInterceptor();
        using var db = new IPop.Infrastructure.Persistence.IPopDbContext(
            new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>(t.Options).AddInterceptors(interceptor).Options);
        var caldav = new FakeCalDav { Resources = [VEvent("u1", "DTSTART:" + Ics(s1), "DTEND:" + Ics(s1.AddHours(1)))] };
        Assert.Equal(ExternalSyncOutcome.Synced, await new ExternalCalendarSync(db, caldav, new FakeGoogle(), Secrets()).SyncAsync(a.Id, default));
        Assert.Equal(1, interceptor.Failures);
        Assert.Equal(1, await t.Verify().CalendarEvents.CountAsync(e => e.ExternalAccountId == a.Id));

        Assert.Same(ExternalCalendarSync.LockFor(a.Id), ExternalCalendarSync.LockFor(a.Id));
        Assert.NotSame(ExternalCalendarSync.LockFor(a.Id), ExternalCalendarSync.LockFor(Guid.NewGuid()));
        var gate = ExternalCalendarSync.LockFor(a.Id);
        await gate.WaitAsync();
        var pending = Sync(t, caldav).SyncAsync(a.Id, default);   // waits for the sync already running
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);
        gate.Release();
        Assert.Equal(ExternalSyncOutcome.Synced, await pending);
    }

    [Fact]
    public async Task Connect_keeps_only_the_address_and_calendars_json_fits_the_column()
    {
        using var t = new TestDb();
        var me = t.AddUser("100");
        var (ok, acc) = await ExternalCalendarEndpoints.ConnectMdaemonAsync(t.Db, new FakeCalDav(), Secrets(), me.Id, "Bagas Tyo <Bagas@kapalapi.co.id>", "pw", default);
        Assert.Equal(ExternalCalendarEndpoints.ConnectResult.Ok, ok);
        Assert.Equal("bagas@kapalapi.co.id", acc!.AccountEmail);
        var (again, same) = await ExternalCalendarEndpoints.ConnectMdaemonAsync(t.Db, new FakeCalDav(), Secrets(), me.Id, " BAGAS@KAPALAPI.CO.ID ", "pw2", default);
        Assert.Equal(acc.Id, same!.Id);   // reconnect with other casing updates the same account
        Assert.Equal(1, await t.Db.ExternalCalendarAccounts.CountAsync());

        var many = Enumerable.Range(0, 400).Select(i => new ExternalCalendarEntry($"cal-{i}-{new string('x', 60)}@group.calendar.google.com", $"Calendar {i}", i is 0 or 399)).ToList();
        var json = ExternalCalendarSync.CalendarsToJson(many);
        Assert.True(json.Length <= ExternalCalendarSync.MaxCalendarsJson);
        var kept = ExternalCalendarSync.Calendars(new ExternalCalendarAccount { Provider = "google", AccountEmail = "x", ProtectedSecret = "", CalendarsJson = json });
        Assert.Contains(kept, c => c.Name == "Calendar 399" && c.Selected);
        Assert.Contains(kept, c => c.Name == "Calendar 0");
    }
    [Fact]
    public void Ics_rate_limit_partitions_by_the_client_behind_trusted_proxies()
    {
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Notifier:TrustedProxies:0"] = "10.42.0.0/16", ["Notifier:TrustedProxies:1"] = "192.168.2.2" })
            .Build();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(cfg).BuildServiceProvider();
        Microsoft.AspNetCore.Http.DefaultHttpContext Req(string peer, string? xff)
        {
            var h = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
            h.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(peer);
            if (xff is not null) h.Request.Headers["X-Forwarded-For"] = xff;
            return h;
        }
        // Two PCs behind Zoraxy -> Traefik get their own buckets; a direct caller is keyed by its own address.
        Assert.Equal("192.168.5.10", ExternalCalendarSetup.IcsPartitionKey(Req("10.42.0.7", "192.168.5.10, 192.168.2.2")));
        Assert.Equal("192.168.5.11", ExternalCalendarSetup.IcsPartitionKey(Req("10.42.0.7", "192.168.5.11, 192.168.2.2")));
        Assert.Equal("192.168.9.9", ExternalCalendarSetup.IcsPartitionKey(Req("192.168.9.9", "1.2.3.4")));
    }
}
