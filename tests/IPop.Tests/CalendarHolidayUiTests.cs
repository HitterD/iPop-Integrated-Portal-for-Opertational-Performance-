using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Web.Components.Admin;
using IPop.Web.Components.Calendar;
using IPop.Web.Components.Phone.Calendar;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CalendarPage = IPop.Web.Pages.Calendar;

namespace IPop.Tests;

/// BIGIS #196 UI: Admin → Holidays (B2), Settings › General › Holidays (B1) as the very setting of the rail's checkbox, red labels with a
/// softer cuti bersama, and the phone week strip + "All day" row (B3).
public class CalendarHolidayUiTests
{
    private static readonly Guid Spj = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly int Year = DateTime.Today.Year;

    private static AdminHolidayRow Row(string title, int month, int day, string kind, string source, bool hidden = false, Guid? site = null, string? siteName = null, string? by = null) =>
        new(Guid.NewGuid(), new DateTime(Year, month, day), title, kind, source, hidden, site, siteName, by);

    private sealed class AdminApi : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Writes { get; } = [];
        public AdminHolidayPage Page { get; set; } = new(Year,
        [
            Row("Tahun Baru", 1, 1, "national", "google"),
            Row("Cuti Bersama Idul Fitri", 3, 23, "cuti", "google", hidden: true),
            Row("Cuti Bersama Natal", 12, 24, "cuti", "google"),
            Row("Hari Raya Natal", 12, 25, "national", "google"),
            Row("Tutup buku akhir tahun", 12, 31, "company", "manual", site: Spj, siteName: "Sepanjang", by: "Bagastyo Admin"),
        ], new AdminHolidaySync(DateTime.UtcNow, DateTime.UtcNow, null, 4), [new AdminHolidaySite(Spj, "Sepanjang")]);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method != HttpMethod.Get) Writes.Add((req.Method.Method, path + req.RequestUri.Query, req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct)));
            if (path.EndsWith("/hide")) Page = Page with { Holidays = Page.Holidays.Select(h => path.Contains(h.Id.ToString()) ? h with { IsHidden = true } : h).ToList() };
            if (path.EndsWith("/show")) Page = Page with { Holidays = Page.Holidays.Select(h => path.Contains(h.Id.ToString()) ? h with { IsHidden = false } : h).ToList() };
            if (path.EndsWith("/sync")) Page = Page with { Sync = Page.Sync with { LastAttemptAt = DateTime.UtcNow.AddMinutes(1), LastError = "Google answered 503." } };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Page) };
        }
    }

    private static BunitContext Context(HttpMessageHandler api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    [Fact]
    public void Admin_shows_the_google_source_filters_with_counts_and_row_badges()
    {
        using var ctx = Context(new AdminApi());
        var cut = ctx.Render<AdminHolidays>();
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".adm-hol-row").Count));
        Assert.Contains("Hari libur di Indonesia", cut.Find(".hol-src-card").TextContent);
        Assert.Contains("Up to date", cut.Find(".hol-ok").TextContent);
        Assert.Contains("Sync now", cut.Find(".hol-src-row .cal-btn").TextContent);
        Assert.Equal(["All 5", "National 2", "Cuti bersama 2", "Company 1", "Hidden 1"],
            cut.FindAll(".hol-filter .cal-seg-item").Select(b => string.Join(' ', b.TextContent.Split(' ', StringSplitOptions.RemoveEmptyEntries))));
        Assert.Contains("2 national holidays, 1 cuti bersama, 1 company day in", cut.Find(".adm-summary").TextContent);
        var company = cut.FindAll(".adm-hol-row").Single(r => r.TextContent.Contains("Tutup buku"));
        Assert.Contains("Sepanjang only", company.TextContent);
        Assert.Contains("Added by Bagastyo", company.TextContent);
        Assert.NotNull(company.QuerySelector("[aria-label='Remove Tutup buku akhir tahun']"));
        var hidden = cut.FindAll(".adm-hol-row").Single(r => r.ClassList.Contains("is-hidden"));
        Assert.Contains("Hidden from everyone", hidden.TextContent);
        Assert.Contains("Show again", hidden.TextContent);
        Assert.Contains("Google", cut.FindAll(".adm-hol-row").Single(r => r.TextContent.Contains("Hari Raya Natal")).TextContent);

        cut.FindAll(".hol-filter .cal-seg-item").Single(b => b.TextContent.StartsWith("Cuti")).Click();
        Assert.Equal(["Cuti Bersama Idul Fitri", "Cuti Bersama Natal"], cut.FindAll(".adm-hol-row .adm-hol-t b").Select(b => b.TextContent));
        cut.FindAll(".hol-filter .cal-seg-item").Single(b => b.TextContent.StartsWith("Hidden")).Click();
        Assert.Equal(["Cuti Bersama Idul Fitri"], cut.FindAll(".adm-hol-row .adm-hol-t b").Select(b => b.TextContent));
    }

    [Fact]
    public void Admin_adds_a_company_day_for_one_site_and_hides_shows_and_syncs()
    {
        var api = new AdminApi();
        using var ctx = Context(api);
        var cut = ctx.Render<AdminHolidays>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".adm-hol-site option[value='" + Spj + "']")));
        Assert.Equal("All sites", cut.Find(".adm-hol-site option").TextContent);
        cut.Find(".adm-hol-name").Input("Tutup buku");
        cut.Find(".adm-hol-site").Change(Spj.ToString());
        cut.Find(".adm-hol-form .btn-sm").Click();
        cut.WaitForAssertion(() => Assert.Single(api.Writes));
        var add = JsonSerializer.Deserialize<JsonElement>(api.Writes[0].Body);
        Assert.Equal(("POST", "/api/admin/calendar/holidays/"), (api.Writes[0].Method, api.Writes[0].Path));
        Assert.Equal(("Tutup buku", "company", Spj.ToString()), (add.GetProperty("title").GetString(), add.GetProperty("kind").GetString(), add.GetProperty("siteId").GetString()));

        var natal = api.Page.Holidays.Single(h => h.Title == "Hari Raya Natal");
        cut.Find($"[aria-label='Hide Hari Raya Natal']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[aria-label='Show Hari Raya Natal again']")));
        Assert.Equal($"/api/admin/calendar/holidays/{natal.Id}/hide", api.Writes[^1].Path);
        cut.Find("[aria-label='Show Hari Raya Natal again']").Click();
        cut.WaitForAssertion(() => Assert.Equal($"/api/admin/calendar/holidays/{natal.Id}/show", api.Writes[^1].Path));

        cut.Find(".hol-src-row .cal-btn").Click();
        cut.WaitForAssertion(() => Assert.Contains("Sync failed", cut.Find(".hol-bad").TextContent));
        Assert.StartsWith("/api/admin/calendar/holidays/sync?year=", api.Writes[^1].Path);
        Assert.Contains("Google answered 503. Everyone still sees the holidays saved before.", cut.Find(".hol-err").TextContent);
    }

    [Fact]
    public void Admin_text_helpers_count_and_word_things_right()
    {
        var rows = new AdminApi().Page.Holidays;
        Assert.Equal(5, AdminHolidayText.Count(rows, "all"));
        Assert.Equal("Cuti Bersama Natal", AdminHolidayText.Next(rows, new DateTime(Year, 12, 20))!.Title);
        Assert.Equal($"No holidays in {Year}", AdminHolidayText.Summary([], Year));
        var now = new DateTime(2026, 12, 17, 9, 0, 0);
        Assert.Equal("not synced yet", AdminHolidayText.SyncedLine(new(null, null, null, 0), now));
        Assert.True(AdminHolidayText.Failed(new(DateTime.UtcNow, DateTime.UtcNow.AddDays(-1), "x", 3)));
        Assert.False(AdminHolidayText.Failed(new(DateTime.UtcNow, DateTime.UtcNow, null, 3)));
    }

    // ── B1: Settings › General › Holidays ──

    private sealed class HolidayList(params object[] days) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(req.RequestUri!.Query.Contains($"year={DateTime.Today.Year}") ? days : Array.Empty<object>()),
            });
    }

    [Fact]
    public void Settings_switch_shows_the_next_holiday_and_reports_the_change()
    {
        var soon = DateTime.Today.AddDays(1);
        using var ctx = Context(new HolidayList(new { id = Guid.NewGuid(), date = DateTime.Today.AddDays(-3), title = "Past", kind = "national" },
            new { id = Guid.NewGuid(), date = soon, title = "Cuti Bersama Natal", kind = "cuti" }));
        bool? asked = null;
        var cut = ctx.Render<CalendarHolidaysSection>(p => p.Add(x => x.Show, true).Add(x => x.ShowChanged, v => asked = v));
        cut.WaitForAssertion(() => Assert.Contains($"Next: Cuti Bersama Natal, {soon:ddd d MMM}", cut.Find(".cs-t small").TextContent));
        var sw = cut.Find("[role=switch]");
        Assert.Equal(("true", "Show Indonesian holidays"), (sw.GetAttribute("aria-checked"), sw.GetAttribute("aria-label")));
        Assert.Empty(cut.FindAll(".cs-hol-dup"));
        sw.Click();
        Assert.False(asked);
        cut.Render(p => p.Add(x => x.Show, false).Add(x => x.GoogleCalendarName, "Holidays in Indonesia"));
        Assert.Equal("false", cut.Find("[role=switch]").GetAttribute("aria-checked"));
        Assert.Equal("Your Google calendar Holidays in Indonesia is also connected. Each holiday shows once.", cut.Find(".cs-hol-dup small").TextContent);
    }

    [Fact]
    public async Task Settings_switch_and_rail_checkbox_are_one_setting_on_by_default()
    {
        var page = new CalendarPage();
        Assert.DoesNotContain("holidays", page.hidden);           // on by default
        await page.SetShowHolidaysAsync(false);                    // Settings switch off
        Assert.Contains("holidays", page.hidden);                  // = the rail checkbox unticked
        await page.ToggleSourceAsync("holidays");                  // rail checkbox ticked again
        Assert.DoesNotContain("holidays", page.hidden);            // = the switch on again
        await page.SetShowHolidaysAsync(true);                     // no-op when already on
        Assert.DoesNotContain("holidays", page.hidden);
    }

    // ── Labels: one per day, cuti bersama softer ──

    private static CalendarPage.FeedItem Hol(string title, DateTime day, string kind = "holiday", string? ext = null) =>
        new($"h-{title}-{ext}", ext is null ? "holidays" : "ext-google", kind, title, day, day.AddDays(1), true,
            null, null, null, null, null, false, null, null, ExtKey: ext, IsHoliday: true);

    [Fact]
    public void Cuti_bersama_gets_the_soft_class_and_its_own_words_and_ipop_wins_over_a_connected_calendar()
    {
        var day = new DateTime(2026, 12, 24);
        Assert.Equal("cuti", CalendarPage.HolidayClass(Hol("Cuti Bersama Natal", day, "cuti-holiday")));
        Assert.Equal("cuti", CalendarPage.HolidayClass(Hol("Cuti Bersama Natal", day, "holiday", "ext:1:Hari libur")));
        Assert.Equal("", CalendarPage.HolidayClass(Hol("Hari Raya Natal", day)));
        Assert.Equal("Cuti bersama", CalendarPage.HolidayKindLabel(Hol("Cuti Bersama Natal", day, "cuti-holiday")));
        Assert.Equal("Company holiday", CalendarPage.HolidayKindLabel(Hol("Tutup buku", day, "company-holiday")));
        Assert.Equal("National holiday", CalendarPage.HolidayKindLabel(Hol("Hari Raya Natal", day)));
        var one = Assert.Single(CalendarPage.DistinctHolidays([Hol("Christmas Day", day, ext: "ext:1:Holidays in Indonesia"), Hol("Hari Raya Natal", day)]));
        Assert.Equal("Hari Raya Natal", one.Title);
    }

    // ── B3: phone week strip ──

    [Fact]
    public void Phone_strip_marks_holiday_days_red_and_opens_the_day_with_one_all_day_row()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var fri = new DateTime(2026, 12, 25);
        var items = new[]
        {
            Hol("Cuti Bersama Natal", fri.AddDays(-1), "cuti-holiday"),
            Hol("Hari Raya Natal", fri),
            Hol("Christmas Day", fri, ext: "ext:1:Holidays in Indonesia"),
        };
        CalendarPage.FeedItem? opened = null;
        var cut = ctx.Render<WeekStripAgenda>(p => p.Add(x => x.Anchor, fri).Add(x => x.Items, items).Add(x => x.OnOpen, i => opened = i));

        var hol = cut.FindAll(".m-calendar-day.hol").Select(b => b.GetAttribute("data-date")).ToList();
        Assert.Equal(["2026-12-24", "2026-12-25"], hol);
        Assert.Contains("cuti", cut.Find(".m-calendar-day[data-date='2026-12-24']").ClassList);
        Assert.DoesNotContain("cuti", cut.Find(".m-calendar-day[data-date='2026-12-25']").ClassList);

        var row = Assert.Single(cut.FindAll(".m-calendar-event"));
        Assert.Equal(["m-calendar-event", "src-holidays", "all-day", "hol-row"], row.ClassList.Where(c => c.Length > 0));
        Assert.Equal("All day", row.QuerySelector(".m-calendar-time")!.TextContent.Trim());
        Assert.Equal("Hari Raya Natal", row.QuerySelector("b")!.TextContent);
        Assert.Contains("National holiday", row.QuerySelector("small")!.TextContent);
        Assert.Equal("No events. Enjoy the holiday.", cut.Find(".m-calendar-empty").TextContent);
        row.Click();
        Assert.Equal("Hari Raya Natal", opened?.Title);

        cut.Render(p => p.Add(x => x.Anchor, fri.AddDays(-1)));
        var cuti = Assert.Single(cut.FindAll(".m-calendar-event.hol-row"));
        Assert.Contains("cuti", cuti.ClassList);
        Assert.Contains("Cuti bersama", cuti.TextContent);
    }
}
