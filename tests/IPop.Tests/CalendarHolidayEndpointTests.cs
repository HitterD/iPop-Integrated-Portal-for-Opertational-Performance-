using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Calendar;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Calendar.Holidays;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// BIGIS #196: Admin → Holidays endpoints over a loopback host (the real endpoint map), plus who sees which holiday in the feed and
/// what Find a time skips.
public class CalendarHolidayEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly TimeZoneInfo Wib = CalendarSharingEndpoints.ResolveTimeZone("SE Asia Standard Time");
    private static DateTime D(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Google : HttpMessageHandler
    {
        public string Body { get; set; } = CalendarHolidaySyncTests.Christmas;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "text/calendar") });
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t, Google google)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddScoped(sp => new HolidaySyncService(new HttpClient(google), sp.GetRequiredService<IPopDbContext>(),
            new ExternalCalendarOptions { HolidayIcsUrl = "https://calendar.test/basic.ics" }, NullLogger<HolidaySyncService>.Instance));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCalendarHolidays();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static HttpRequestMessage Req(HttpMethod m, string path, string nik, bool admin = false, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        r.Headers.Add("X-Test-Nik", nik);
        if (admin) r.Headers.Add("X-Test-Admin", "1");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private static async Task<CalendarHolidayAdmin.AdminHolidayPage> Page(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<CalendarHolidayAdmin.AdminHolidayPage>(Web))!;
    }

    [Fact]
    public async Task Admin_syncs_adds_a_site_day_hides_and_shows_and_every_step_is_audited()
    {
        using var t = new TestDb();
        var admin = t.AddUser("ADM-1"); admin.Name = "Bagastyo Admin";
        var sja = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        t.Db.Sites.Add(sja);
        await t.Db.SaveChangesAsync();
        var (app, c) = await StartAsync(t, new Google());
        await using var _ = app;

        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Post, "/api/admin/calendar/holidays/sync", "ADM-1"))).StatusCode);

        var synced = await Page(await c.SendAsync(Req(HttpMethod.Post, "/api/admin/calendar/holidays/sync?year=2026", "ADM-1", admin: true)));
        Assert.Equal(["Cuti Bersama Natal", "Hari Raya Natal"], synced.Holidays.Select(h => h.Title));
        Assert.All(synced.Holidays, h => Assert.Equal("google", h.Source));
        Assert.NotNull(synced.Sync.LastSyncedAt);
        Assert.Equal("Sepanjang", Assert.Single(synced.Sites).Name);

        var added = await Page(await c.SendAsync(Req(HttpMethod.Post, "/api/admin/calendar/holidays/", "ADM-1", admin: true,
            new { date = D(2026, 12, 31), title = "Tutup buku akhir tahun", kind = "company", siteId = sja.Id })));
        var mine = added.Holidays.Single(h => h.Title == "Tutup buku akhir tahun");
        Assert.Equal(("company", "manual", "Sepanjang", "Bagastyo Admin"), (mine.Kind, mine.Source, mine.SiteName, mine.AddedBy));

        Assert.Equal(HttpStatusCode.Conflict, (await c.SendAsync(Req(HttpMethod.Post, "/api/admin/calendar/holidays/", "ADM-1", admin: true,
            new { date = D(2026, 12, 31), title = "tutup buku AKHIR tahun", siteId = sja.Id }))).StatusCode);

        var natal = synced.Holidays.Single(h => h.Title == "Hari Raya Natal");
        Assert.Equal(HttpStatusCode.Conflict, (await c.SendAsync(Req(HttpMethod.Delete, $"/api/admin/calendar/holidays/{natal.Id}", "ADM-1", admin: true))).StatusCode);
        var hidden = await Page(await c.SendAsync(Req(HttpMethod.Post, $"/api/admin/calendar/holidays/{natal.Id}/hide", "ADM-1", admin: true)));
        Assert.True(hidden.Holidays.Single(h => h.Id == natal.Id).IsHidden);
        var shown = await Page(await c.SendAsync(Req(HttpMethod.Post, $"/api/admin/calendar/holidays/{natal.Id}/show", "ADM-1", admin: true)));
        Assert.False(shown.Holidays.Single(h => h.Id == natal.Id).IsHidden);
        var removed = await Page(await c.SendAsync(Req(HttpMethod.Delete, $"/api/admin/calendar/holidays/{mine.Id}", "ADM-1", admin: true)));
        Assert.DoesNotContain(removed.Holidays, h => h.Id == mine.Id);

        var actions = await t.Verify().AuditLogs.Where(a => a.Entity == "CompanyHoliday").OrderBy(a => a.CreatedAt).Select(a => a.Action).ToListAsync();
        Assert.Equal(["calendar.holiday.sync", "calendar.holiday.add", "calendar.holiday.hide", "calendar.holiday.show", "calendar.holiday.remove"], actions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10000)]
    [InlineData(1999)]
    [InlineData(2101)]
    public async Task A_year_out_of_range_is_422_never_500(int year)
    {
        using var t = new TestDb();
        t.AddUser("Y-1");
        var (app, c) = await StartAsync(t, new Google());
        await using var _ = app;
        foreach (var (m, path, admin) in new[] { (HttpMethod.Get, "/api/calendar/holidays", false), (HttpMethod.Get, "/api/admin/calendar/holidays/", true),
            (HttpMethod.Post, "/api/admin/calendar/holidays/sync", true) })
        {
            var r = await c.SendAsync(Req(m, $"{path}?year={year}", "Y-1", admin));
            Assert.Equal((HttpStatusCode)422, r.StatusCode);
        }
        var add = await c.SendAsync(Req(HttpMethod.Post, "/api/admin/calendar/holidays/", "Y-1", true, new { date = new DateTime(1990, 1, 1), title = "Old" }));
        Assert.Equal((HttpStatusCode)422, add.StatusCode);
        // The helpers clamp instead of throwing.
        Assert.Empty(await CalendarHolidayEndpoints.ListAsync(t.Db, year, null, default));
        Assert.Equal(CalendarHolidayEndpoints.SafeYear(year), (await CalendarHolidayAdmin.PageAsync(t.Db, year, default)).Year);
    }

    [Fact]
    public async Task Everyone_lists_only_visible_days_of_all_sites_and_their_own_site()
    {
        using var t = new TestDb();
        var spj = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        var krw = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Karawang" };
        t.Db.Sites.AddRange(spj, krw);
        var me = t.AddUser("U-1"); me.SiteId = spj.Id;
        t.Db.CompanyHolidays.AddRange(
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 25), Title = "Hari Raya Natal", Source = "google", CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 24), Title = "Cuti Bersama Natal", Kind = "cuti", Source = "google", IsHidden = true, CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 30), Title = "SPJ day", Kind = "company", SiteId = spj.Id, CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 31), Title = "KRW day", Kind = "company", SiteId = krw.Id, CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();
        var (app, c) = await StartAsync(t, new Google());
        await using var _ = app;

        var list = await (await c.SendAsync(Req(HttpMethod.Get, "/api/calendar/holidays?year=2026", "U-1"))).Content
            .ReadFromJsonAsync<List<CalendarHolidayEndpoints.HolidayDto>>(Web);
        Assert.Equal(["Hari Raya Natal", "SPJ day"], list!.Select(h => h.Title));

        var feed = await CalendarFeedService.BuildAsync(t.Db, me.Id, D(2026, 12, 23), D(2027, 1, 1), CalendarFeedAccess.All, default);
        var hols = feed.Where(i => i.Source == "holidays").ToList();
        Assert.Equal(["Hari Raya Natal", "SPJ day"], hols.Select(h => h.Title));
        Assert.Equal(("holiday", "National holiday"), (hols[0].Kind, hols[0].Subtitle));
        Assert.Equal(("company-holiday", "Company holiday"), (hols[1].Kind, hols[1].Subtitle));
    }

    [Fact]
    public async Task Feed_marks_cuti_bersama_with_its_own_kind_and_words()
    {
        using var t = new TestDb();
        var me = t.AddUser("U-2");
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 24), Title = "Cuti Bersama Natal", Kind = "cuti", Source = "google", CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();
        var feed = await CalendarFeedService.BuildAsync(t.Db, me.Id, D(2026, 12, 23), D(2026, 12, 26), CalendarFeedAccess.All, default);
        var cuti = Assert.Single(feed, i => i.Source == "holidays");
        Assert.Equal(("cuti-holiday", "Cuti bersama", true), (cuti.Kind, cuti.Subtitle, cuti.IsHoliday));
    }

    // ── Find a time ──

    /// The days of Thu 24 – Tue 29 Dec 2026 on which Find a time offers a slot (each day asked on its own: at most 8 suggestions a call).
    private static async Task<List<DateTime>> SuggestedDaysAsync(TestDb t, Guid viewer, IReadOnlyList<Guid> people)
    {
        var days = new List<DateTime>();
        for (var day = new DateTime(2026, 12, 24); day <= new DateTime(2026, 12, 29); day = day.AddDays(1))
        {
            var from = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(-7);
            var fb = await CalendarSharingEndpoints.BuildFreeBusyAsync(t.Db, viewer, people, from, from.AddDays(1), 60, Wib, D(2026, 12, 1), default);
            if (fb.Suggestions.Count > 0) days.Add(day);
        }
        return days;
    }

    [Fact]
    public async Task Find_a_time_skips_national_and_all_sites_company_days_but_not_cuti_bersama_or_hidden_days()
    {
        using var t = new TestDb();
        var me = t.AddUser("F-1");
        t.Db.CompanyHolidays.AddRange(
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 24), Title = "Cuti Bersama Natal", Kind = "cuti", Source = "google", CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 25), Title = "Hari Raya Natal", Kind = "national", Source = "google", CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 28), Title = "Hidden national", Kind = "national", Source = "google", IsHidden = true, CreatedAt = DateTime.UtcNow },
            new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 29), Title = "Company day", Kind = "company", CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();

        var days = await SuggestedDaysAsync(t, me.Id, [me.Id]);

        Assert.Contains(new DateTime(2026, 12, 24), days);      // cuti bersama still offered
        Assert.DoesNotContain(new DateTime(2026, 12, 25), days); // national skipped
        Assert.Contains(new DateTime(2026, 12, 28), days);      // hidden ignored
        Assert.DoesNotContain(new DateTime(2026, 12, 29), days); // all-sites company day skipped
    }

    [Fact]
    public async Task Find_a_time_skips_a_one_site_day_only_when_someone_checked_works_there()
    {
        using var t = new TestDb();
        var spj = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        t.Db.Sites.Add(spj);
        var me = t.AddUser("F-2");
        var plant = t.AddUser("F-3"); plant.SiteId = spj.Id;
        t.Db.CompanyHolidays.Add(new CompanyHoliday { Id = Guid.NewGuid(), Date = D(2026, 12, 24), Title = "SPJ day", Kind = "company", SiteId = spj.Id, CreatedAt = DateTime.UtcNow });
        await t.Db.SaveChangesAsync();

        Assert.Contains(new DateTime(2026, 12, 24), await SuggestedDaysAsync(t, me.Id, [me.Id]));
        Assert.DoesNotContain(new DateTime(2026, 12, 24), await SuggestedDaysAsync(t, me.Id, [me.Id, plant.Id]));
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            if (Request.Headers.ContainsKey("X-Test-Admin")) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
