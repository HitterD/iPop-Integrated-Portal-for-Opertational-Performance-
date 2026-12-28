using System.Net;
using IPop.Api.Endpoints;
using IPop.Application;
using IPop.Core.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Directory stage 2 (item 380), server rules: Export is for an Admin only; accounts that are not a person are left
/// out on the server without touching the data; search covers name, extension, department, section, site and e-mail
/// with one or two typos forgiven; NIK and position are searchable by an Admin only; the selected unit ranks first.
public class DirectoryFindTests
{
    private sealed record World(TestDb T, User Viewer, User Admin, Department Dept, Site Site, Division Div, User Junk);

    private static World Seed()
    {
        var t = new TestDb();
        var role = t.EnsureRole("Employee");
        var perm = new Permission { Id = Guid.NewGuid(), Code = "directory.read", Description = "directory.read" };
        t.Db.Permissions.Add(perm);
        t.Db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = perm.Id });
        var site = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Plant Karawang" };
        var dept = new Department { Id = Guid.NewGuid(), Code = "PRD", Name = "Production", SiteId = site.Id };
        var div = new Division { Id = Guid.NewGuid(), Code = "PCK", Name = "Packing", DepartmentId = dept.Id, SiteId = site.Id, IsActive = true };
        t.Db.AddRange(site, dept, div);

        User Person(string nik, string name, string email, string? ext = null, Division? unit = null, string? position = null)
        {
            var u = t.AddUser(nik);
            u.Name = name; u.Email = email; u.Extension = ext; u.DivisionId = unit?.Id; u.Position = position;
            return u;
        }

        var viewer = Person("VIEW-001", "Vera Viewer", "vera@ipop.test");
        var admin = t.AddAdmin("ADM-001"); admin.Name = "Adi Admin"; admin.Email = "adi@ipop.test";
        Person("HC20410001", "RAHMAWATI NINGSIH", "rahmawati.ningsih@ipop.test", "3122", div);
        Person("HC20410002", "RAHMA ANINDYA", "rahma.anindya@ipop.test", "1610", position: "Network Engineer");
        Person("HC20410003", "'IZZUDDIN AKBAR", "izzuddin.akbar@ipop.test");
        Person("HC20410004", "BUDI SANTOSO", "budi.gudang@ipop.test", unit: div);
        var junk = Person("HC20410005", "333333", "333333@ipop.test", unit: div);
        t.Db.SaveChanges();
        return new World(t, viewer, admin, dept, site, div, junk);
    }

    private static Task<IPop.Application.Hris.DirectoryPage> Page(World w, string? q = null, bool admin = false,
        string? siteCode = null, string? divisionCode = null, bool scopeFirst = false, bool dataFix = false,
        string? sort = null, bool picker = false, string? presence = null)
        => DirectoryEndpoints.EmployeesCore(q, null, siteCode, divisionCode, presence, null, sort, null, 1, 120,
            (admin ? w.Admin : w.Viewer).Nik, w.T.Db, default, admin: admin, scopeFirst: scopeFirst, dataFix: dataFix, picker: picker);

    private static IEnumerable<string> Names(IPop.Application.Hris.DirectoryPage page) => page.Items.Select(e => e.Name);

    [Fact]
    public async Task Accounts_that_are_not_a_person_are_left_out_of_every_list_and_count_and_the_data_stays()
    {
        var w = Seed();
        using var _ = w.T;

        // Both list paths: the plain alphabetical page (SQL paging) and the filtered one.
        foreach (var page in new[] { await Page(w), await Page(w, sort: "status"), await Page(w, siteCode: "KRW"), await Page(w, admin: true) })
            Assert.DoesNotContain("333333", Names(page));
        Assert.Equal(6, (await Page(w)).Total);
        Assert.Empty((await Page(w, "333333")).Items);

        var counts = await DirectoryEndpoints.GetPresenceCountsCore(w.T.Db, default);
        Assert.Equal(6, counts.All);
        var structure = await DirectoryEndpoints.GetStructureCore(w.T.Db, default);
        Assert.Equal(2, structure.Sites.Single().MemberCount);
        Assert.Equal(4, structure.NoDivisionCount);
        Assert.Null(structure.DataFix);

        // The admin's "Data to fix" list is exactly those accounts.
        var fix = await Page(w, admin: true, dataFix: true);
        Assert.Equal(["333333"], Names(fix));
        // Other modules' people picker is unchanged.
        Assert.Contains("333333", Names(await Page(w, picker: true, sort: "status")));
        // Nothing was written: the account is still there, active and untouched.
        var row = await w.T.Db.Users.AsNoTracking().SingleAsync(u => u.Id == w.Junk.Id);
        Assert.Equal(("333333", true), (row.Name, row.IsActive));
    }

    [Theory]
    [InlineData("rahma", "RAHMA ANINDYA")]          // name
    [InlineData("3122", "RAHMAWATI NINGSIH")]       // extension
    [InlineData("anindya rahma", "RAHMA ANINDYA")]  // two words, any order
    [InlineData("packing budi", "BUDI SANTOSO")]    // section + name
    [InlineData("karawang budi", "BUDI SANTOSO")]   // site
    [InlineData("production budi", "BUDI SANTOSO")] // department (through the section)
    [InlineData("gudang", "BUDI SANTOSO")]          // e-mail, before the "@"
    [InlineData("izzuddin", "'IZZUDDIN AKBAR")]     // apostrophes are not typed
    public async Task A_normal_user_finds_people_by_the_listed_fields(string q, string expected)
    {
        var w = Seed();
        using var _ = w.T;
        var page = await Page(w, q);
        Assert.Equal(expected, page.Items[0].Name);
        Assert.False(page.Fuzzy);
    }

    [Fact]
    public async Task A_typo_is_forgiven_only_when_nothing_matches_as_typed()
    {
        var w = Seed();
        using var _ = w.T;
        var page = await Page(w, "rahmq");
        Assert.True(page.Fuzzy);
        Assert.Equal(["RAHMA ANINDYA", "RAHMAWATI NINGSIH"], Names(page).Order());
        Assert.False((await Page(w, "rahma")).Fuzzy);
        var none = await Page(w, "xyzqw");
        Assert.Equal((0, false), (none.Total, none.Fuzzy));
    }

    [Theory]
    [InlineData("rhama anindya", "RAHMA ANINDYA")]       // two letters swapped in a name
    [InlineData("rahma anidnya", "RAHMA ANINDYA")]
    [InlineData("pakcing budi", "BUDI SANTOSO")]         // swapped in a section name
    [InlineData("prodcution budi", "BUDI SANTOSO")]      // swapped in a department name
    [InlineData("karawamg budi", "BUDI SANTOSO")]        // one wrong letter in a site name
    public async Task Swapped_letters_and_typos_in_department_or_site_names_are_forgiven(string q, string expected)
    {
        var w = Seed();
        using var _ = w.T;
        var page = await Page(w, q);
        Assert.True(page.Fuzzy);
        Assert.Equal([expected], Names(page));
    }

    [Fact]
    public async Task A_typo_in_a_department_lists_its_people_and_nothing_unrelated()
    {
        var w = Seed();
        using var _ = w.T;
        var page = await Page(w, "prodcution");
        Assert.Equal(["BUDI SANTOSO", "RAHMAWATI NINGSIH"], Names(page).Order());
        // Short or far-off words are not guessed at.
        foreach (var q in new[] { "pkc", "xqzvw", "marketing" }) Assert.Empty((await Page(w, q)).Items);
        // NIK and position stay as typed, and an Admin's only.
        Assert.Empty((await Page(w, "enginere", admin: true)).Items);
        Assert.Empty((await Page(w, "HC20410020", admin: false)).Items);
    }

    [Fact]
    public void A_swap_is_tried_before_wilder_guesses_so_it_does_not_bring_look_alikes()
    {
        var names = new[] { "RAHMA ANINDYA", "GILANG RAMADHAN", "RAHMAT HIDAYAT" };
        var (hits, fuzzy) = DirectoryMatch.Find(names, n => DirectoryMatch.Facts.Of(n, null, null, null, null, null), "rhama");
        Assert.True(fuzzy);
        Assert.Equal(["RAHMA ANINDYA", "RAHMAT HIDAYAT"], hits.Select(h => h.Item).Order());
        // With no swap to explain it, a single wrong letter is still forgiven.
        Assert.Equal(["RAHMA ANINDYA", "RAHMAT HIDAYAT"],
            DirectoryMatch.Find(names, n => DirectoryMatch.Facts.Of(n, null, null, null, null, null), "rahmq").Hits.Select(h => h.Item).Order());
    }

    [Fact]
    public void A_near_department_word_is_marked()
    {
        var (start, length) = Assert.Single(DirectoryMatch.Spans("Production › Packing", "prodcution", fuzzy: true));
        Assert.Equal("Production", "Production › Packing".Substring(start, length));
    }

    [Theory]
    [InlineData("HC20410002")]
    [InlineData("engineer")]
    public async Task Nik_and_position_are_searchable_by_an_admin_only(string q)
    {
        var w = Seed();
        using var _ = w.T;
        Assert.Empty((await Page(w, q)).Items);
        Assert.Equal(["RAHMA ANINDYA"], Names(await Page(w, q, admin: true)));
    }

    [Fact]
    public async Task List_rows_carry_the_position_for_an_admin_only()
    {
        var w = Seed();
        using var _ = w.T;
        // Both list paths: the plain page (the phone downloads it) and the filtered one.
        foreach (var sort in new[] { null, "status" })
        {
            Assert.Contains((await Page(w, admin: true, sort: sort)).Items, e => e.Position == "Network Engineer");
            Assert.All((await Page(w, sort: sort)).Items, e => Assert.Null(e.Position));
        }
    }

    [Fact]
    public async Task Searching_inside_a_selection_lists_it_first_and_then_everyone_else()
    {
        var w = Seed();
        using var _ = w.T;
        var page = await Page(w, "rahma", divisionCode: "PCK", siteCode: "KRW", scopeFirst: true);
        Assert.Equal(["RAHMAWATI NINGSIH", "RAHMA ANINDYA"], Names(page));
        Assert.Equal(1, page.InScope);
        // Without scopeFirst (export, older clients) the selection still filters.
        var filtered = await Page(w, "rahma", divisionCode: "PCK", siteCode: "KRW");
        Assert.Equal(["RAHMAWATI NINGSIH"], Names(filtered));
        Assert.Null(filtered.InScope);
        Assert.Equal("PCK", filtered.Items[0].DivisionCode);
    }

    [Fact]
    public async Task A_very_long_search_is_cut_and_status_order_ignores_the_apostrophe()
    {
        var w = Seed();
        using var _ = w.T;
        Assert.Equal(100, DirectoryMatch.Words(new string('a', 500)).Single().Length);
        Assert.Empty((await Page(w, new string('a', 5000))).Items);
        Assert.Equal(["Adi Admin", "BUDI SANTOSO", "'IZZUDDIN AKBAR"], Names(await Page(w, sort: "status")).Take(3));
    }

    [Theory]
    [InlineData("rahma", "RAHMA ANINDYA", "RAHMA")]
    [InlineData("muin", "A. MU'IN", "MU'IN")]        // the apostrophe inside the match is marked with it
    [InlineData("rahmq", "RAHMA ANINDYA", "RAHMA")]  // a typo marks the word it was taken for
    public void Highlight_marks_what_matched(string q, string text, string marked)
    {
        var fuzzy = q == "rahmq";
        var (start, length) = Assert.Single(DirectoryMatch.Spans(text, q, fuzzy));
        Assert.Equal(marked, text.Substring(start, length));
    }

    [Theory]
    [InlineData("A. MU'IN SYAHPUTRA", "A. Mu'in Syahputra")]
    [InlineData("'IZZUDDIN O'NEIL", "'Izzuddin O'Neil")]
    public void Names_are_title_cased_for_display(string stored, string shown) => Assert.Equal(shown, PersonName.Display(stored));

    [Fact]
    public async Task A_leading_apostrophe_does_not_decide_the_order()
    {
        var w = Seed();
        using var _ = w.T;
        var expected = new[] { "Adi Admin", "BUDI SANTOSO", "'IZZUDDIN AKBAR", "RAHMA ANINDYA", "RAHMAWATI NINGSIH", "Vera Viewer" };
        Assert.Equal(expected, Names(await Page(w)));                                // SQL path
        Assert.Equal(expected, Names(await Page(w, sort: "name", presence: "off")));   // in-memory path
        Assert.Equal("IA", IPop.Web.Models.AvatarPhotos.Initials("'IZZUDDIN AKBAR"));
        Assert.Equal("IZZUDDIN", PersonName.SortKey("'IZZUDDIN"));
    }

    [Fact]
    public async Task Export_and_data_to_fix_are_refused_to_anyone_but_an_admin()
    {
        var w = Seed();
        using var _ = w.T;
        // HC staff who may manage the directory are not Admins either.
        var hc = w.T.AddUser("HC-DIR-1");
        w.T.AssignRole(hc.Id, "Employee");
        w.T.AssignRole(w.Viewer.Id, "Employee");
        var (app, client) = await DirectoryNikContractTests.StartAsync(w.T);
        try
        {
            async Task<(HttpStatusCode Status, string Body)> Get(string path, User who)
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Add("X-Test-Nik", who.Nik);
                var res = await client.SendAsync(req);
                return (res.StatusCode, await res.Content.ReadAsStringAsync());
            }

            foreach (var who in new[] { w.Viewer, hc })
            {
                var export = await Get("/api/directory/employees/export.csv", who);
                Assert.Equal(HttpStatusCode.Forbidden, export.Status);
                Assert.DoesNotContain("RAHMA", export.Body);
                Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/directory/employees?dataFix=true", who)).Status);
                Assert.DoesNotContain("333333", (await Get("/api/directory/employees", who)).Body);
                Assert.Contains("\"dataFix\":null", (await Get("/api/directory/structure", who)).Body);
            }
            Assert.Empty(w.T.Db.AuditLogs.Where(a => a.Action == "directory.export_csv"));

            var admins = await Get("/api/directory/employees/export.csv", w.Admin);
            Assert.Equal(HttpStatusCode.OK, admins.Status);
            Assert.Contains("RAHMA", admins.Body);
            Assert.DoesNotContain("333333", admins.Body);
            Assert.Single(w.T.Db.AuditLogs.Where(a => a.Action == "directory.export_csv"));
            Assert.Contains("\"dataFix\":1", (await Get("/api/directory/structure", w.Admin)).Body);
            Assert.Contains("333333", (await Get("/api/directory/employees?dataFix=true", w.Admin)).Body);
        }
        finally { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
