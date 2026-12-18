using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Web.Components;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 230 step A (expand): every person-keyed Directory route takes the user id next to the NIK, and the
/// pickers tell two people with the same name apart by Department · Site and email. NIK still ships here;
/// removing it for non-admins is step C.
public class DirectoryUserIdKeyTests
{
    private static (User Boss, User Rep1, User Rep2) Team(TestDb t)
    {
        var boss = t.AddUser("BOSS1");
        var rep1 = t.AddUser("REP01"); rep1.ManagerNik = boss.Nik;
        var rep2 = t.AddUser("REP02"); rep2.ManagerNik = boss.Nik;
        t.Db.SaveChanges();
        return (boss, rep1, rep2);
    }

    [Fact]
    public async Task Relations_resolve_a_user_id_the_same_as_a_nik()
    {
        using var t = new TestDb();
        var (boss, rep1, _) = Team(t);

        var byId = await DirectoryPeople.RelationsCore(t.Db, rep1.Id.ToString(), null, admin: true, callerNik: null, default);
        var byNik = await DirectoryPeople.RelationsCore(t.Db, rep1.Nik, null, admin: true, callerNik: null, default);

        Assert.NotNull(byId);
        Assert.Equal(boss.Id, byId!.Manager!.UserId);
        Assert.Equal(byNik!.Manager!.UserId, byId.Manager.UserId);

        var team = await DirectoryPeople.RelationsCore(t.Db, boss.Id.ToString(), null, admin: true, callerNik: null, default);
        Assert.Equal(2, team!.Reports.Count);
        Assert.All(team.Reports, r => { Assert.NotNull(r.UserId); Assert.Equal(boss.Id, r.ManagerId); });
    }

    [Fact]
    public async Task Relations_of_an_unknown_or_inactive_id_are_not_found()
    {
        using var t = new TestDb();
        var gone = t.AddUser("GONE1", active: false);

        Assert.Null(await DirectoryPeople.RelationsCore(t.Db, Guid.NewGuid().ToString(), null, admin: true, callerNik: null, default));
        Assert.Null(await DirectoryPeople.RelationsCore(t.Db, gone.Id.ToString(), null, admin: true, callerNik: null, default));
    }

    [Fact]
    public async Task Employees_carry_ManagerId_and_the_manager_filter_takes_a_user_id()
    {
        using var t = new TestDb();
        var (boss, _, _) = Team(t);

        var byId = await DirectoryEndpoints.EmployeesCore(null, null, null, null, null, boss.Id.ToString(), null, null,
            null, null, null, t.Db, default, admin: true);
        var byNik = await DirectoryEndpoints.EmployeesCore(null, null, null, null, null, boss.Nik, null, null,
            null, null, null, t.Db, default, admin: true);

        Assert.Equal(["REP01", "REP02"], byId.Items.Select(e => e.Nik).Order().ToArray());
        Assert.Equal(byNik.Items.Select(e => e.UserId).Order(), byId.Items.Select(e => e.UserId).Order());
        // The manager is outside the filtered set, yet its id is still resolved.
        Assert.All(byId.Items, e => Assert.Equal(boss.Id, e.ManagerId));
        Assert.Empty((await DirectoryEndpoints.EmployeesCore(null, null, null, null, null, Guid.NewGuid().ToString(), null, null,
            null, null, null, t.Db, default, admin: true)).Items);
    }

    [Fact]
    public async Task Alphabetical_page_carries_ManagerId_too()
    {
        using var t = new TestDb();
        var (boss, rep1, _) = Team(t);

        var page = await DirectoryEndpoints.EmployeesCore(null, null, null, null, null, null, null, null,
            null, null, null, t.Db, default, admin: true);

        Assert.Equal(boss.Id, page.Items.Single(e => e.UserId == rep1.Id).ManagerId);
        Assert.Null(page.Items.Single(e => e.UserId == boss.Id).ManagerId);
    }

    [Fact]
    public async Task Favorites_set_and_cleared_by_user_id_and_listed_by_id()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME001");
        var friend = t.AddUser("FRND1");
        var other = t.AddUser("OTHR1");

