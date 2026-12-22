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

    internal static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddMemoryCache();
        b.Services.AddSingleton<IPop.Application.Realtime.IDirectoryChangeNotifier, NoNotifier>();
        b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
        b.Services.AddScoped<IPermissionEvaluator>(sp => new PermissionEvaluator(sp.GetRequiredService<IPopDbContext>()));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDirectory();
        app.MapProfile();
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

    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient c, HttpMethod method, string path, string nik, object? json = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Test-Nik", nik);
        if (json is not null) req.Content = System.Net.Http.Json.JsonContent.Create(json);
        var res = await c.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// Review #8: every /api/directory/* route a normal user can call, read and write, and the NIK-keyed forms of the
    /// person routes. No body may carry another person's NIK, and another person's NIK is never a working key.
    [Fact]
    public async Task Sweep_every_directory_route_as_a_normal_user_leaks_no_nik_and_answers_no_nik_key()
    {
        var w = Seed();
        using var _t = w.T;
        var group = new DirGroup { Id = Guid.NewGuid(), Name = "Secret group" };
        group.Members.Add(new UserDirGroup { UserId = w.Rep.Id, DirGroupId = group.Id });
        var node = new OrgNode { Id = Guid.NewGuid(), Name = "Node" };
        node.Members.Add(new UserOrgNode { UserId = w.Boss.Id, OrgNodeId = node.Id });
        w.T.Db.AddRange(group, node);
        w.T.Db.SaveChanges();
        var (app, c) = await StartAsync(w.T);
        try
        {
            var me = w.Viewer.Nik;
            var calls = new List<(HttpMethod Method, string Path, object? Body)>
            {
                (HttpMethod.Get, "/api/directory/departments", null),
                (HttpMethod.Get, "/api/directory/sites", null),
                (HttpMethod.Get, "/api/directory/me", null),
                (HttpMethod.Get, "/api/me/permissions", null),
                (HttpMethod.Get, "/api/directory/structure", null),
                (HttpMethod.Get, "/api/directory/presence-counts", null),
                (HttpMethod.Get, "/api/directory/divisions", null),
                (HttpMethod.Get, "/api/directory/member-search?q=R&full=true", null),   // ILIKE body: MemberSearchCore tests below
                (HttpMethod.Get, "/api/directory/dir-groups", null),
                (HttpMethod.Get, "/api/directory/org-tree", null),
                (HttpMethod.Post, "/api/directory/member-lookup", new { niks = new[] { RepNik, BossNik }, userIds = new[] { w.Rep.Id, w.Boss.Id } }),
                (HttpMethod.Put, $"/api/directory/favorites/{w.Boss.Id}", null),
                (HttpMethod.Delete, $"/api/directory/favorites/{w.Boss.Id}", null),
            };
            calls.AddRange(PeoplePaths(w).Select(p => (HttpMethod.Get, p, (object?)null)));
            foreach (var (method, path, body) in calls)
            {
                var (status, text) = await Send(c, method, path, me, body);
                Assert.True(status == HttpStatusCode.OK, $"{method} {path}: {(int)status} {text}");
                Assert.DoesNotContain("SECRET-", text);
            }
            // Export is refused altogether, so it cannot leak anything either.
            foreach (var path in new[] { "/api/directory/employees/export.csv", $"/api/directory/employees/export.csv?manager={w.Boss.Id}" })
            {
                var (status, text) = await Send(c, HttpMethod.Get, path, me);
                Assert.Equal(HttpStatusCode.Forbidden, status);
                Assert.DoesNotContain("SECRET-", text);
            }
            // member-lookup by NIK finds nobody for a normal user; by user id it does, without the NIK.
            var lookup = (await Send(c, HttpMethod.Post, "/api/directory/member-lookup", me, new { niks = new[] { RepNik } })).Body;
            Assert.Equal("[]", lookup);
            Assert.Contains(w.Rep.Id.ToString(), (await Send(c, HttpMethod.Post, "/api/directory/member-lookup", me, new { userIds = new[] { w.Rep.Id } })).Body);
            // The favorite answer names the contact by user id only.
            var put = (await Send(c, HttpMethod.Put, $"/api/directory/favorites/{w.Boss.Id}", me)).Body;
            Assert.Contains("\"nik\":null", put);
            Assert.Contains(w.Boss.Id.ToString(), put);

            // No NIK oracle: another person's NIK (or any non-id key) is "not found", whatever its shape.
            foreach (var key in new[] { RepNik, BossNik, "NO-SUCH-NIK", new string('9', 40) })
            {
                var k = Uri.EscapeDataString(key);
                Assert.Equal(HttpStatusCode.NotFound, (await Send(c, HttpMethod.Get, $"/api/directory/employees/{k}/relations", me)).Status);
                foreach (var verb in new[] { HttpMethod.Put, HttpMethod.Delete })
                {
                    var (status, text) = await Send(c, verb, $"/api/directory/favorites/{k}", me);
                    Assert.Equal(HttpStatusCode.NotFound, status);
                    Assert.Contains("contact_not_found", text);
                }
                Assert.Contains("\"items\":[]", await Body(c, $"/api/directory/employees?manager={k}", me));
                Assert.Contains("\"total\":0", await Body(c, $"/api/directory/employees?manager={k}", me));
            }
            // The rows behind the boss's NIK are reachable by the boss's user id.
            Assert.Contains(w.Rep.Id.ToString(), await Body(c, $"/api/directory/employees?manager={w.Boss.Id}", me));
            // A normal user's own NIK still works as their key.
            Assert.Equal(HttpStatusCode.OK, (await Send(c, HttpMethod.Get, $"/api/directory/employees/{me}/relations", me)).Status);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task An_admin_may_still_key_people_by_nik_and_sees_it_in_the_favorite_answer()
    {
        var w = Seed();
        using var _t = w.T;
        var (app, c) = await StartAsync(w.T);
        try
        {
            var admin = w.Admin.Nik;
            Assert.Contains(BossNik, await Body(c, $"/api/directory/employees/{RepNik}/relations", admin));
            Assert.Contains(RepNik, await Body(c, $"/api/directory/employees?manager={BossNik}", admin));
            var (status, put) = await Send(c, HttpMethod.Put, $"/api/directory/favorites/{BossNik}", admin);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains($"\"nik\":\"{BossNik}\"", put);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(c, HttpMethod.Put, $"/api/directory/favorites/{new string('9', 40)}", admin)).Status);
            Assert.Contains(RepNik, (await Send(c, HttpMethod.Post, "/api/directory/member-lookup", admin, new { niks = new[] { RepNik } })).Body);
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
    public async Task Photos_map_gives_a_normal_user_user_ids_only_with_or_without_by_id()
    {
        var w = Seed();
        using var _t = w.T;
        w.Boss.PhotoPath = "ph-boss"; w.Rep.PhotoPath = "ph-rep"; w.T.Db.SaveChanges();
        var (app, c) = await StartAsync(w.T);
        try
        {
            var expected = new Dictionary<string, string> { [w.Boss.Id.ToString()] = "ph-boss", [w.Rep.Id.ToString()] = "ph-rep" };
            foreach (var caller in new[] { w.Viewer, w.HcApproval, w.HcReadOnly })
                foreach (var path in new[] { "/api/photos", "/api/photos?by=id" })
                {
                    var body = await Body(c, path, caller.Nik);
                    Assert.DoesNotContain("SECRET-", body);   // item 277: no NIK key, with or without ?by=id
                    Assert.Equal(expected, JsonSerializer.Deserialize<Dictionary<string, string>>(body));
                }
        }
        finally { await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Photos_map_keeps_the_nik_keys_for_an_admins_default_request_only()
    {
        var w = Seed();
        using var _t = w.T;
        w.Boss.PhotoPath = "ph-boss"; w.Rep.PhotoPath = "ph-rep"; w.T.Db.SaveChanges();
        var (app, c) = await StartAsync(w.T);
        try
        {
            var both = JsonSerializer.Deserialize<Dictionary<string, string>>(await Body(c, "/api/photos", w.Admin.Nik))!;
            Assert.Equal(new Dictionary<string, string>
            {
                [BossNik] = "ph-boss", [RepNik] = "ph-rep", [w.Boss.Id.ToString()] = "ph-boss", [w.Rep.Id.ToString()] = "ph-rep",
            }, both);
            var byId = await Body(c, "/api/photos?by=id", w.Admin.Nik);
            Assert.DoesNotContain("SECRET-", byId);
            Assert.Equal(2, JsonSerializer.Deserialize<Dictionary<string, string>>(byId)!.Count);
        }
        finally { await app.DisposeAsync(); }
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

    private sealed class NoNotifier : IPop.Application.Realtime.IDirectoryChangeNotifier
    {
        public Task NotifyAsync(CancellationToken ct = default) => Task.CompletedTask;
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
