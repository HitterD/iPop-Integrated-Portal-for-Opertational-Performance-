using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Rbac;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Item 230 step C2 (contract): the Directory API sends NIK, manager NIK and position to an Admin only. Driven through the
/// real endpoint map on a loopback host (same seam as ChatPeopleEndpointTests) and asserted on the raw JSON body.
/// /api/directory/me keeps the caller's own NIK. The Approval and Org pickers (member-search full=true) also give the NIK,
/// never the position, to HC staff with approval.manage or directory.manage (owner 2026-12-18), checked in the database.
public class DirectoryNikContractTests
{
    private const string BossNik = "SECRET-BOSS-901";
    private const string RepNik = "SECRET-REP-902";
    private const string RepPosition = "Senior Secret Engineer";

    private sealed record World(TestDb T, User Viewer, User Admin, User Boss, User Rep, User HcApproval, User HcDirectory, User HcReadOnly);

    private static World Seed()
    {
        var t = new TestDb();
        Grant(t, "Employee", "directory.read");
        var boss = t.AddUser(BossNik); boss.Name = "Budi Boss"; boss.Email = "budi@ipop.test"; boss.Position = "Secret Director";
        var rep = t.AddUser(RepNik); rep.Name = "Rina Rep"; rep.Email = "rina@ipop.test"; rep.Position = RepPosition; rep.ManagerNik = BossNik;
        var viewer = t.AddUser("VIEW-001"); viewer.Name = "Vera Viewer";
        var admin = t.AddAdmin("ADM-001");
        var hcA = t.AddUser("HC-APV-1"); t.AssignRole(hcA.Id, "HC – Approval"); Grant(t, "HC – Approval", "approval.manage");
        var hcD = t.AddUser("HC-DIR-1"); t.AssignRole(hcD.Id, "HC – Directory"); Grant(t, "HC – Directory", "directory.manage");
        var hcR = t.AddUser("HC-READ-1"); t.AssignRole(hcR.Id, "HC – Viewer"); Grant(t, "HC – Viewer", "approval.read");
        foreach (var owner in new[] { viewer, admin })
            t.Db.UserFavoriteContacts.Add(new UserFavoriteContact { Id = Guid.NewGuid(), UserId = owner.Id, ContactNik = RepNik, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        return new World(t, viewer, admin, boss, rep, hcA, hcD, hcR);
    }

    private static void Grant(TestDb t, string roleName, string code)
    {
        var role = t.EnsureRole(roleName);
        var perm = t.Db.Permissions.FirstOrDefault(p => p.Code == code);
        if (perm is null) { perm = new Permission { Id = Guid.NewGuid(), Code = code, Description = code }; t.Db.Permissions.Add(perm); }
        if (!t.Db.RolePermissions.Any(rp => rp.RoleId == role.Id && rp.PermissionId == perm.Id))
            t.Db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = perm.Id });
        t.Db.SaveChanges();
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
        b.Services.AddScoped<IPermissionEvaluator>(sp => new PermissionEvaluator(sp.GetRequiredService<IPopDbContext>()));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDirectory();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<string> Body(HttpClient c, string path, string nik)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-Test-Nik", nik);
        var res = await c.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{path}: {(int)res.StatusCode} {body}");
        return body;
    }

    /// Every list form of /api/directory/employees (alphabetical, filtered, manager, favorites) plus relations and favorites.
    private static string[] PeoplePaths(World w) =>
    [
        "/api/directory/employees",
        "/api/directory/employees?sort=status",
        $"/api/directory/employees?manager={w.Boss.Id}",
        "/api/directory/employees?favorites=true",
        $"/api/directory/employees/{w.Rep.Id}/relations",
        $"/api/directory/employees/{w.Boss.Id}/relations",
        "/api/directory/favorites",
        "/api/directory/favorites?by=id",
    ];

