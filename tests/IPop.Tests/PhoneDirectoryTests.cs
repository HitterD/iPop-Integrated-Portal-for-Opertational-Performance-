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
    public void People_rows_show_title_case_placement_presence_and_one_chat_action_without_identity_fields()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        Employee? opened = null, chatted = null;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { Person() })
            .Add(x => x.OnOpen, person => opened = person).Add(x => x.OnChat, person => chatted = person));
        Assert.Contains("Jane Smith", cut.Markup);
        var second = cut.Find(".m-directory-label small").TextContent;
        Assert.Contains("ICT · Sepanjang", second);
        Assert.Contains("Ext. 1204", second);
        Assert.Equal("Online", cut.Find(".m-directory-st").TextContent);
        Assert.NotNull(cut.Find(".m-directory-presence.on"));
        Assert.DoesNotContain("SECRET-NIK", cut.Find(".m-directory-row").TextContent);
        Assert.DoesNotContain("SECRET POSITION", cut.Markup);
        Assert.Equal(2, cut.FindAll(".m-directory-row button").Count);   // open, Chat; Call lives in the profile
        cut.Find("button[aria-label='Chat with Jane Smith']").Click();
        cut.Find(".m-directory-person").Click();
        Assert.Equal(Person(), opened);
        Assert.Equal(Person(), chatted);
    }

    [Fact]
    public void Offline_has_no_label_and_search_highlights_without_injecting_html()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { Person("<script>Jane</script>") with { Status = "off" } }).Add(x => x.Query, "Jane"));
        Assert.Equal("Jane", cut.Find("mark").TextContent);
        Assert.Empty(cut.FindAll("script"));
        Assert.Empty(cut.FindAll(".m-directory-st"));
    }

    [Fact]
    public void Search_inside_a_unit_lists_that_unit_first_under_its_name()
    {
        using var ctx = new BunitContext();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.Query, "jane").Add(x => x.Sections,
            new PeoplePhone.Section[] { new("In Packing", []), new("Other departments", [Person()]) }));
        var headings = cut.FindAll(".m-directory-letter");
        Assert.StartsWith("In Packing", headings[0].TextContent.Trim());
        Assert.StartsWith("Other departments", headings[1].TextContent.Trim());
        Assert.Equal(["0", "1"], headings.Select(h => h.QuerySelector("span")!.TextContent));
        Assert.Equal("No match in this department", cut.Find(".m-directory-none").TextContent);
        Assert.Single(cut.FindAll(".m-directory-row"));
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

    /// Rows are 64 px and headings 30 px: an emptied chunk keeps exactly its height.
    [Fact]
    public async Task Only_chunks_near_the_screen_are_drawn_and_the_others_keep_their_height()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()));
        Assert.Equal(48, cut.FindAll(".m-directory-row, .m-directory-letter").Count);
        Assert.Equal(4, cut.FindAll(".m-directory-gap").Count);      // 100 people + 26 letters = 6 chunks of 24
        Assert.Equal("A", cut.Find(".m-directory-letter").TextContent.Trim());
        var rows = cut.FindAll("[data-chunk='0'] .m-directory-row").Count;
        var headings = cut.FindAll("[data-chunk='0'] .m-directory-letter").Count;

        await cut.InvokeAsync(() => cut.Instance.OnChunks([new(0, false), new(5, true)]));
        Assert.Equal($"height:{rows * 64 + headings * 30}px", cut.Find("[data-chunk='0']").GetAttribute("style"));
        Assert.Contains("Z Person 099", cut.Find("[data-chunk='5']").TextContent);
    }

    /// The rail jumps with these: where each letter starts inside the list, in pixels.
    [Fact]
    public void The_list_says_where_every_letter_starts()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, Company()));
        var letters = cut.Find(".m-directory-people").GetAttribute("data-letters")!;
        Assert.StartsWith($"A:0;B:{30 + 4 * 64};", letters);
        Assert.Contains("Z:", letters);
        // A short list or search results have no letters.
        cut.Render(p => p.Add(x => x.People, Company()).Add(x => x.Query, "person"));
        Assert.Equal("", cut.Find(".m-directory-people").GetAttribute("data-letters"));
    }

    private static int[] DrawnChunks(IRenderedComponent<PeoplePhone> cut) =>
        cut.FindAll(".m-directory-chunk").Where(c => !c.ClassList.Contains("m-directory-gap")).Select(c => int.Parse(c.GetAttribute("data-chunk")!)).ToArray();

    /// A status filter adds or drops people while the list is being read: the rows on screen must not blank out.
    [Fact]
    public async Task Someone_leaving_or_joining_keeps_the_rows_on_screen_and_only_a_new_question_starts_from_the_top()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var people = Company();
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, people).Add(x => x.Scope, "online"));
        await cut.InvokeAsync(() => cut.Instance.OnChunks([new(0, false), new(1, false), new(3, true), new(4, true)]));   // reading the middle
        Assert.Equal([3, 4], DrawnChunks(cut));

        cut.Render(p => p.Add(x => x.People, people.Where((_, i) => i != 2).ToList()).Add(x => x.Scope, "online"));   // one went offline
        Assert.Equal([3, 4], DrawnChunks(cut));
        cut.Render(p => p.Add(x => x.People, people).Add(x => x.Scope, "online"));                                   // and came back
        Assert.Equal([3, 4], DrawnChunks(cut));

        cut.Render(p => p.Add(x => x.People, people).Add(x => x.Scope, "busy"));
        Assert.Equal([0, 1], DrawnChunks(cut));
    }

    /// The first 120 are replaced by everyone, and a data change downloads the list again: the reader stays put.
    [Fact]
    public async Task A_longer_or_freshly_downloaded_list_keeps_the_rows_on_screen()
    {
        using var ctx = new BunitContext(); ctx.Services.AddScoped<PhotoViewerState>(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var everyone = Company();
        var cut = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, everyone.Take(60).ToList()));
        await cut.InvokeAsync(() => cut.Instance.OnChunks([new(0, false), new(1, true), new(2, true)]));
        Assert.Equal([1, 2], DrawnChunks(cut));

        cut.Render(p => p.Add(x => x.People, everyone));
        Assert.Equal([1, 2], DrawnChunks(cut));

        // Same people, a new list object, one status different: only that row's data moves.
        var again = everyone.ToList();
        again[30] = again[30] with { Status = "busy" };
        cut.Render(p => p.Add(x => x.People, again));
        Assert.Equal([1, 2], DrawnChunks(cut));
        Assert.Single(cut.FindAll(".m-directory-presence.busy"));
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
        Assert.Equal(48, cut.FindAll(".m-directory-row, .m-directory-letter").Count);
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
