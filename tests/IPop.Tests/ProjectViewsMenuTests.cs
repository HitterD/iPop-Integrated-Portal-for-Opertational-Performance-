using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace IPop.Tests;

/// Theme D2 (web): the Views button and popover, what a saved view says about itself, and the state it keeps.
public class ProjectViewsMenuTests
{
    private static readonly Guid P = Guid.NewGuid(), Me = Guid.NewGuid(), Dewi = Guid.NewGuid(), G1 = Guid.NewGuid(), F1 = Guid.NewGuid(), S1 = Guid.NewGuid();

    private static ProjectViewSummary.Context Ctx() => new(
        [new ProjectGroupDto(G1, P, "Build", "#00c875", 0, 0, 0, 0)],
        [new ProjectMemberDto(Me, null, "Rina", "owner", DateTime.UtcNow), new ProjectMemberDto(Dewi, null, "Dewi", "member", DateTime.UtcNow)],
        [new ProjectStatusOptionDto(S1, "Stuck", "#e2445c", "doing", 1, 0)],
        [new ProjectFieldDto(F1, P, "Vendor", "Text", [], 0)], Me);

    private static ProjectSavedViewDto V(string name, string state, bool mine = true, bool shared = false, bool def = false, string owner = "Rina") =>
        new(Guid.NewGuid(), P, mine ? Me : Dewi, owner, name, shared, state, 0, mine, def);

    private static readonly string TableState = """{"tab":"1","overdue":true,"myTasks":true,"cols":{"v":2,"order":["task","owner","due"],"hidden":["status","progress","timeline","priority"],"widths":{}}}""";

    private static IRenderedComponent<ProjectViewsMenu> Render(BunitContext ctx, List<ProjectSavedViewDto> views, Action<ComponentParameterCollectionBuilder<ProjectViewsMenu>>? more = null,
        bool canSave = true, bool canShare = true, string surface = "table") =>
        ctx.Render<ProjectViewsMenu>(p =>
        {
            p.Add(x => x.Views, views).Add(x => x.Context, Ctx()).Add(x => x.CanSave, canSave).Add(x => x.CanShare, canShare).Add(x => x.Surface, surface);
            more?.Invoke(p);
        });

    private static void OpenIt(IRenderedComponent<ProjectViewsMenu> cut) => cut.Find("[data-act=views-open]").Click();

    // ───────── summaries ─────────

    [Fact]
    public void Summary_says_the_type_the_filters_the_columns_and_who_shared_it()
    {
        var c = Ctx();
        Assert.Equal("Table · Person: me · Overdue · columns: Task, Owner, Due, Status, Vendor", ProjectViewSummary.Summary(V("a", TableState), c));
        Assert.Equal("Board · Group: Build · by Dewi", ProjectViewSummary.Summary(V("b", $$$"""{"tab":"0","groupId":"{{{G1}}}"}""", mine: false, shared: true, owner: "Dewi"), c));
        Assert.Equal("Gantt · 2 groups folded · Month", ProjectViewSummary.Summary(V("c", $$$"""{"tab":"7","zoom":"Month","collapsed":{"gantt":["{{{G1}}}","{{{Guid.NewGuid()}}}"]}}"""), c));
        Assert.Equal("Table · Person: Dewi · Status: Stuck · High priority · Search: printer",
            ProjectViewSummary.Summary(V("d", $$$"""{"tab":"1","assigneeId":"{{{Dewi}}}","status":"{{{S1}}}","priority":"high","search":"printer"}"""), c));
        Assert.Equal("", ProjectViewSummary.Summary(V("broken", "not json"), c));
    }

    [Fact]
    public void Summary_lists_a_custom_column_by_name_and_never_a_nik()
    {
        var state = $$$"""{"tab":"1","cols":{"v":2,"order":["task","f-{{{F1}}}"],"hidden":["owner","status","due","timeline","priority","progress"]}}""";
        var text = ProjectViewSummary.Summary(V("x", state), Ctx());
        Assert.Equal("Table · columns: Task, Vendor, Status", text);   // the saved order first; Status can never be hidden
        Assert.DoesNotContain("nik", text, StringComparison.OrdinalIgnoreCase);
    }

    // ───────── state ─────────

