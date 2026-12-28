using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// GET /api/chat/users/{directory,{key}} through the real endpoint map on a loopback host (same seam as ChatPeopleEndpointTests).
/// Office rule: NIK and job title reach an Admin only; everyone else is told people apart by user id / email.
/// /users/search uses ILike (Npgsql only), so its row shaping is tested through ChatUserEndpoints.ShapeSearch.
public class ChatUserEndpointsTests
{
    private const string Secret = "SECRET-7741";
    private const string BossSecret = "BOSS-9902";
    private const string PhotoGuid = "0f1e2d3c-4b5a-4968-8776-655443322110";

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddScoped<IPop.Infrastructure.Calendar.ICalendarLeaveService, IPop.Infrastructure.Calendar.CalendarLeaveLookup>();
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        ChatUserEndpoints.Map(app.MapGroup("/api/chat").RequireAuthorization());
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> Get(HttpClient c, string path, string? nik, bool admin = false)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (nik is not null) req.Headers.Add("X-Test-Nik", nik);
        if (admin) req.Headers.Add("X-Test-Admin", "1");
        return c.SendAsync(req);
    }

    private static (User Person, User Boss) Seed(TestDb t)
    {
        t.AddUser("ME-3"); t.AddAdmin("ADM-3");
        var boss = t.AddUser(BossSecret); boss.Name = "Budi Santoso"; boss.Email = "budi@ipop.co.id";
        var p = t.AddUser(Secret);
        p.Name = "Ratna Dewi"; p.Email = "ratna.dewi@ipop.co.id"; p.ManagerNik = BossSecret;
        p.Position = "Head of Everything"; p.HrisPosition = "HRIS Head"; p.PhotoPath = PhotoGuid;
        t.Db.SaveChanges();
        return (p, boss);
    }

    [Fact]
    public async Task Directory_has_no_nik_for_an_ordinary_user_and_still_lists_the_person_by_id()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var body = await (await Get(c, "/api/chat/users/directory", "ME-3")).Content.ReadAsStringAsync();
            Assert.DoesNotContain(Secret, body);
            Assert.DoesNotContain(BossSecret, body);
            var row = JsonSerializer.Deserialize<JsonElement>(body).EnumerateArray().Single(e => e.GetProperty("name").GetString() == "Ratna Dewi");
            Assert.Equal(p.Id, row.GetProperty("id").GetGuid());
            Assert.Equal("ratna.dewi@ipop.co.id", row.GetProperty("email").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("nik").ValueKind);
            Assert.Equal(PhotoGuid, row.GetProperty("photoId").GetString());
            Assert.Matches("^#[0-9a-f]{6}$", row.GetProperty("avatarColor").GetString()!);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    // /users/directory without q has no ILike, so SQLite can run it: the Calendar leave overlay (#100) must survive the move out of ChatEndpoints.
    [Fact]
    public async Task Directory_and_profile_show_leave_with_the_back_on_day_and_still_no_nik_for_an_ordinary_user()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var other = t.AddUser("OTHER-1"); other.Name = "Citra Lestari"; t.Db.SaveChanges();
        LeavePresenceTests.Leave(t, p.Id, DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-2), DateTimeKind.Utc), DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(3), DateTimeKind.Utc));
        var (app, c) = await StartAsync(t);
        try
        {
            var body = await (await Get(c, "/api/chat/users/directory", "ME-3")).Content.ReadAsStringAsync();
            Assert.DoesNotContain(Secret, body);
            var rows = JsonSerializer.Deserialize<JsonElement>(body).EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
            Assert.Equal("leave", rows["Ratna Dewi"].GetProperty("presenceStatus").GetString());
            Assert.True(DateOnly.Parse(rows["Ratna Dewi"].GetProperty("backOn").GetString()!) >= DateOnly.FromDateTime(DateTime.UtcNow.Date.AddDays(3)), "the back-on day is shown");
            Assert.NotEqual("leave", rows["Citra Lestari"].GetProperty("presenceStatus").GetString());
            Assert.Equal(JsonValueKind.Null, rows["Citra Lestari"].GetProperty("backOn").ValueKind);

            var j = JsonSerializer.Deserialize<JsonElement>(await (await Get(c, $"/api/chat/users/{p.Id}", "ME-3")).Content.ReadAsStringAsync());
            Assert.Equal("leave", j.GetProperty("status").GetString());
            Assert.NotEqual(JsonValueKind.Null, j.GetProperty("backOn").ValueKind);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Directory_keeps_the_nik_for_an_admin()
    {
        using var t = new TestDb();
        Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var body = await (await Get(c, "/api/chat/users/directory", "ADM-3", admin: true)).Content.ReadAsStringAsync();
            Assert.Contains(Secret, body);
            var row = JsonSerializer.Deserialize<JsonElement>(body).EnumerateArray().Single(e => e.GetProperty("name").GetString() == "Ratna Dewi");
            Assert.Equal(Secret, row.GetProperty("nik").GetString());
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact] // by user id (deep links): the only key an ordinary user can look somebody else up by
    public async Task Profile_has_no_nik_or_position_for_an_ordinary_user()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var res = await Get(c, $"/api/chat/users/{p.Id}", "ME-3");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Secret, body);
            Assert.DoesNotContain(BossSecret, body);
            Assert.DoesNotContain("Head of Everything", body);
            Assert.DoesNotContain("HRIS Head", body);
            var j = JsonSerializer.Deserialize<JsonElement>(body);
            Assert.Equal(p.Id, j.GetProperty("userId").GetGuid());
            Assert.Equal("Ratna Dewi", j.GetProperty("name").GetString());
            Assert.Equal(IPop.Application.Search.PeopleAvatar.ColorFor(Secret), j.GetProperty("avatarColor").GetString());
            Assert.Equal("Budi Santoso", j.GetProperty("manager").GetString());
            Assert.Equal("ratna.dewi@ipop.co.id", j.GetProperty("email").GetString());
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact] // item 237 B3: the NIK lookup is no oracle any more
    public async Task An_ordinary_user_cannot_look_a_person_up_by_NIK_and_gets_the_answer_a_missing_user_gets()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var real = await Get(c, $"/api/chat/users/{Secret}", "ME-3");               // a NIK that exists
            var none = await Get(c, "/api/chat/users/NOBODY-0000", "ME-3");             // a NIK that does not
            var noId = await Get(c, $"/api/chat/users/{Guid.NewGuid()}", "ME-3");       // an id that does not
            Assert.Equal(HttpStatusCode.NotFound, real.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
            Assert.Equal(await none.Content.ReadAsStringAsync(), await real.Content.ReadAsStringAsync());     // byte for byte: no way to tell them apart
            Assert.Equal(await noId.Content.ReadAsStringAsync(), await real.Content.ReadAsStringAsync());
            Assert.DoesNotContain(Secret, await real.Content.ReadAsStringAsync());
            // The caller's OWN NIK is still a key (own data), and the person is still reachable by id.
            Assert.Equal(HttpStatusCode.OK, (await Get(c, "/api/chat/users/ME-3", "ME-3")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Get(c, $"/api/chat/users/{p.Id}", "ME-3")).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact] // an older client (an admin's) that still sends the NIK keeps working
    public async Task An_admin_can_still_use_a_NIK_as_the_key()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var res = await Get(c, $"/api/chat/users/{Secret}", "ADM-3", admin: true);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var j = JsonSerializer.Deserialize<JsonElement>(await res.Content.ReadAsStringAsync());
            Assert.Equal(p.Id, j.GetProperty("userId").GetGuid());
            Assert.Equal(Secret, j.GetProperty("nik").GetString());
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Profile_gives_an_admin_the_nik()
    {
        using var t = new TestDb();
        var (p, _) = Seed(t);
        var (app, c) = await StartAsync(t);
        try
        {
            var j = JsonSerializer.Deserialize<JsonElement>(await (await Get(c, $"/api/chat/users/{p.Id}", "ADM-3", admin: true)).Content.ReadAsStringAsync());
            Assert.Equal(Secret, j.GetProperty("nik").GetString());
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public void Search_rows_carry_the_nik_for_an_admin_only_and_the_json_has_no_trace_of_it_otherwise()
    {
        var id = Guid.NewGuid();
        var rows = new[] { (id, Secret, "Ratna Dewi", (string?)"ratna.dewi@ipop.co.id", (string?)PhotoGuid) };
        var ordinary = JsonSerializer.Serialize(ChatUserEndpoints.ShapeSearch(rows, admin: false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(Secret, ordinary);
        Assert.Contains(id.ToString(), ordinary);
        Assert.Contains("ratna.dewi@ipop.co.id", ordinary);
        Assert.Contains(PhotoGuid, ordinary);
        Assert.Matches("\"avatarColor\":\"#[0-9a-f]{6}\"", ordinary);
        var admin = JsonSerializer.Serialize(ChatUserEndpoints.ShapeSearch(rows, admin: true), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains(Secret, admin);
    }

    [Fact]
    public async Task Profile_of_an_unknown_or_inactive_person_is_404_either_way()
    {
        using var t = new TestDb();
        Seed(t);
        t.AddUser("GONE-1", active: false);
        var (app, c) = await StartAsync(t);
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Get(c, "/api/chat/users/GONE-1", "ME-3")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Get(c, $"/api/chat/users/{Guid.NewGuid()}", "ME-3")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(c, "/api/chat/users/directory", null)).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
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
