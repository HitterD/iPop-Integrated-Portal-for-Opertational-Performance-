using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme C (web): the Unscheduled section, the View menu, folded groups as summary bars and dropping an undated task on
/// the timeline (preview + apply + Undo through the reschedule endpoints).
public class GanttUnscheduledLayoutTests
{
    private static readonly DateTime Mon = new(2026, 11, 2);
    internal static readonly Guid G1 = Guid.NewGuid(), G2 = Guid.NewGuid();
    private static readonly Guid A = Guid.NewGuid(), U1 = Guid.NewGuid(), U2 = Guid.NewGuid(), Sub = Guid.NewGuid();

    internal static GanttRowDto Row(Guid id, Guid g, string title, DateTime? s, DateTime? e, Guid? parent = null, int days = 0) =>
        new(id, g, parent, "1.1", title, "To do", null, "todo", "normal", s, e, s is null ? 0 : 3, 0, [], false, null, null, null, null, null, null, null, [], false, days);

    internal static GanttV2Dto Dto(params GanttRowDto[] rows) => new(
        new GanttV2ProjectDto(Guid.NewGuid(), "ERP", null, null), new GanttWindowDto(Mon, Mon.AddDays(20)),
        [new GanttGroupDto(G1, "Plan", "#2e9d6b", 0), new GanttGroupDto(G2, "Build", "#2f6fed", 1)],
        rows, [new GanttMilestoneDto(Guid.NewGuid(), "Go-live", Mon.AddDays(16), null, [], false)], [], [], [], Mon.AddDays(16), [], null, null);

    [Fact]
    public void Undated_top_level_tasks_move_to_an_Unscheduled_section_at_the_bottom()
    {
        var dto = Dto(Row(A, G1, "Kick-off", Mon, Mon.AddDays(2)), Row(U1, G1, "Print templates", null, null, days: 3), Row(U2, G2, "Backup check", null, null, days: 2));
        var l = GanttLayout.Build(dto);
        Assert.Equal(["Plan", "Kick-off", "Build", "Milestones", "Go-live", "Unscheduled", "Print templates", "Backup check"], l.Lines.Select(x => x.Title).ToArray());
        Assert.True(l.HasUnscheduled);
        Assert.All(l.Lines.Where(x => x.Kind == GanttLineKind.Unscheduled), x => { Assert.Null(x.Start); Assert.Equal(GanttLayout.UnscheduledGroupId, x.GroupId); });
        // The dot colour of a row is its own group's.
        Assert.Equal("#2e9d6b", l.Lines.Single(x => x.Id == U1).Color);
        Assert.Equal("#2f6fed", l.Lines.Single(x => x.Id == U2).Color);
        Assert.Equal(2, l.Lines.Single(x => x.Id == GanttLayout.UnscheduledGroupId).Count);
        Assert.Equal(8, l.VisibleRows);
    }

    [Fact]
    public void Group_lines_count_their_tasks_not_their_checklist_items()
    {
        var dto = Dto(Row(A, G1, "Parent", Mon, Mon.AddDays(2)), Row(Sub, G1, "Checklist item", null, null, parent: A));
        var plan = GanttLayout.Build(dto).Lines.Single(x => x.Id == G1);
        Assert.Equal(1, plan.Count);
        // An undated checklist item stays under its parent, it is not an Unscheduled task.
        Assert.False(GanttLayout.Build(dto).HasUnscheduled);
        Assert.Contains(GanttLayout.Build(dto).Lines, x => x.Id == Sub && x.Kind == GanttLineKind.Task);
    }

    [Fact]
    public void Switching_Unscheduled_off_or_filtering_removes_the_section()
    {
        var dto = Dto(Row(A, G1, "Kick-off", Mon, Mon.AddDays(2)), Row(U1, G1, "Print templates", null, null));
        Assert.False(GanttLayout.Build(dto, showUnscheduled: false).HasUnscheduled);
        Assert.DoesNotContain(GanttLayout.Build(dto, showUnscheduled: false).Lines, x => x.Id == U1);
        var filtered = GanttLayout.Build(dto, keepTask: r => r.Title.Contains("Kick"), filtering: true);
        Assert.False(filtered.HasUnscheduled);
    }

    [Fact]
    public void Only_undated_tasks_still_give_a_chart_with_the_section()
    {
        var l = GanttLayout.Build(Dto(Row(U1, G1, "Print templates", null, null)) with { Milestones = [] });
        Assert.False(l.HasDates);
        Assert.True(l.HasUnscheduled);
    }