    [Fact]
    public void State_round_trips_and_leaves_out_the_parts_not_chosen()
    {
        var s = ProjectViewState.Parse($$$"""{"tab":"1","overdue":true,"groupId":"{{{G1}}}","cols":{"v":2,"order":["task","due"],"hidden":["owner"],"widths":{"task":300}},"collapsed":{"table":["{{{G1}}}"]}}""")!;
        Assert.True(s.HasFilters); Assert.True(s.HasColumns); Assert.True(s.HasFolded);
        var all = ProjectViewState.Parse(s.ToJson())!;
        Assert.Equal(300, all.Cols!.Widths["task"]); Assert.Equal([G1], all.TableCollapsed);
        var onlyFilters = ProjectViewState.Parse(s.ToJson(filters: true, columns: false, folded: false))!;
        Assert.False(onlyFilters.HasColumns); Assert.False(onlyFilters.HasFolded); Assert.True(onlyFilters.Overdue);
        var noFilters = ProjectViewState.Parse(s.ToJson(filters: false, columns: true, folded: true))!;
        Assert.False(noFilters.HasFilters); Assert.True(noFilters.HasColumns);
        Assert.Null(ProjectViewState.Parse("[1]")); Assert.Null(ProjectViewState.Parse("nope")); Assert.Null(ProjectViewState.Parse(""));
        Assert.Equal(s.FilterKey(), ProjectViewState.Parse(s.ToJson(true, false, false))!.FilterKey());
    }

    // ───────── the popover ─────────

