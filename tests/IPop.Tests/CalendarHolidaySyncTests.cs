using System.Net;
using System.Text;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Calendar.Holidays;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// BIGIS #196: Google's public "Hari libur di Indonesia" calendar → CompanyHolidays (parse, merge with manual rows, keep hidden rows hidden,
/// never lose the cached days when Google fails).
public class CalendarHolidaySyncTests
{
    public static string Ics(params (string Uid, string Date, string Title, string Desc)[] events)
    {
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\nPRODID:-//Google Inc//Google Calendar 70.9054//EN\r\nVERSION:2.0\r\nX-WR-CALNAME:Hari libur di Indonesia\r\n");
        foreach (var (uid, date, title, desc) in events)
        {
            var end = DateTime.ParseExact(date, "yyyyMMdd", null).AddDays(1).ToString("yyyyMMdd");
            sb.Append($"BEGIN:VEVENT\r\nDTSTART;VALUE=DATE:{date}\r\nDTEND;VALUE=DATE:{end}\r\nUID:{uid}\r\nSUMMARY:{title}\r\nDESCRIPTION:{desc}\r\nTRANSP:TRANSPARENT\r\nEND:VEVENT\r\n");
        }
        return sb.Append("END:VCALENDAR\r\n").ToString();
    }

    public static readonly string Christmas = Ics(
        ("20261224_cuti@google.com", "20261224", "Cuti Bersama Natal", "Hari libur umum"),
        ("20261225_natal@google.com", "20261225", "Hari Raya Natal", "Hari libur umum"),
        ("20261222_ibu@google.com", "20261222", "Hari Ibu", "Perayaan\\nUntuk menyembunyikan perayaan, buka setelan Google Kalender"),
        ("20270101_tahunbaru@google.com", "20270101", "Tahun Baru 2027 Masehi", "Hari libur umum"));

