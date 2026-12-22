using Bunit;
using IPop.Web.Components.Phone.Directory;
using IPop.Web.Models;
using IPop.Web.Services;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace IPop.Tests;

public class PhoneDirectoryTests
{
    private static Employee Person(string name = "JANE SMITH") => new(name, "SECRET POSITION", "SECRET-NIK", "1204", "Office", "ICT", "ict", "Sepanjang", "sja", "Mary", "jane@example.invalid", "on", "#123528");

    [Fact]
    public void People_rows_show_title_case_placement_presence_and_dispatch_contact_actions_without_identity_fields()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Employee? opened = null, called = null, chatted = null;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { Person() })
            .Add(x => x.OnOpen, person => opened = person).Add(x => x.OnCall, person => called = person)
            .Add(x => x.OnChat, person => chatted = person));
        Assert.Contains("Jane Smith", cut.Markup);
        Assert.Contains("ICT · Sepanjang", cut.Markup);
        Assert.NotNull(cut.Find(".m-directory-presence.on"));
        Assert.DoesNotContain("SECRET-NIK", cut.Find(".m-directory-row").TextContent);
        Assert.DoesNotContain("SECRET POSITION", cut.Markup);
        cut.Find("button[aria-label='Chat with Jane Smith']").Click();
        cut.Find("button[aria-label='Call Jane Smith']").Click();
        cut.Find(".m-directory-person").Click();
        Assert.Equal(Person(), opened);
        Assert.Equal(Person(), called);
        Assert.Equal(Person(), chatted);
        Assert.NotNull(cut.Find("a[aria-label='Jump to J']"));
    }

    [Fact]
    public void Search_highlights_without_injecting_html_and_suggests_only_loaded_names()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { Person("<script>Jane</script>") }).Add(x => x.Query, "Jane"));
        Assert.Equal("Jane", cut.Find("mark").TextContent);
        Assert.Empty(cut.FindAll("script"));
        Assert.Equal("Dimas Pratama", DirectorySuggest.Find("dimas prtama", new[] { "Dimas Pratama", "Mary Smith" }));
        Assert.Null(DirectorySuggest.Find("zzzzzz", new[] { "Jane Smith" }));
        Assert.Null(DirectorySuggest.Find("", new[] { "Jane Smith" }));
    }

    [Fact]
    public void People_selection_is_separate_from_profile_and_exposes_string_aria_checked()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Employee? chosen = null;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { Person() }).Add(x => x.Selecting, true).Add(x => x.Selected, new HashSet<string> { Person().Nik }).Add(x => x.OnSelect, value => chosen = value));
        Assert.Equal("true", cut.Find("button[role=checkbox]").GetAttribute("aria-checked"));
        cut.Find("button[role=checkbox]").Click(); Assert.Equal(Person(), chosen);
    }

    [Fact]
    public void Person_detail_uses_real_contact_and_permission_checked_calendar_links_without_private_identity()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var favorite = false;
        var cut = ctx.Render<PersonPhone>(p => p.Add(x => x.Person, Person()).Add(x => x.CalendarUrl, "/calendar/person/token")
            .Add(x => x.MeetingUrl, "/calendar?new=1").Add(x => x.OnFavorite, () => favorite = true));
        Assert.DoesNotContain("SECRET POSITION", cut.Markup);
        Assert.DoesNotContain("SECRET-NIK", cut.Find(".ph-scroll").TextContent);
        Assert.Equal("/calendar/person/token", cut.Find("a[aria-label='View calendar']").GetAttribute("href"));
        Assert.Contains("Reports to", cut.Markup);
        Assert.Contains("Mary", cut.Markup);
        Assert.DoesNotContain("Office phone", cut.Markup); // No office phone exists in the API contract.
        cut.Find("button[aria-label='Favorite']").Click();
        Assert.True(favorite);
    }

    /// 100 people, A..Z, in name order; the whole company must never be drawn at once.
    private static List<Employee> Company() => Enumerable.Range(0, 100)
        .Select(i => Person($"{(char)('A' + i * 26 / 100)} PERSON {i:000}") with { Nik = $"N{i:000}" }).ToList();

    [Fact]
    public async Task Only_chunks_near_the_screen_are_drawn_and_the_others_keep_their_height()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()));
        Assert.Equal(48, cut.FindAll(".m-directory-row").Count);
        Assert.Equal(3, cut.FindAll(".m-directory-gap").Count);
        Assert.Equal("A", cut.Find(".m-directory-letter").TextContent);

        await cut.InvokeAsync(() => cut.Instance.OnChunks([new(0, false, 2112.5), new(4, true, 0)]));
        Assert.Equal(24 + 4, cut.FindAll(".m-directory-row").Count);
        Assert.Equal("height:2112.5px", cut.Find("[data-chunk='0']").GetAttribute("style"));
        Assert.Contains("Z Person 099", cut.Find("[data-chunk='4']").TextContent);
    }

    [Fact]
    public void The_letter_index_draws_the_letter_before_scrolling_to_it()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var module = ctx.JSInterop.SetupModule(invocation => invocation.Identifier == "import");
        module.Mode = JSRuntimeMode.Loose;
        string? jumped = null;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()).Add(x => x.Jump, letter => jumped = letter));
        Assert.Empty(cut.FindAll("#directory-letter-Z"));
        cut.Find("a[aria-label='Jump to Z']").Click();
        cut.WaitForAssertion(() => Assert.Equal("Z", jumped));
        cut.WaitForAssertion(() => Assert.Equal("Z", module.Invocations["land"].Single().Arguments[1]));
        Assert.NotEmpty(cut.FindAll("#directory-letter-Z"));
    }

    [Fact]
    public void A_presence_change_in_the_same_list_shows_without_a_new_list()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var people = Company();
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, people));
        people[0] = people[0] with { Status = "busy" };
        cut.Render(p => p.Add(x => x.People, people));
        Assert.NotNull(cut.Find(".m-directory-row .m-directory-presence.busy"));
    }

    [Fact]
    public void Without_the_scroll_watcher_everyone_is_still_listed()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); // strict JS: the module cannot load
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()));
        cut.WaitForAssertion(() => Assert.Equal(100, cut.FindAll(".m-directory-row").Count));
    }

    [Fact]
    public async Task A_failed_icon_pass_does_not_draw_everyone_and_the_watcher_stops_by_key()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupVoid("ipop.icons", _ => true).SetException(new Microsoft.JSInterop.JSException("no icons"));
        var module = ctx.JSInterop.SetupModule(invocation => invocation.Identifier == "import");
        module.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()));
        Assert.Equal(48, cut.FindAll(".m-directory-row").Count);
        var key = Assert.IsType<string>(module.Invocations["sync"].First().Arguments[0]);
        await ctx.DisposeComponentsAsync();
        Assert.Equal(key, module.Invocations["stop"].Single().Arguments[0]);
    }

    private static DirectoryPageDto Page(int total, params string[] names) => new(total, 1, 500,
        names.Select(n => new DirectoryEmployeeDto(n, n, null, null, null, null, null, null, n + "@example.invalid", null, null, "off", null, null, false)).ToArray());

    [Fact]
    public async Task A_page_that_fails_is_asked_again_before_the_list_is_given_up()
    {
        var calls = new List<int>();
        var all = await DirectoryMemberFetch.LoadAllAsync(page =>
        {
            calls.Add(page);
            if (calls.Count == 2) return Task.FromResult<DirectoryPageDto?>(null);
            if (calls.Count == 3) throw new HttpRequestException("dropped");
            return Task.FromResult<DirectoryPageDto?>(Page(2, "P" + page));
        }, () => true, TimeSpan.Zero);
        Assert.Equal([1, 2, 2, 2], calls);
        Assert.True(all!.Value.Complete);
        Assert.Equal(2, all.Value.Items.Count);
    }

    [Fact]
    public async Task A_page_that_keeps_failing_keeps_what_arrived_and_says_it_is_incomplete()
    {
        var calls = 0;
        var all = await DirectoryMemberFetch.LoadAllAsync(
            page => { calls++; return Task.FromResult(page == 1 ? Page(3, "P1") : null); }, () => true, TimeSpan.Zero);
        Assert.Equal(4, calls); // page 1, then three tries of page 2
        Assert.False(all!.Value.Complete);
        Assert.Equal("P1", Assert.Single(all.Value.Items).Name);
        Assert.Null(await DirectoryMemberFetch.LoadAllAsync(_ => Task.FromResult<DirectoryPageDto?>(null), () => false, TimeSpan.Zero));
    }

    [Fact]
    public void Departments_keep_site_occurrences_and_expand_separately_from_selection()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        var nav = new DirectoryNavigation();
        nav.Nodes.AddRange(new[] {
            new DirectoryNavNode("s", "site", "s", "s", "Sepanjang", 12, 0, null),
            new DirectoryNavNode("s/d", "dept", "d", "s", "ICT", 12, 1, "s"),
            new DirectoryNavNode("s/d/u", "div", "u", "s", "Network", 5, 2, "s/d") });
        nav.Expanded.Add("s");
        DirectoryNavNode? selected = null;
        var cut = ctx.Render<DepartmentsPhone>(p => p.Add(x => x.Navigation, nav)
            .Add(x => x.OnSelect, node => selected = node)
            .Add(x => x.OnToggle, node => { if (!nav.Expanded.Add(node.Key)) nav.Expanded.Remove(node.Key); }));
        Assert.Contains("Sepanjang", cut.Markup);
        Assert.Empty(cut.FindAll("button[data-node='s/d/u']"));
        cut.Find("button[aria-label='Expand ICT']").Click();
        Assert.Null(selected);
        cut.Find("button[data-node='s/d/u']").Click();
        Assert.Equal("Network", selected?.Name);
    }
}
