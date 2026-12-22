using Bunit;
using IPop.Application.Search;
using IPop.Infrastructure.Search;
using IPop.Infrastructure.Search.Providers;
using IPop.Web.Components.DirectoryUi;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Directory stage 2 (item 380): the desktop row, and the review follow-ups of #192 (Ctrl+K totals, the kept list of
/// accounts that are not a person).
public class DirectoryDeskTests
{
    private static Employee Person(string name, string status = "on", string extension = "3108") => new(name, "—", "", extension,
        "—", "Production", "PRD", "Plant Karawang", "KRW", "—", "a.person@example.test", status, "#2f7d5b",
        Section: "Packing", UserId: Guid.Parse("11111111-2222-3333-4444-555555555555"), DivisionCode: "PCK");

    private static IRenderedComponent<PersonRow> Row(BunitContext ctx, Employee person, string? query = null, bool fuzzy = false, string? reason = null)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<PhotoViewerState>();
        return ctx.Render<PersonRow>(p => p.Add(x => x.Person, person).Add(x => x.Query, query).Add(x => x.Fuzzy, fuzzy).Add(x => x.Reason, reason));
    }

    [Fact]
    public void A_row_shows_the_name_in_title_case_marks_the_match_and_has_three_actions_and_the_star()
    {
        using var ctx = new BunitContext();
        var row = Row(ctx, Person("RAHMAT HIDAYAT"), "rahma");
        Assert.Equal("Rahmat Hidayat", row.Find("tr").GetAttribute("aria-label"));
        Assert.Equal("Rahma", row.Find(".cp-text .n mark.dir-hl").TextContent);
        Assert.Equal(4, row.FindAll(".dx-acts button").Count);   // star, Chat, Call, "…"
        Assert.Equal("Online", row.Find(".st-pill").TextContent.Trim());
    }

    [Fact]
    public void An_offline_person_has_no_status_label_and_no_extension_text_when_there_is_none()
    {
        using var ctx = new BunitContext();
        var row = Row(ctx, Person("BUDI SANTOSO", status: "off", extension: "—"));
        Assert.Empty(row.FindAll(".st-pill"));
        Assert.NotEmpty(row.FindAll(".presence.off"));
        Assert.DoesNotContain("Ext.", row.Find(".dx-sub").TextContent);
    }

    [Fact]
    public void A_match_on_the_address_only_shows_the_address()
    {
        using var ctx = new BunitContext();
        var row = Row(ctx, Person("BUDI SANTOSO"), "a.person");
        Assert.Contains("a.person@example.test", row.Find(".dx-sub").TextContent);
    }

    [Fact]
    public void A_data_to_fix_row_offers_only_the_admin_page()
    {
        using var ctx = new BunitContext();
        var row = Row(ctx, Person("333333"), reason: "Number only");
        Assert.Empty(row.FindAll(".dx-acts button"));
        Assert.Equal("/admin/users?q=333333", row.Find(".dx-acts a").GetAttribute("href"));
    }

    /// A string parameter written without "@" passes the variable's name as text: highlighting silently stops.
    [Fact]
    public void The_page_passes_the_query_value_to_rows_and_cards()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IPop.Web"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "src", "IPop.Web", "Pages", "Directory.razor"));
        Assert.DoesNotContain("Query=\"shownQ\"", page);
        Assert.Equal(2, page.Split("Query=\"@shownQ\"").Length - 1);
    }

    [Theory]
    [InlineData("A. MUIN SYAHPUTRA", "A. Muin Syahputra")]
    [InlineData("M. R. HIDAYAT", "M. R. Hidayat")]
    [InlineData("'IZZUDDIN AL FARUQ", "'Izzuddin Al Faruq")]
    public void The_offline_question_names_the_person_in_full(string raw, string shown)
    {
        using var ctx = new BunitContext();
        var pop = ctx.Render<DirectoryPopover>(p => p.Add(x => x.Kind, "call").Add(x => x.Anchor, "call-1").Add(x => x.Person, Person(raw, status: "off")));
        Assert.Equal($"{shown} is offline", pop.Find("b").TextContent);
        Assert.Equal($"{shown} is offline", pop.Find(".dx-off").GetAttribute("aria-label"));
    }

    [Theory]
    [InlineData(true, "Hidayat", "'Izzuddin", "Muin")]                               // phone tiles: one name
    [InlineData(false, "Hidayat", "'Izzuddin Al", "A Muin")]                         // desktop: the app's two words
    public void Quick_tiles_never_call_someone_by_an_initial(bool phone, string first, string second, string third)
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AuthState(new HttpClient { BaseAddress = new Uri("http://api.test/") }, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<PhotoViewerState>();
        var people = new[] { "M. R. HIDAYAT", "'IZZUDDIN AL FARUQ", "A MUIN SYAHPUTRA" }
            .Select(n => Person(n) with { UserId = Guid.NewGuid() }).ToList();
        var quick = ctx.Render<QuickPeople>(p => p.Add(x => x.Favorites, people).Add(x => x.FirstName, phone));
        Assert.Equal([first, second, third], quick.FindAll(".dx-tile-name").Select(e => e.TextContent));
    }

    [Fact]
    public async Task Command_search_leaves_non_persons_out_of_its_total_for_everyone_but_an_admin()
    {
        using var t = new TestDb();
        var asker = t.AddUser("ASK-1"); asker.Email = "asker@x.test";
        var admin = t.AddAdmin("ADM-1"); admin.Email = "boss@x.test";
        var person = t.AddUser("P-1"); person.Name = "Citra Person"; person.Email = "77700@x.test";
        var junk = t.AddUser("J-1"); junk.Name = "777001"; junk.Email = "j@x.test";
        t.Db.SaveChanges();
        var provider = new DirectorySearchProvider(t.Verify());

        var mine = await provider.SearchAsync(new SearchQuery(asker.Id, "77700", 1, 1), default);
        Assert.Equal(1, mine.Total);
        Assert.Equal("Citra Person", Assert.Single(mine.Items).Title);   // not an empty first page
        Assert.Equal(2, (await provider.SearchAsync(new SearchQuery(admin.Id, "77700", 1, 20), default)).Total);
    }

    [Fact]
    public async Task The_list_of_non_persons_is_kept_for_a_moment_when_a_cache_is_given()
    {
        using var t = new TestDb();
        var junk = t.AddUser("J-1"); junk.Name = "333333";
        t.Db.SaveChanges();
        using var cache = new MemoryCache(new MemoryCacheOptions());

        Assert.Equal([junk.Id], await HiddenAccounts.IdsAsync(t.Db, default, cache));
        junk.Name = "Now A Name";
        t.Db.SaveChanges();
        Assert.Equal([junk.Id], await HiddenAccounts.IdsAsync(t.Db, default, cache));
        Assert.Empty(await HiddenAccounts.IdsAsync(t.Db, default));
    }
}