    private sealed class Google(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer());
        }
        public static Google Ok(string body) => new(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/calendar") });
    }

    private static HolidaySyncService Service(TestDb t, HttpMessageHandler handler) =>
        new(new HttpClient(handler), t.Db, new ExternalCalendarOptions { HolidayIcsUrl = "https://calendar.test/basic.ics" }, NullLogger<HolidaySyncService>.Instance);

    private static DateTime D(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Parse_reads_national_days_and_cuti_bersama_and_skips_observances()
    {
        var list = HolidayIcs.Parse(Christmas);
        Assert.Equal(["Cuti Bersama Natal", "Hari Raya Natal", "Tahun Baru 2027 Masehi"], list.OrderBy(h => h.Date).Select(h => h.Title));
        Assert.Equal("cuti", list.Single(h => h.Title == "Cuti Bersama Natal").Kind);
        Assert.Equal("national", list.Single(h => h.Title == "Hari Raya Natal").Kind);
        Assert.Equal(D(2026, 12, 25), list.Single(h => h.Title == "Hari Raya Natal").Date);
        Assert.Equal("cuti", HolidayIcs.KindOf("Libur", "CUTI BERSAMA Idul Fitri"));
        Assert.False(HolidayIcs.LooksLikeIcs("<html>Sorry</html>"));
    }

    [Fact]
    public async Task Sync_adds_google_days_takes_over_a_matching_manual_row_and_saves_the_status()
    {
        using var t = new TestDb();
        var manual = new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 25), Title = "  hari raya natal ", Kind = "national", CreatedAt = DateTime.UtcNow };
        var company = new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 31), Title = "Tutup buku akhir tahun", Kind = "company", CreatedAt = DateTime.UtcNow };
        t.Db.CompanyHolidays.AddRange(manual, company);
        await t.Db.SaveChangesAsync();

        var result = await Service(t, Google.Ok(Christmas)).SyncAsync(default);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Added);
        var rows = await t.Verify().CompanyHolidays.AsNoTracking().OrderBy(h => h.Date).ToListAsync();
        Assert.Equal(4, rows.Count); // one Natal row, not two
        var natal = rows.Single(h => h.Date == D(2026, 12, 25));
        Assert.Equal(manual.Id, natal.Id);
        Assert.Equal(("google", "20261225_natal@google.com", "Hari Raya Natal"), (natal.Source, natal.ExternalUid, natal.Title));
        Assert.Equal("cuti", rows.Single(h => h.Date == D(2026, 12, 24)).Kind);
        Assert.Equal("manual", rows.Single(h => h.Id == company.Id).Source); // company days are never touched
        var status = await HolidaySyncService.StatusAsync(t.Verify(), default);
        Assert.NotNull(status.LastSyncedAt);
        Assert.Null(status.LastError);
        Assert.Equal(3, status.Count);
    }

    [Fact]
    public async Task A_day_the_admin_hid_stays_hidden_after_the_next_sync_and_a_second_sync_adds_nothing()
    {
        using var t = new TestDb();
        await Service(t, Google.Ok(Christmas)).SyncAsync(default);
        var cuti = await t.Db.CompanyHolidays.SingleAsync(h => h.Title == "Cuti Bersama Natal");
        cuti.IsHidden = true;
        await t.Db.SaveChangesAsync();

        var again = await Service(t, Google.Ok(Christmas)).SyncAsync(default);

        Assert.True(again.Ok);
        Assert.Equal((0, 0, 0), (again.Added, again.Updated, again.Removed));
        Assert.True((await t.Verify().CompanyHolidays.SingleAsync(h => h.Title == "Cuti Bersama Natal")).IsHidden);
        Assert.Equal(3, await t.Verify().CompanyHolidays.CountAsync());
    }

    [Fact]
    public async Task A_hidden_google_row_is_matched_by_date_and_name_when_google_changes_the_uid()
    {
        using var t = new TestDb();
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 25), Title = "Hari Raya Natal", Source = "google", ExternalUid = "old-uid", IsHidden = true, CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();
        await Service(t, Google.Ok(Christmas)).SyncAsync(default);
        var natal = await t.Verify().CompanyHolidays.SingleAsync(h => h.Date == D(2026, 12, 25));
        Assert.True(natal.IsHidden);
        Assert.Equal("20261225_natal@google.com", natal.ExternalUid);
    }

    public static TheoryData<string, HttpStatusCode, string> Failures => new()
    {
        { "http", HttpStatusCode.InternalServerError, "Google answered 500." },
        { "html", HttpStatusCode.OK, "Google did not send a calendar file." },
        { "empty", HttpStatusCode.OK, "Google's holiday calendar was empty." },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_fetch_keeps_every_cached_day_and_records_the_error(string kind, HttpStatusCode code, string error)
    {
        using var t = new TestDb();
        await Service(t, Google.Ok(Christmas)).SyncAsync(default);
        var good = await HolidaySyncService.StatusAsync(t.Verify(), default);
        var body = kind switch { "html" => "<html>Sorry</html>", "empty" => Ics(), _ => "" };

        var result = await Service(t, new Google(() => new HttpResponseMessage(code) { Content = new StringContent(body) })).SyncAsync(default);

        Assert.False(result.Ok);
        Assert.Equal(error, result.Error);
        Assert.Equal(3, await t.Verify().CompanyHolidays.CountAsync());
        var status = await HolidaySyncService.StatusAsync(t.Verify(), default);
        Assert.Equal(good.LastSyncedAt, status.LastSyncedAt);
        Assert.Equal(error, status.LastError);
        Assert.True(status.LastAttemptAt >= good.LastAttemptAt);
    }

    [Fact]
    public async Task A_network_error_or_timeout_keeps_the_cache()
    {
        using var t = new TestDb();
        await Service(t, Google.Ok(Christmas)).SyncAsync(default);
        var down = await Service(t, new Google(() => throw new HttpRequestException("down"))).SyncAsync(default);
        var slow = await Service(t, new Google(() => throw new TaskCanceledException("timeout"))).SyncAsync(default);
        Assert.Equal(("Could not reach Google.", "Google did not answer in time."), (down.Error, slow.Error));
        Assert.Equal(3, await t.Verify().CompanyHolidays.CountAsync());
    }

    [Fact]
    public async Task A_day_google_dropped_inside_the_feed_range_goes_unless_hidden()
    {
        using var t = new TestDb();
        await Service(t, Google.Ok(Christmas)).SyncAsync(default);
        var fewer = Ics(("20261224_cuti@google.com", "20261224", "Cuti Bersama Natal", "Hari libur umum"),
            ("20270101_tahunbaru@google.com", "20270101", "Tahun Baru 2027 Masehi", "Hari libur umum"));
        var result = await Service(t, Google.Ok(fewer)).SyncAsync(default);
        Assert.Equal(1, result.Removed);
        Assert.DoesNotContain(await t.Verify().CompanyHolidays.ToListAsync(), h => h.Title == "Hari Raya Natal");
    }

    [Fact]
    public void Worker_runs_when_never_synced_or_a_day_old_and_retries_hourly_after_a_failure()
    {
        var now = new DateTime(2026, 12, 17, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(HolidaySyncWorker.IsDue(HolidaySyncStatus.Never, now));
        Assert.False(HolidaySyncWorker.IsDue(new(now.AddHours(-2), now.AddHours(-2), null, 3), now));
        Assert.True(HolidaySyncWorker.IsDue(new(now.AddHours(-25), now.AddHours(-25), null, 3), now));
        Assert.False(HolidaySyncWorker.IsDue(new(now.AddMinutes(-10), now.AddHours(-30), "down", 3), now));
        Assert.True(HolidaySyncWorker.IsDue(new(now.AddHours(-1), now.AddHours(-30), "down", 3), now));
    }

    [Fact]
    public void Default_source_is_googles_public_indonesian_holiday_calendar_and_config_can_point_elsewhere()
    {
        var def = ExternalCalendarOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.Equal("https://calendar.google.com/calendar/ical/id.indonesian%23holiday%40group.v.calendar.google.com/public/basic.ics", def.HolidayIcsUrl);
        var mock = ExternalCalendarOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Calendar:HolidayIcsUrl"] = "http://127.0.0.1:9/h.ics" }).Build());
        Assert.Equal("http://127.0.0.1:9/h.ics", mock.HolidayIcsUrl);
    }
}
