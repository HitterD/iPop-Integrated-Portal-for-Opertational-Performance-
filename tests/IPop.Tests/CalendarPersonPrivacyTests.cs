using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using Calendar = IPop.Web.Pages.Calendar;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static IPop.Api.Endpoints.CalendarEndpoints;

namespace IPop.Tests;

/// Office rule (owner, 2026-12-17): NIK is for admins only. A person's calendar page and its follow-up requests (follow, busy blocks,
/// Find a time, Ask, Allow, invite) work with the user id; the API never volunteers the NIK to anyone but an admin.
public class CalendarPersonPrivacyTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static DateTime Day(int offset) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(offset), DateTimeKind.Utc);

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCalendarSharing();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient c, string viewerNik, HttpMethod m, string path, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        r.Headers.Add("X-Test-Nik", viewerNik);
        if (body is not null) r.Content = JsonContent.Create(body);
        using var res = await c.SendAsync(r);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// TestDb names a user after the NIK; the name is shown to everyone, so give the owner one that does not contain it.
    private static IPop.Core.Entities.User Owner(TestDb t)
    {
        var u = t.AddUser("S-OWNER-77"); u.Name = "Rina Owner"; t.Db.SaveChanges(); return u;
    }

    private static async Task Busy(TestDb t, Guid owner, string title, DateTime start) =>
        Assert.Equal(SaveResult.Ok, (await CreateEventAsync(t.Db, owner, new SaveEventRequest(title, start, start.AddHours(1), Location: "Room 2"), default)).Item1);

    [Fact]
    public async Task Person_page_hides_the_nik_from_everyone_but_an_admin_and_still_loads_by_id()
    {
        using var t = new TestDb();
        var owner = Owner(t); t.AddUser("S-VIEW-88"); t.AddAdmin("S-ADMIN-99");
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        foreach (var key in new[] { owner.Id.ToString(), "S-OWNER-77" })
        {
            var (status, body) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, $"/api/calendar/person/{key}");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.DoesNotContain("S-OWNER-77", body);
            var p = JsonSerializer.Deserialize<CalendarSharingEndpoints.PersonDto>(body, Web)!;
            Assert.Null(p.Nik);
            Assert.Equal(owner.Id, p.Id);
            Assert.Equal(owner.Name, p.Name);
            Assert.False(p.Self);
        }

        var (_, adminBody) = await SendAsync(c, "S-ADMIN-99", HttpMethod.Get, $"/api/calendar/person/{owner.Id}");
        Assert.Equal("S-OWNER-77", JsonSerializer.Deserialize<CalendarSharingEndpoints.PersonDto>(adminBody, Web)!.Nik);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, "S-VIEW-88", HttpMethod.Get, "/api/calendar/person/NOPE")).Status);
    }

    [Fact]
    public async Task Person_page_flow_works_on_the_user_id_without_leaking_the_nik()
    {
        using var t = new TestDb();
        var owner = Owner(t); var viewer = t.AddUser("S-VIEW-88");
        await Busy(t, owner.Id, "Secret budget", Day(1).AddHours(3));
        var (app, c) = await StartAsync(t);
        await using var _ = app;
        var id = owner.Id.ToString();
        var window = $"from={Uri.EscapeDataString(Day(0).ToString("o"))}&to={Uri.EscapeDataString(Day(3).ToString("o"))}";

        // See their blocks: the key comes back as sent, the title stays hidden, no NIK anywhere.
        var (s1, people) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, $"/api/calendar/people?niks={id}&{window}");
        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.DoesNotContain("S-OWNER-77", people);
        var block = Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.PersonBusyItem>>(people, Web)!);
        Assert.Equal(id, block.Nik);
        Assert.Null(block.Title);

        // Find a time: the lane carries the id that was asked for.
        var (s2, fb) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, $"/api/calendar/freebusy?niks={id}&{window}&minutes=60");
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.DoesNotContain("S-OWNER-77", fb);
        Assert.Contains(JsonSerializer.Deserialize<CalendarSharingEndpoints.FreeBusyDto>(fb, Web)!.Lanes, l => l.Nik == id);

        // Follow, list, hide and unfollow by id; the list names them by id too.
        var (s3, others) = await SendAsync(c, "S-VIEW-88", HttpMethod.Post, "/api/calendar/others", new { nik = id });
        Assert.Equal(HttpStatusCode.OK, s3);
        Assert.DoesNotContain("S-OWNER-77", others);
        Assert.Equal(id, Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(others, Web)!).Nik);
        var (s4, hidden) = await SendAsync(c, "S-VIEW-88", HttpMethod.Put, $"/api/calendar/others/{id}", new { isVisible = false });
        Assert.Equal(HttpStatusCode.OK, s4);
        Assert.False(Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(hidden, Web)!).IsVisible);
        var (s5, gone) = await SendAsync(c, "S-VIEW-88", HttpMethod.Delete, $"/api/calendar/others/{id}");
        Assert.Equal(HttpStatusCode.OK, s5);
        Assert.Empty(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(gone, Web)!);

        // Ask to see details: sent once, then "already asked", still by id.
        var (s6, asked) = await SendAsync(c, "S-VIEW-88", HttpMethod.Post, $"/api/calendar/people/{id}/ask");
        Assert.Equal(HttpStatusCode.OK, s6);
        Assert.Contains("true", asked);
        Assert.Contains("false", (await SendAsync(c, "S-VIEW-88", HttpMethod.Post, $"/api/calendar/people/{id}/ask")).Body);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, "S-VIEW-88", HttpMethod.Post, $"/api/calendar/people/{Guid.NewGuid()}/ask")).Status);

        // Allow (owner grants the asker by id) and invite by id both resolve the same person.
        Assert.Equal(CalendarDelegateEndpoints.GrantResult.Granted,
            await CalendarDelegateEndpoints.GrantAsync(t.Db, null, null, owner.Id, viewer.Id.ToString(), DelegateLevel.Titles, owner.Id, default));
        var (_, after) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, $"/api/calendar/people?niks={id}&{window}");
        Assert.Equal("Secret budget", Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.PersonBusyItem>>(after, Web)!).Title);
    }

    [Fact]
    public async Task Old_nik_keys_still_work_and_an_admin_still_gets_nik_lists()
    {
        using var t = new TestDb();
        var owner = Owner(t); t.AddUser("S-VIEW-88"); var admin = t.AddAdmin("S-ADMIN-99");
        var (app, c) = await StartAsync(t);
        await using var _ = app;

        // A bookmarked NIK link keeps working and echoes the key it was given.
        var window = $"from={Uri.EscapeDataString(Day(0).ToString("o"))}&to={Uri.EscapeDataString(Day(3).ToString("o"))}";
        await Busy(t, owner.Id, "Standup", Day(1).AddHours(3));
        var (_, byNik) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, $"/api/calendar/people?niks=S-OWNER-77&{window}");
        Assert.Equal("S-OWNER-77", Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.PersonBusyItem>>(byNik, Web)!).Nik);

        // Following list: id for a colleague, NIK for an admin.
        await SendAsync(c, "S-VIEW-88", HttpMethod.Post, "/api/calendar/others", new { nik = owner.Id.ToString() });
        await SendAsync(c, "S-ADMIN-99", HttpMethod.Post, "/api/calendar/others", new { nik = "S-OWNER-77" });
        var (_, mine) = await SendAsync(c, "S-VIEW-88", HttpMethod.Get, "/api/calendar/others");
        Assert.Equal(owner.Id.ToString(), Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(mine, Web)!).Nik);
        var (_, theirs) = await SendAsync(c, "S-ADMIN-99", HttpMethod.Get, "/api/calendar/others");
        Assert.Equal("S-OWNER-77", Assert.Single(JsonSerializer.Deserialize<List<CalendarSharingEndpoints.OtherCalendarDto>>(theirs, Web)!).Nik);
        Assert.NotEqual(Guid.Empty, admin.Id);
    }

    [Fact]
    public async Task Invite_picker_busy_check_accepts_user_ids()
    {
        using var t = new TestDb();
        var owner = Owner(t); var viewer = t.AddUser("S-VIEW-88");
        await Busy(t, owner.Id, "Standup", Day(1).AddHours(3));
        var (status, rows) = await InvitePickerEndpoints.BusyAsync(t.Db, viewer.Id,
            new InvitePickerEndpoints.InviteBusyRequest([owner.Id.ToString()], Day(1).AddHours(3), Day(1).AddHours(4)), default);
        Assert.Null(status);
        Assert.Equal(InvitePickerEndpoints.Busy, Assert.Single(rows!).State);
    }

    /// PersonInfo.Nik is null for everyone but an admin (a render once crashed on PLinks.Chat(null)); the page names the person by Key.
    /// Only the avatar may read Nik (it looks the photo up with it and falls back to PhotoId).
    [Fact]
    public void Calendar_pages_never_read_the_nik_of_the_person_they_show()
    {
        var web = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web");
        var files = System.IO.Directory.GetFiles(Path.Combine(web, "Pages"), "Calendar*.*").Concat(System.IO.Directory.GetFiles(Path.Combine(web, "Components", "Calendar"), "*.*", SearchOption.AllDirectories))
            .Concat(System.IO.Directory.GetFiles(Path.Combine(web, "Components", "Meetings"), "*.*", SearchOption.AllDirectories))
            .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs")).ToList();
        Assert.NotEmpty(files);
        var read = new System.Text.RegularExpressions.Regex(@"\b(person|pp|pw|who|Host\.person)\??\.Nik\b");
        var bad = files.SelectMany(f => File.ReadAllLines(f).Select((l, i) => (f, l, i)))
            .Where(x => read.IsMatch(x.l) && !x.l.Contains("<PersonAvatar") && !(x.f.EndsWith("CalendarWeekGrid.razor") && x.l.Contains("who.Nik")))   // the grid's `who` is a followed OtherCalendar, keyed by id
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}: {x.l.Trim()}").ToList();
        Assert.True(bad.Count == 0, "Use .Key, not .Nik:\n" + string.Join("\n", bad));
        // Blazor has no onanimationend event: the raw "@onanimationend" attribute name throws in Chromium 141 and kills the header.
        Assert.DoesNotContain("@onanimationend", string.Join("\n", files.Select(File.ReadAllText)));
        Assert.Contains("PLinks.Chat(pp.Key)", File.ReadAllText(Path.Combine(web, "Pages", "Calendar.razor")));
    }

    [Fact]
    public void Person_info_without_a_nik_is_keyed_by_its_id_and_a_photo_id_opens_the_viewer()
    {
        var id = Guid.NewGuid();
        var nonAdmin = new Calendar.PersonInfo(null, "Rina", null, null, null, "", false, false, null, null, id, null, Guid.NewGuid().ToString(), "#123456");
        Assert.Equal(id.ToString(), nonAdmin.Key);
        Assert.Equal("NIK1", new Calendar.PersonInfo("NIK1", "Rina", null, null, null, "", false, false, null, null, id).Key);
        // The header avatar's viewer works from the photo id alone (no NIK in the lookup map).
        var viewer = new IPop.Web.Services.PhotoViewerState();
        Assert.False(viewer.OpenById(null, "Rina"));
        Assert.True(viewer.OpenById(nonAdmin.PhotoId, "Rina"));
        Assert.EndsWith($"/api/photos/{nonAdmin.PhotoId}/large", viewer.Url);
        Assert.False(viewer.Square);
    }

    [Fact]
    public async Task Callers_that_pass_no_keys_get_ids_not_niks_for_other_people()
    {
        using var t = new TestDb();
        var owner = Owner(t); var viewer = t.AddUser("S-VIEW-88");
        await Busy(t, owner.Id, "Standup", Day(1).AddHours(3));
        var people = await CalendarSharingEndpoints.BuildPeopleAsync(t.Db, viewer.Id, [owner.Id], Day(0), Day(3), default);
        Assert.Equal(owner.Id.ToString(), Assert.Single(people).Nik);
        var fb = await CalendarSharingEndpoints.BuildFreeBusyAsync(t.Db, viewer.Id, [viewer.Id, owner.Id], Day(0), Day(3), 60, TimeZoneInfo.Utc, DateTime.UtcNow, default);
        Assert.Contains(fb.Lanes, l => l.Nik == owner.Id.ToString());
        Assert.Contains(fb.Lanes, l => l.Nik == "S-VIEW-88");   // my own NIK is mine to see (the page labels my lane "You")
        Assert.DoesNotContain(fb.Lanes, l => l.Nik == "S-OWNER-77");
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