    [Fact]
    public void Lists_my_views_and_shared_views_with_icons_summaries_and_the_default_badge()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var mine = V("My open tasks", TableState, def: true);
        var shared = V("Go-live board", """{"tab":"0"}""", mine: false, shared: true, owner: "Dewi");
        var cut = Render(ctx, [mine, shared], p => p.Add(x => x.ActiveViewId, shared.Id));
        Assert.Contains("Views: Go-live board", cut.Find("[data-act=views-open]").TextContent);
        OpenIt(cut);
        Assert.Equal(["My views", "Shared with project"], cut.FindAll(".pvm-h[data-section]").Select(h => h.TextContent));
        var rows = cut.FindAll(".pvm-row");
        Assert.Equal(2, rows.Count);
        Assert.Contains("Table · Person: me · Overdue · columns: Task, Owner, Due", rows[0].TextContent);
        Assert.NotNull(rows[0].QuerySelector("[data-badge=default]"));
        Assert.Null(rows[1].QuerySelector("[data-badge=default]"));
        Assert.Contains("Board · by Dewi", rows[1].TextContent);
        Assert.Contains("on", rows[1].ClassName);
        Assert.Equal("kanban", rows[1].QuerySelector("i")!.GetAttribute("data-lucide"));   // the tab's own icon
        Assert.Equal("table", rows[0].QuerySelector("i")!.GetAttribute("data-lucide"));
    }

    [Fact]
    public void Clicking_a_view_applies_it_and_closes_the_popover()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var v = V("Late", TableState);
        ProjectSavedViewDto? applied = null;
        var cut = Render(ctx, [v], p => p.Add(x => x.OnApply, EventCallback.Factory.Create<ProjectSavedViewDto>(ctx, x => applied = x)));
        OpenIt(cut);
        cut.Find("[data-act=apply]").Click();
        Assert.Equal(v.Id, applied!.Id);
        Assert.Empty(cut.FindAll(".pvm-pop"));
    }

    [Fact]
    public void Save_form_sends_the_name_the_chosen_parts_share_and_default()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ProjectViewSaveArgs? saved = null;
        var cut = Render(ctx, [], p => p.Add(x => x.FilterHints, ["Person", "Overdue"]).Add(x => x.OnSave, EventCallback.Factory.Create<ProjectViewSaveArgs>(ctx, x => saved = x)));
        OpenIt(cut);
        Assert.Contains("Person, Overdue", cut.Find("[data-part=filters]").ParentElement!.TextContent);
        cut.Find("[data-field=name]").Input("Vendor follow-up");
        cut.Find("[data-part=columns]").Change(false);
        cut.Find("[data-part=share]").Change(true);
        cut.Find("[data-part=default]").Change(true);
        cut.Find("[data-act=save]").Click();
        Assert.Equal(new ProjectViewSaveArgs("Vendor follow-up", true, false, true, true, true), saved);
    }

    [Fact]
    public void Save_needs_a_name_and_offers_only_the_parts_this_view_has()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var calls = 0;
        var cut = Render(ctx, [], p => p.Add(x => x.OnSave, EventCallback.Factory.Create<ProjectViewSaveArgs>(ctx, _ => calls++)), surface: "board");
        OpenIt(cut);
        Assert.Empty(cut.FindAll("[data-part=columns]"));           // columns belong to the Table
        Assert.Contains("Done column", cut.Find("[data-part=folded]").ParentElement!.TextContent);
        cut.Find("[data-act=save]").Click();
        Assert.Equal(0, calls);
        Assert.Contains("Give the view a name", cut.Markup);
        var overview = Render(ctx, [], surface: "overview");
        OpenIt(overview);
        Assert.Empty(overview.FindAll("[data-part=columns], [data-part=folded]"));
    }

    [Fact]
    public void A_viewer_sees_the_views_and_the_default_switch_but_no_save_rename_share_or_delete()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var shared = V("Team", """{"tab":"1"}""", mine: false, shared: true, owner: "Dewi");
        (ProjectSavedViewDto View, bool On)? def = null;
        var cut = Render(ctx, [shared], p => p.Add(x => x.OnDefault, EventCallback.Factory.Create<(ProjectSavedViewDto, bool)>(ctx, x => def = x)), canSave: false, canShare: false);
        OpenIt(cut);
        Assert.Empty(cut.FindAll("[data-act=save]"));
        Assert.Empty(cut.FindAll("[data-field=name]"));
        cut.Find("[data-act=more]").Click();
        Assert.Equal(["default"], cut.FindAll(".pvm-menu [data-act]").Select(b => b.GetAttribute("data-act")));
        cut.Find("[data-act=default]").Click();
        Assert.Equal((shared.Id, true), (def!.Value.View.Id, def.Value.On));
    }

    [Fact]
    public void Row_menu_for_my_view_and_for_a_shared_view_of_someone_else()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var mine = V("Mine", """{"tab":"1"}""");
        var theirs = V("Theirs", """{"tab":"1"}""", mine: false, shared: true, owner: "Dewi");
        var cut = Render(ctx, [mine, theirs]);
        OpenIt(cut);
        cut.FindAll("[data-act=more]")[0].Click();
        Assert.Equal(["default", "rename", "share", "delete"], cut.FindAll(".pvm-menu [data-act]").Select(b => b.GetAttribute("data-act")));
        cut.FindAll("[data-act=more]")[1].Click();
        Assert.Equal(["default", "delete"], cut.FindAll(".pvm-menu [data-act]").Select(b => b.GetAttribute("data-act")));   // owner/manager may delete a shared one
        var plain = Render(ctx, [mine, theirs], canShare: false);
        OpenIt(plain);
        plain.FindAll("[data-act=more]")[0].Click();
        Assert.Equal(["default", "rename", "delete"], plain.FindAll(".pvm-menu [data-act]").Select(b => b.GetAttribute("data-act")));   // a member cannot share
        plain.FindAll("[data-act=more]")[1].Click();
        Assert.Equal(["default"], plain.FindAll(".pvm-menu [data-act]").Select(b => b.GetAttribute("data-act")));
    }

    [Fact]
    public void Rename_with_Enter_and_make_default_report_the_view()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var mine = V("Mine", """{"tab":"1"}""", def: true);
        (ProjectSavedViewDto View, string Name)? renamed = null; (ProjectSavedViewDto View, bool On)? def = null;
        var cut = Render(ctx, [mine], p => p
            .Add(x => x.OnRename, EventCallback.Factory.Create<(ProjectSavedViewDto, string)>(ctx, x => renamed = x))
            .Add(x => x.OnDefault, EventCallback.Factory.Create<(ProjectSavedViewDto, bool)>(ctx, x => def = x)));
        OpenIt(cut);
        cut.Find("[data-act=more]").Click();
        Assert.Contains("Remove as default", cut.Find("[data-act=default]").TextContent);
        cut.Find("[data-act=default]").Click();
        Assert.False(def!.Value.On);
        cut.Find("[data-act=more]").Click();
        cut.Find("[data-act=rename]").Click();
        cut.Find(".pvm-rename").Input("Renamed");
        cut.Find(".pvm-rename").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal("Renamed", renamed!.Value.Name);
    }

    [Fact]
    public void An_empty_project_shows_only_the_save_form_and_a_viewer_gets_a_plain_note()
    {
        using var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render(ctx, []);
        OpenIt(cut);
        Assert.Empty(cut.FindAll(".pvm-row")); Assert.NotEmpty(cut.FindAll("[data-act=save]"));
        var viewer = Render(ctx, [], canSave: false);
        OpenIt(viewer);
        Assert.Contains("No saved views yet", viewer.Markup);
    }
}