    [Fact]
    public async Task A_normal_user_never_receives_another_persons_nik_manager_nik_or_position()
    {
        var w = Seed();
        using var _t = w.T;
        var (app, c) = await StartAsync(w.T);
        try
        {
            foreach (var path in PeoplePaths(w))
            {
                var json = await Body(c, path, w.Viewer.Nik);
                Assert.DoesNotContain("SECRET-", json);
                Assert.DoesNotContain("Secret", json);   // no position (RepPosition / boss position) either
                Assert.DoesNotContain("\"position\":\"", json);
                Assert.DoesNotContain("\"managerNik\":\"", json);
            }
            // The rows still carry the user ids every client keys people by.
            var list = await Body(c, $"/api/directory/employees?manager={w.Boss.Id}", w.Viewer.Nik);
            Assert.Contains(w.Rep.Id.ToString(), list);
            Assert.Contains($"\"managerId\":\"{w.Boss.Id}\"", list);
            Assert.Contains("\"nik\":\"\"", list);
            var rel = await Body(c, $"/api/directory/employees/{w.Rep.Id}/relations", w.Viewer.Nik);
            Assert.Contains(w.Boss.Id.ToString(), rel);
            // The legacy favorites form gives a normal user the same user ids as ?by=id.
            Assert.Equal($"[\"{w.Rep.Id}\"]", await Body(c, "/api/directory/favorites", w.Viewer.Nik));
            Assert.Equal($"[\"{w.Rep.Id}\"]", await Body(c, "/api/directory/favorites?by=id", w.Viewer.Nik));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Hc_staff_get_no_nik_from_the_general_directory_endpoints()
    {
        var w = Seed();
        using var _t = w.T;
        var (app, c) = await StartAsync(w.T);
        try
        {
            foreach (var hc in new[] { w.HcApproval, w.HcDirectory })
                foreach (var path in PeoplePaths(w))
                    Assert.DoesNotContain("SECRET-", await Body(c, path, hc.Nik));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task An_admin_still_gets_nik_and_manager_nik()
    {
        var w = Seed();
        using var _t = w.T;
        var (app, c) = await StartAsync(w.T);
        try
        {
            var list = await Body(c, $"/api/directory/employees?manager={w.Boss.Id}", w.Admin.Nik);
            Assert.Contains($"\"nik\":\"{RepNik}\"", list);
            Assert.Contains($"\"managerNik\":\"{BossNik}\"", list);
            Assert.Contains(RepNik, await Body(c, "/api/directory/employees", w.Admin.Nik));
            Assert.Contains(RepNik, await Body(c, "/api/directory/employees?sort=status", w.Admin.Nik));
            var rel = await Body(c, $"/api/directory/employees/{w.Rep.Id}/relations", w.Admin.Nik);
            Assert.Contains(BossNik, rel);
            Assert.Contains(RepNik, await Body(c, $"/api/directory/employees/{w.Boss.Id}/relations", w.Admin.Nik));
            Assert.Equal($"[\"{RepNik}\"]", await Body(c, "/api/directory/favorites", w.Admin.Nik));
            Assert.Equal($"[\"{w.Rep.Id}\"]", await Body(c, "/api/directory/favorites?by=id", w.Admin.Nik));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Me_keeps_the_callers_own_nik()
    {
        var w = Seed();
        using var _t = w.T;
        var (app, c) = await StartAsync(w.T);
        try
        {
            var me = JsonSerializer.Deserialize<JsonElement>(await Body(c, "/api/directory/me", w.Viewer.Nik));
            Assert.Equal("VIEW-001", me.GetProperty("nik").GetString());
            Assert.Equal(w.Viewer.Id, me.GetProperty("userId").GetGuid());
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    // ---- member-search (EF ILIKE is Npgsql-only, so the core runs with a LIKE-free matcher on SQLite) ----

    private static HttpContext Caller(User u) =>
        new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", u.Nik)], "test")) };

    private static Task<List<DirectoryPeople.MemberSearchRow>> Search(World w, User caller, string q, bool? full) =>
        DirectoryPeople.MemberSearchCore(q, full, Caller(caller), w.T.Db, new PermissionEvaluator(w.T.Db), default,
            (users, term, nik) => users.Where(u => u.Name.Contains(term) || (nik && u.Nik.Contains(term))));

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Member_search_gives_a_normal_user_no_nik_or_position_whatever_full_says(bool? full)
    {
        var w = Seed();
        using var _t = w.T;
        foreach (var caller in new[] { w.Viewer, w.HcReadOnly })
        {
            var rows = await Search(w, caller, "Rina", full);
            Assert.Equal(w.Rep.Id, Assert.Single(rows).UserId);
            var json = JsonSerializer.Serialize(rows, Web);
            Assert.DoesNotContain("SECRET-", json);
            Assert.DoesNotContain(RepPosition, json);
            // A NIK is no search key for them either.
            Assert.Empty(await Search(w, caller, "SECRET-REP", full));
        }
    }

    [Fact]
    public async Task Member_search_full_gives_hc_with_approval_or_directory_manage_the_nik_but_never_the_position()
    {
        var w = Seed();
        using var _t = w.T;
        foreach (var hc in new[] { w.HcApproval, w.HcDirectory })
        {
            var row = Assert.Single(await Search(w, hc, "Rina", full: true));
            Assert.Equal(RepNik, row.Nik);
            Assert.Null(row.Position);
            Assert.Equal(RepNik, Assert.Single(await Search(w, hc, "SECRET-REP", full: true)).Nik);
            // Outside the Approval and Org pickers (no full=true) HC staff are normal users.
            var plain = JsonSerializer.Serialize(await Search(w, hc, "Rina", full: null), Web);
            Assert.DoesNotContain("SECRET-", plain);
        }
    }

    [Fact]
    public async Task Member_search_full_gives_an_admin_nik_and_position()
    {
        var w = Seed();
        using var _t = w.T;
        var row = Assert.Single(await Search(w, w.Admin, "Rina", full: true));
        Assert.Equal((RepNik, RepPosition), (row.Nik, row.Position));
        var plain = Assert.Single(await Search(w, w.Admin, "Rina", full: null));
        Assert.Equal(RepNik, plain.Nik);
        Assert.Null(plain.Position);
    }

    [Fact]
    public void For_viewer_blanks_nik_manager_nik_and_position_only_for_a_non_admin()
    {
        var e = new IPop.Application.Hris.DirectoryEmployee(RepNik, "Rina", RepPosition, null, null, null, null, "Budi", "r@x", null, null,
            "on", ManagerNik: BossNik, UserId: Guid.NewGuid(), ManagerId: Guid.NewGuid());
        var hidden = DirectoryPeople.ForViewer(e, admin: false);
        Assert.Equal(("", null, null), (hidden.Nik, hidden.ManagerNik, hidden.Position));
        Assert.Equal((e.UserId, e.ManagerId, e.Name), (hidden.UserId, hidden.ManagerId, hidden.Name));
        Assert.Same(e, DirectoryPeople.ForViewer(e, admin: true));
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