    [Fact]
    public void Collapsing_the_Unscheduled_section_pulls_its_rows_onto_its_line()
    {
        var dto = Dto(Row(A, G1, "Kick-off", Mon, Mon.AddDays(2)), Row(U1, G1, "Print templates", null, null));
        var l = GanttLayout.Build(dto, collapsed: new HashSet<Guid> { GanttLayout.UnscheduledGroupId });
        var head = l.Lines.Single(x => x.Id == GanttLayout.UnscheduledGroupId);
        Assert.True(l.Lines.Single(x => x.Id == U1).Hidden);
        Assert.Equal(head.Y, l.Lines.Single(x => x.Id == U1).Y);
        Assert.Equal(head.Y + 1, l.VisibleRows);
    }
}

public class GanttUnscheduledViewTests
{
    private static readonly DateTime Mon = new(2026, 11, 2);
    private static readonly Guid G1 = GanttUnscheduledLayoutTests.G1, G2 = GanttUnscheduledLayoutTests.G2;
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), U1 = Guid.NewGuid(), U2 = Guid.NewGuid();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static GanttV2Dto Dto() => GanttUnscheduledLayoutTests.Dto(
        GanttUnscheduledLayoutTests.Row(A, G1, "Kick-off", Mon, Mon.AddDays(2)),
        GanttUnscheduledLayoutTests.Row(B, G2, "Build it", Mon.AddDays(4), Mon.AddDays(9)),
        GanttUnscheduledLayoutTests.Row(U1, G1, "Print templates", null, null, days: 3),
        GanttUnscheduledLayoutTests.Row(U2, G2, "Backup check", null, null, days: 2));

    private sealed class Api(GanttV2Dto dto) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = [];
        public HttpStatusCode PreviewStatus { get; set; } = HttpStatusCode.OK;
        public IReadOnlyList<GanttConflictDto> PreviewConflicts { get; set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((r.Method, path, body));
            if (r.Method == HttpMethod.Get && path.EndsWith("/gantt/v2")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(dto) };
            if (path.EndsWith("/reschedule/preview") || path.EndsWith("/reschedule/apply"))
            {
                if (PreviewStatus != HttpStatusCode.OK) return new HttpResponseMessage(PreviewStatus) { Content = JsonContent.Create(new { code = "forbidden" }) };
                var req = JsonDocument.Parse(body).RootElement;
                var id = req.GetProperty("taskId").GetGuid();
                var start = req.GetProperty("newStart").GetDateTime();
                var preview = new ReschedulePreviewDto([new RescheduleChangeDto(id, "Print templates", null, null, start, start.AddDays(2))],
                    req.GetProperty("mode").GetString() == "single" ? PreviewConflicts : [], start.AddDays(2), Mon.AddDays(16));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(preview) };
            }
            if (path.EndsWith("/reschedule/revert")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RescheduleRevertResultDto(1)) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) };
        }
    }

    private static BunitContext Ctx(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        return ctx;
    }

    private static IRenderedComponent<ProjectGanttView> Render(BunitContext ctx, bool ro = false, List<Guid>? sink = null, Guid? pid = null) =>
        ctx.Render<ProjectGanttView>(p => p.Add(x => x.ProjectId, pid ?? Guid.NewGuid()).Add(x => x.ReadOnly, ro).Add(x => x.CanManage, !ro).Add(x => x.Today, Mon.AddDays(3))
            .Add(x => x.OnOpenTask, EventCallback.Factory.Create<Guid>(ctx, id => sink?.Add(id))));

    private static void Ready(IRenderedComponent<ProjectGanttView> cut) => cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pv2g-bar")), Wait);
    private static void OpenView(IRenderedComponent<ProjectGanttView> cut)
    {
        if (cut.FindAll(".pv2g-vmenu").Count == 0)
        {
            cut.Find(".pv2g-viewbtn").Click();
            cut.WaitForElement(".pv2g-vmenu", Wait);
        }
    }

    // ── Unscheduled section ──
    [Fact]
    public void Unscheduled_rows_list_the_undated_tasks_with_a_grip_for_editors_and_none_for_a_viewer()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        var rows = cut.FindAll(".pv2g-row.un");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["3", "2"], rows.Select(r => r.GetAttribute("data-days")));
        Assert.All(rows, r => Assert.Contains("No dates", r.TextContent));
        Assert.All(rows, r => Assert.Contains("can", r.ClassList));
        Assert.Equal(2, cut.FindAll(".pv2g-row.un .pv2g-grip").Count);
        Assert.Contains("Unscheduled", cut.FindAll(".pv2g-row.g").Last().TextContent);
        Assert.Contains("Drag a task onto the timeline", cut.Find(".pv2g-unlane").TextContent);
        Assert.Empty(cut.FindAll(".pv2g-unband.hid"));

        using var ctx2 = Ctx(new Api(Dto()));
        var viewer = Render(ctx2, ro: true);
        Ready(viewer);
        Assert.Equal(2, viewer.FindAll(".pv2g-row.un").Count);
        Assert.Empty(viewer.FindAll(".pv2g-grip"));
        Assert.All(viewer.FindAll(".pv2g-row.un"), r => Assert.DoesNotContain("can", r.ClassList));
        Assert.DoesNotContain("Drag a task", viewer.Find(".pv2g-unlane").TextContent);
    }

    [Fact]
    public void Clicking_the_name_of_an_unscheduled_task_opens_it()
    {
        var opened = new List<Guid>();
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx, sink: opened);
        Ready(cut);
        cut.Find(".pv2g-row.un .pv2g-nm").Click();
        cut.WaitForAssertion(() => Assert.Equal([U1], opened), Wait);
    }

    [Fact]
    public void Folding_the_Unscheduled_section_hides_its_rows()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        cut.FindAll(".pv2g-row.g").Last().Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".pv2g-row.un.hid").Count), Wait);
    }

    // ── View menu ──
    [Fact]
    public void The_four_layer_buttons_are_gone_from_the_toolbar_and_live_in_one_View_menu()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        Assert.Empty(cut.FindAll(".pv2g-tb .pv2g-vm"));
        Assert.Equal("4", cut.Find(".pv2g-vcount").TextContent.Trim());
        Assert.Empty(cut.FindAll(".pv2g-vmenu"));
        cut.Find(".pv2g-viewbtn").Click();
        var menu = cut.WaitForElement(".pv2g-vmenu", Wait);
        foreach (var t in new[] { "Critical path", "Baseline", "Slack", "WBS numbers", "Unscheduled tasks", "Collapse all groups", "Expand all" })
            Assert.Contains(t, menu.TextContent);
        Assert.Equal(["crit", "base", "slack", "wbs", "unsched"], cut.FindAll(".pv2g-vm").Select(b => b.GetAttribute("data-layer")));
        Assert.All(cut.FindAll(".pv2g-vm"), b => Assert.Equal("true", b.GetAttribute("aria-checked")));
        Assert.Equal("true", cut.Find(".pv2g-viewbtn").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void Switching_a_layer_updates_the_badge_remembers_it_and_Unscheduled_hides_the_section()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        OpenView(cut);
        cut.Find(".pv2g-vm[data-layer='slack']").Click();
        cut.WaitForAssertion(() => Assert.Equal("3", cut.Find(".pv2g-vcount").TextContent.Trim()), Wait);
        Assert.Equal("false", cut.Find(".pv2g-vm[data-layer='slack']").GetAttribute("aria-checked"));
        cut.Find(".pv2g-vm[data-layer='unsched']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pv2g-row.un")), Wait);
        Assert.Empty(cut.FindAll(".pv2g-unlane"));
        Assert.Equal("3", cut.Find(".pv2g-vcount").TextContent.Trim());   // Unscheduled is a row switch, not one of the four layers
        var saved = ctx.JSInterop.Invocations.Where(i => i.Identifier == "localStorage.setItem" && (string?)i.Arguments[0] == ProjectGanttView.PrefsKey).Select(i => (string)i.Arguments[1]!).ToList();
        Assert.Contains(saved, v => v.Contains("\"slack\":false") && v.Contains("\"unsched\":false"));
        cut.Find(".pv2g-vm[data-layer='unsched']").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".pv2g-row.un").Count), Wait);
    }

    [Fact]
    public void Saved_layer_choices_come_back()
    {
        using var ctx = Ctx(new Api(Dto()));
        ctx.JSInterop.Setup<string?>("localStorage.getItem", ProjectGanttView.PrefsKey).SetResult("{\"crit\":true,\"base\":false,\"slack\":false,\"wbs\":true,\"zoom\":\"Week\",\"unsched\":false}");
        var cut = Render(ctx);
        Ready(cut);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pv2g-row.un")), Wait);
        Assert.Equal("2", cut.Find(".pv2g-vcount").TextContent.Trim());
    }

    [Fact]
    public void Collapse_all_folds_every_group_into_a_summary_bar_with_its_task_count_and_Expand_all_opens_them()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        Assert.Empty(cut.FindAll(".pv2g-gcol"));
        Assert.Equal("1", cut.FindAll(".pv2g-row.g")[0].QuerySelector(".pv2g-gcnt")!.TextContent);   // Plan: Kick-off (the undated one is under Unscheduled)
        OpenView(cut);
        cut.FindAll(".pv2g-vbtns button").First(b => b.TextContent.Contains("Collapse")).Click();
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".pv2g-gcol").Count), Wait);
        Assert.Equal(["Plan · 1 task", "Build · 1 task", "Milestones · 1 milestone"], cut.FindAll(".pv2g-gcol").Select(x => x.TextContent.Trim()));
        Assert.Empty(cut.FindAll(".pv2g-vmenu"));   // the menu closes after the action
        Assert.Equal(3, cut.FindAll(".pv2g-row.g.col").Count);   // Plan, Build and Milestones
        Assert.Empty(cut.FindAll(".pv2g-row.un.hid"));                                              // the Unscheduled section keeps its own switch
        Assert.Equal(2, cut.FindAll(".pv2g-bar.hid").Count);
        OpenView(cut);
        cut.FindAll(".pv2g-vbtns button").First(b => b.TextContent.Contains("Expand")).Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pv2g-gcol")), Wait);
        Assert.Empty(cut.FindAll(".pv2g-bar.hid"));
    }

    [Fact]
    public void Folded_groups_are_remembered_per_user_and_project()
    {
        using var ctx = Ctx(new Api(Dto()));
        var cut = Render(ctx);
        Ready(cut);
        cut.FindAll(".pv2g-row.g")[0].Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pv2g-gcol")), Wait);
        var saved = ctx.JSInterop.Invocations.Where(i => i.Identifier == "localStorage.setItem" && ((string?)i.Arguments[0] ?? "").StartsWith("ipop.gantt.collapsed.")).ToList();
        Assert.Contains(saved, i => ((string)i.Arguments[1]!).Contains(G1.ToString()));

    }

    [Fact]
    public void A_saved_fold_comes_back_when_the_project_opens_again()
    {
        var pid = Guid.NewGuid();
        using var ctx = Ctx(new Api(Dto()));
        ctx.JSInterop.Setup<string?>("localStorage.getItem", $"ipop.gantt.collapsed.anon.{pid}").SetResult($"[\"{G1}\",\"{Guid.NewGuid()}\"]");
        var cut = Render(ctx, pid: pid);
        Ready(cut);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pv2g-gcol")), Wait);   // the unknown id is ignored
        Assert.Contains("Plan", cut.Find(".pv2g-gcol").TextContent);
        Assert.Single(cut.FindAll(".pv2g-row.g.col"));
    }

    // ── drop on the timeline ──
    private static int DayOf(IRenderedComponent<ProjectGanttView> cut, DateTime d) => (d.Date - DateTime.Parse(cut.Find(".pv2g-wrap").GetAttribute("data-origin")!)).Days;

    [Fact]
    public async Task Dropping_an_unscheduled_task_previews_applies_and_offers_Undo_that_clears_its_dates_again()
    {
        var api = new Api(Dto());
        using var ctx = Ctx(api);
        var cut = Render(ctx);
        Ready(cut);
        Assert.NotNull(cut.Find(".pv2g-wrap").GetAttribute("data-origin"));
        var day = DayOf(cut, Mon.AddDays(19));   // Sat 21 Nov: the drop says Mon 23 Nov, where the server starts it
        await cut.InvokeAsync(() => cut.Instance.OnUnscheduledDropped(U1.ToString(), day));
        cut.WaitForAssertion(() => Assert.Contains("Scheduled", cut.Find(".pv2g-toast").TextContent), Wait);
        List<(HttpMethod Method, string Path, string Body)> calls;
        lock (api.Calls) calls = api.Calls.Where(c => c.Method == HttpMethod.Post).ToList();
        Assert.Equal(["preview", "apply"], calls.Select(c => c.Path.Split('/').Last()));
        foreach (var c in calls)
        {
            var json = JsonDocument.Parse(c.Body).RootElement;
            Assert.Equal(U1, json.GetProperty("taskId").GetGuid());
            Assert.Equal("single", json.GetProperty("mode").GetString());
            Assert.Equal(Mon.AddDays(21), json.GetProperty("newStart").GetDateTime().Date);   // rolled to the next working day
            Assert.Equal(JsonValueKind.Null, json.GetProperty("newDue").ValueKind);   // the server gives it the estimate or 3 days
        }
        Assert.Contains("Print templates", cut.Find(".pv2g-toast").TextContent);
        cut.Find(".pv2g-toast button").Click();   // Undo
        cut.WaitForAssertion(() => Assert.Contains(api.Calls, c => c.Path.EndsWith("/reschedule/revert")), Wait);
        var revert = JsonDocument.Parse(api.Calls.Last(c => c.Path.EndsWith("/reschedule/revert")).Body).RootElement.GetProperty("changes")[0];
        Assert.Equal(U1, revert.GetProperty("taskId").GetGuid());
        Assert.Equal(JsonValueKind.Null, revert.GetProperty("start").ValueKind);
        Assert.Equal(JsonValueKind.Null, revert.GetProperty("due").ValueKind);
        cut.WaitForAssertion(() => Assert.Contains("Undone", cut.Find(".pv2g-toast").TextContent), Wait);
    }

    [Fact]
    public async Task A_drop_that_breaks_a_link_asks_first_and_Move_all_sends_the_cascade()
    {
        var api = new Api(Dto()) { PreviewConflicts = [new GanttConflictDto(U1, B)] };
        using var ctx = Ctx(api);
        var cut = Render(ctx);
        Ready(cut);
        await cut.InvokeAsync(() => cut.Instance.OnUnscheduledDropped(U1.ToString(), DayOf(cut, Mon.AddDays(5))));
        cut.WaitForAssertion(() => Assert.Contains("Schedule", cut.Find(".pv2g-toast").TextContent), Wait);
        Assert.DoesNotContain(api.Calls, c => c.Path.EndsWith("/reschedule/apply"));   // nothing written before the answer
        var labels = cut.FindAll(".pv2g-toast button").Select(b => b.TextContent.Trim()).ToList();
        Assert.Equal(["Only this task", "Move all", "Cancel"], labels);
        cut.FindAll(".pv2g-toast button").First(b => b.TextContent.Contains("Move all")).Click();
        cut.WaitForAssertion(() => Assert.Contains(api.Calls, c => c.Path.EndsWith("/reschedule/apply")), Wait);
        var apply = JsonDocument.Parse(api.Calls.First(c => c.Path.EndsWith("/reschedule/apply")).Body).RootElement;
        Assert.Equal("cascade", apply.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task A_viewer_cannot_drop_and_a_refusal_from_the_server_is_said_plainly()
    {
        var api = new Api(Dto());
        using var ctx = Ctx(api);
        var viewer = Render(ctx, ro: true);
        Ready(viewer);
        await viewer.InvokeAsync(() => viewer.Instance.OnUnscheduledDropped(U1.ToString(), 20));
        Assert.DoesNotContain(api.Calls, c => c.Method == HttpMethod.Post);   // read-only never even asks

        var api2 = new Api(Dto()) { PreviewStatus = HttpStatusCode.Forbidden };
        using var ctx2 = Ctx(api2);
        var cut = Render(ctx2);
        Ready(cut);
        await cut.InvokeAsync(() => cut.Instance.OnUnscheduledDropped(U1.ToString(), 20));
        cut.WaitForAssertion(() => Assert.Contains("view this plan but not change it", cut.Find(".pv2g-toast").TextContent), Wait);
    }

    [Fact]
    public async Task Only_a_task_of_the_Unscheduled_section_can_be_dropped()
    {
        var api = new Api(Dto());
        using var ctx = Ctx(api);
        var cut = Render(ctx);
        Ready(cut);
        await cut.InvokeAsync(() => cut.Instance.OnUnscheduledDropped(A.ToString(), 20));      // a dated task
        await cut.InvokeAsync(() => cut.Instance.OnUnscheduledDropped("not-a-guid", 20));
        Assert.DoesNotContain(api.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public void Only_undated_tasks_still_show_the_chart_with_the_section_instead_of_the_empty_state()
    {
        var dto = GanttUnscheduledLayoutTests.Dto(GanttUnscheduledLayoutTests.Row(U1, G1, "Print templates", null, null, days: 3)) with { Milestones = [] };
        using var ctx = Ctx(new Api(dto));
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pv2g-row.un")), Wait);
        Assert.DoesNotContain("Add dates to your tasks", cut.Markup);
        Assert.NotNull(cut.Find(".pv2g-wrap").GetAttribute("data-origin"));
    }
}