        var put = await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, friend.Id.ToString(), true, admin: true, default);
        Assert.Equal(200, put.Status);
        Assert.Equal(200, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, other.Nik, true, admin: true, default)).Status);

        // Stored by ContactNik as before, so the legacy list (and every unmigrated client) keeps working.
        Assert.Contains("FRND1", await DirectoryPeople.FavoritesCore(t.Db, me.Nik, byId: false, default));
        var ids = await DirectoryPeople.FavoritesCore(t.Db, me.Nik, byId: true, default);
        Assert.Equal(new[] { other.Id.ToString(), friend.Id.ToString() }.Order(), ids.Order());

        var del = await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, friend.Id.ToString(), false, admin: true, default);
        Assert.Equal(200, del.Status);
        Assert.Equal([other.Id.ToString()], await DirectoryPeople.FavoritesCore(t.Db, me.Nik, byId: true, default));
    }

    [Fact]
    public async Task Favorite_by_id_rejects_self_unknown_and_inactive()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME002");
        var gone = t.AddUser("GONE2", active: false);

        Assert.Equal(422, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, me.Id.ToString(), true, admin: true, default)).Status);
        Assert.Equal(404, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, Guid.NewGuid().ToString(), true, admin: true, default)).Status);
        Assert.Equal(404, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, gone.Id.ToString(), true, admin: true, default)).Status);
        Assert.Equal(422, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, new string('9', 33), true, admin: true, default)).Status);
        // Removing an unknown id is idempotent.
        Assert.Equal(200, (await DirectoryPeople.SetFavoriteCore(t.Db, me.Nik, Guid.NewGuid().ToString(), false, admin: true, default)).Status);
    }

    [Fact]
    public async Task Member_search_rows_carry_email_and_site_and_position_only_for_admin()
    {
        using var t = new TestDb();
        var site = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Karawang" };
        var viaDivision = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        t.Db.Sites.AddRange(site, viaDivision);
        var div = new Division { Id = Guid.NewGuid(), Code = "DV9", Name = "Line 9", SiteId = viaDivision.Id, IsActive = true };
        t.Db.Divisions.Add(div);
        var a = t.AddUser("TWIN1"); a.Name = "Budi Santoso"; a.SiteId = site.Id; a.Position = "Supervisor";
        var b = t.AddUser("TWIN2"); b.Name = "Budi Santoso"; b.DivisionId = div.Id; b.Position = "Operator";
        t.Db.SaveChanges();

        var rows = await DirectoryPeople.ProjectMembers(t.Db.Users.AsNoTracking(), admin: false).ToListAsync();
        var adminRows = await DirectoryPeople.ProjectMembers(t.Db.Users.AsNoTracking(), admin: true).ToListAsync();

        var ra = rows.Single(r => r.UserId == a.Id);
        var rb = rows.Single(r => r.UserId == b.Id);
        Assert.Equal(("TWIN1@t.co", "Karawang"), (ra.Email, ra.Site));
        Assert.Equal(("TWIN2@t.co", "Sepanjang"), (rb.Email, rb.Site));
        Assert.All(rows, r => Assert.Null(r.Position));
        Assert.Equal("Supervisor", adminRows.Single(r => r.UserId == a.Id).Position);
    }

    [Fact]
    public async Task Photo_map_by_id_has_no_nik_and_only_an_admins_default_keeps_both_keys()
    {
        using var t = new TestDb();
        var withPhoto = t.AddUser("PHOTO1"); withPhoto.PhotoPath = "abc";
        t.AddUser("NOPHOTO");
        var inactive = t.AddUser("PHOTO2", active: false); inactive.PhotoPath = "def";
        t.Db.SaveChanges();

        var byId = await DirectoryPeople.PhotoMapCore(t.Db, byId: true, admin: true, default);
        var adminDefault = await DirectoryPeople.PhotoMapCore(t.Db, byId: false, admin: true, default);
        var userDefault = await DirectoryPeople.PhotoMapCore(t.Db, byId: false, admin: false, default);

        Assert.Equal(new Dictionary<string, string> { [withPhoto.Id.ToString()] = "abc" }, byId);
        Assert.Equal(new Dictionary<string, string> { ["PHOTO1"] = "abc", [withPhoto.Id.ToString()] = "abc" }, adminDefault);   // #96: an admin's legacy map has both keys
        Assert.Equal(byId, userDefault);   // item 277: a normal user's default map is the user id map
    }

    [Fact]
    public async Task Resolve_takes_a_nik_as_is_and_a_guid_as_user_id()
    {
        using var t = new TestDb();
        var u = t.AddUser("RES01");
        Assert.Equal("RES01", await DirectoryPeople.ResolveNikAsync(t.Db, " RES01 ", true, admin: true, callerNik: null, default));
        Assert.Equal("RES01", await DirectoryPeople.ResolveNikAsync(t.Db, u.Id.ToString(), true, admin: true, callerNik: null, default));
        Assert.Null(await DirectoryPeople.ResolveNikAsync(t.Db, "", true, admin: true, callerNik: null, default));
    }

    // ── Pickers: Department · Site always, email only where two results share a name ──

    private sealed class TwinsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var rows = new[]
            {
                new MemberSearchRow("N1", "Budi Santoso", null, "Finance", Guid.NewGuid(), "budi.k@corp.test", "Karawang"),
                new MemberSearchRow("N2", "Budi Santoso", null, "Finance", Guid.NewGuid(), "budi.s@corp.test", "Sepanjang"),
                new MemberSearchRow("N3", "Rina", null, "IT", Guid.NewGuid(), "rina@corp.test", null),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(rows) });
        }
    }

    private static BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new TwinsHandler()) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        return ctx;
    }

    private static void AssertTwinsTellApart<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent
    {
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".member-picker-opt").Count), TimeSpan.FromSeconds(3));
        var opts = cut.FindAll(".member-picker-opt");
        Assert.Contains("Finance · Karawang", opts[0].TextContent);
        Assert.Contains("budi.k@corp.test", opts[0].TextContent);
        Assert.Contains("Finance · Sepanjang", opts[1].TextContent);
        Assert.Contains("budi.s@corp.test", opts[1].TextContent);
        Assert.Contains("IT", opts[2].TextContent);
        Assert.DoesNotContain("rina@corp.test", opts[2].TextContent);   // no twin, no email line
        Assert.DoesNotContain("N1", cut.Markup);
    }

    [Fact]
    public void AppMemberPicker_shows_site_and_email_for_twin_names()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<AppMemberPicker>();
        cut.Find("input").Input("budi");
        AssertTwinsTellApart(cut);
    }

    [Fact]
    public void PeoplePicker_shows_site_and_email_for_twin_names()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<PeoplePicker>();
        cut.Find("input").Input("budi");
        AssertTwinsTellApart(cut);
    }
}
