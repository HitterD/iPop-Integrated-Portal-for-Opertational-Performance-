using System.Net;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme B1, the Projects Table: every column moves / resizes / hides from its heading (Task and Status stay), the
/// preference is saved per user and project, subtasks open as rows, the Checkbox and Label cells, read-only.
public class ProjectTableB1ViewTests
{
    private const string PrefKey = "projects.cols.user.project";
    private static readonly Guid ProjectId = Guid.NewGuid(), GroupId = Guid.NewGuid();
    private static readonly ProjectFieldDto Approved = new(Guid.NewGuid(), ProjectId, "Approved", "Checkbox", [], 0);
    private static readonly ProjectFieldDto Vendor = new(Guid.NewGuid(), ProjectId, "Vendor", "Label", ["Acme", "Globex"], 1, ["#00c875", "#e2445c"]);

    private sealed class EmptyApi : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new EmptyApi()) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new TimerState(auth));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddSingleton(new ConfirmService());
        return ctx;
    }

    internal static ProjectTaskDto MkTask(string title, string status = "todo", Guid? parent = null, int subs = 0, int subsDone = 0, string? priority = "high") =>
        new(Guid.NewGuid(), ProjectId, parent, title, null, status, priority, null, DateTime.Today.AddDays(3),
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Owner",
            [], subs, subsDone, DateTime.UtcNow, DateTime.UtcNow, GroupId: GroupId);

    private static ProjectGroupDto Group() => new(GroupId, ProjectId, "Phase 1", "#34C759", 0, 2, 0, 0);

    private static IRenderedComponent<ProjectTableView> Render(BunitContext ctx, IReadOnlyList<ProjectTaskDto> tasks, bool readOnly = false,
        List<ProjectFieldDto>? fields = null, Dictionary<Guid, Dictionary<Guid, string>>? values = null, Action<ComponentParameterCollectionBuilder<ProjectTableView>>? more = null) =>
        ctx.Render<ProjectTableView>(p =>
        {
            p.Add(x => x.Tasks, tasks).Add(x => x.Groups, [Group()]).Add(x => x.ReadOnly, readOnly).Add(x => x.PrefKey, PrefKey)
                .Add(x => x.Fields, fields ?? []).Add(x => x.FieldValues, values ?? []).Add(x => x.CanManageGroups, !readOnly);
            more?.Invoke(p);
        });

    private static List<string> Head(IRenderedComponent<ProjectTableView> cut) =>
        cut.FindAll(".pv2-head > .pv2-hc").Select(e => e.GetAttribute("data-col")!).ToList();

    private static void OpenColMenu(IRenderedComponent<ProjectTableView> cut, string col) =>
        cut.Find($".pv2-hc[data-col='{col}'] .pv2-hc-menu").Click();

    private static List<string> MenuItems(IRenderedComponent<ProjectTableView> cut) =>
        cut.FindAll(".pv2-colmenu [role=menuitem]").Select(e => e.TextContent.Trim()).ToList();

    private static void Choose(IRenderedComponent<ProjectTableView> cut, string text) =>
        cut.FindAll(".pv2-colmenu [role=menuitem]").First(e => e.TextContent.Contains(text)).Click();

    private static List<string> Saved(BunitContext ctx) =>
        ctx.JSInterop.Invocations.Where(i => i.Identifier == "ipop.prefSet").Select(i => (string)i.Arguments[1]!).ToList();

    [Fact]
    public void Every_column_has_a_grip_and_a_menu_except_Task_has_no_grip()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        Assert.Equal(["task", "owner", "status", "due", "timeline", "priority", "progress"], Head(cut));
        Assert.Empty(cut.FindAll(".pv2-hc[data-col='task'] .pv2-col-grip"));
        Assert.Equal(6, cut.FindAll(".pv2-col-grip").Count);
        Assert.Equal(7, cut.FindAll(".pv2-hc-menu").Count);
        Assert.Equal(7, cut.FindAll(".plist-col-resize").Count);
    }

    [Fact]
    public void The_menu_never_offers_Hide_for_Task_or_Status_and_no_Move_for_Task()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        OpenColMenu(cut, "task");
        Assert.Equal(["Reset width"], MenuItems(cut));
        OpenColMenu(cut, "task"); // toggles closed
        OpenColMenu(cut, "status");
        Assert.Equal(["Move left", "Move right", "Reset width"], MenuItems(cut));
        OpenColMenu(cut, "status");
        OpenColMenu(cut, "owner");
        Assert.Equal(["Move left", "Move right", "Reset width", "Hide column"], MenuItems(cut));
        Assert.True(cut.FindAll(".pv2-colmenu [role=menuitem]")[0].HasAttribute("disabled")); // Owner is right after Task
    }

    [Fact]
    public void Hiding_a_built_in_column_removes_it_and_saves_the_choice_for_next_time()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        OpenColMenu(cut, "progress");
        Choose(cut, "Hide column");
        Assert.DoesNotContain("progress", Head(cut));
        Assert.Empty(cut.FindAll(".pv2-pbar"));
        var json = Assert.Single(Saved(ctx));
        Assert.Contains("\"progress\"", json);

        using var ctx2 = NewContext();
        ctx2.JSInterop.Setup<string?>("ipop.prefGet", PrefKey).SetResult(json);
        var again = Render(ctx2, [MkTask("A")]);
        Assert.DoesNotContain("progress", Head(again));
        Assert.Equal(6, Head(again).Count);
    }

    [Fact]
    public void A_saved_order_and_width_are_applied_on_load()
    {
        using var ctx = NewContext();
        ctx.JSInterop.Setup<string?>("ipop.prefGet", PrefKey).SetResult("{\"v\":2,\"order\":[\"task\",\"priority\",\"status\"],\"hidden\":[],\"widths\":{\"due\":180}}");
        var cut = Render(ctx, [MkTask("A")]);
        Assert.Equal(["task", "priority", "status", "owner", "due", "timeline", "progress"], Head(cut));
        Assert.Contains("var(--pv2cw-due, 180px)", cut.Find(".pv2-head").GetAttribute("style"));
        Assert.Contains("var(--pv2cw-due, 180px)", cut.Find(".pv2-task").GetAttribute("style")); // body rows share the template
    }

    [Fact]
    public void Move_right_in_the_menu_reorders_and_saves()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        OpenColMenu(cut, "owner");
        Choose(cut, "Move right");
        Assert.Equal(["task", "status", "owner", "due", "timeline", "priority", "progress"], Head(cut));
        Assert.Contains("\"order\":[\"task\",\"status\",\"owner\"", Assert.Single(Saved(ctx)));
    }

    [Fact]
    public async Task A_finished_column_drag_and_resize_from_the_script_are_applied_and_saved()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        await cut.InvokeAsync(() => cut.Instance.ColumnMoved("progress", "owner", false));
        Assert.Equal(["task", "progress", "owner", "status", "due", "timeline", "priority"], Head(cut));
        await cut.InvokeAsync(() => cut.Instance.ColumnMoved("task", "owner", false)); // nothing moves in front of Task, nothing saved
        await cut.InvokeAsync(() => cut.Instance.ColumnResized("due", 9999));
        Assert.Contains($"var(--pv2cw-due, {ProjectTableColumns.MaxWidth}px)", cut.Find(".pv2-head").GetAttribute("style"));
        Assert.Equal(2, Saved(ctx).Count);
        await cut.InvokeAsync(() => cut.Instance.ColumnResized("no-such-column", 200));
        Assert.Equal(2, Saved(ctx).Count);
    }

    [Fact]
    public void The_arrow_keys_resize_a_column_and_double_click_resets_it()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        cut.Find(".plist-col-resize[data-col='due']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Contains("var(--pv2cw-due, 120px)", cut.Find(".pv2-head").GetAttribute("style")); // 104 default + 16
        cut.Find(".plist-col-resize[data-col='due']").DoubleClick();
        Assert.Contains("var(--pv2cw-due, 104px)", cut.Find(".pv2-head").GetAttribute("style"));
    }

    [Fact]
    public void Viewer_can_arrange_the_columns_but_has_no_selection_or_add_column_or_delete_field()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")], readOnly: true, fields: [Vendor]);
        Assert.Empty(cut.FindAll(".pv2-cb"));
        Assert.Empty(cut.FindAll(".pv2-plus"));
        OpenColMenu(cut, ProjectTableColumns.FieldKey(Vendor.Id));
        Assert.Contains("Hide column", MenuItems(cut)); // a view preference, kept in this browser only
        Assert.DoesNotContain(MenuItems(cut), m => m.Contains("Delete"));
    }

    [Fact]
    public void Task_is_pinned_in_the_head_every_row_and_the_stylesheet()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, [MkTask("A")]);
        Assert.NotNull(cut.Find(".pv2-head > .pv2-hc.pv2-h-task.pv2-stick"));
        Assert.NotNull(cut.Find(".pv2-task > .pv2-name.pv2-stick"));
        Assert.NotNull(cut.Find(".pv2-task > .pv2-edge.pv2-stick"));
        Assert.NotNull(cut.Find(".pv2-task > .pv2-lead.pv2-stick"));
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src/IPop.Web/wwwroot/css/v6/projects-table-cols.css"));
        Assert.Contains(".pv2-stick { position: sticky;", css);
        Assert.Contains(".pv2-root .pv2-tbl { overflow-x: auto;", css);
    }

    // ---- subtasks as rows ----

    private static (ProjectTaskDto Parent, ProjectTaskDto K1, ProjectTaskDto K2, ProjectTaskDto Other) Family()
    {
        var parent = MkTask("Data migration", subs: 2, subsDone: 1);
        return (parent, MkTask("Export SKUs", "done", parent.Id, priority: null), MkTask("Clean units", "todo", parent.Id, priority: null), MkTask("Other task"));
    }

    [Fact]
    public void Subtasks_open_as_indented_rows_under_their_task_and_close_again()
    {
        using var ctx = NewContext();
        var (parent, k1, k2, other) = Family();
        var cut = Render(ctx, [parent, k1, k2, other]);
        Assert.Equal(2, cut.FindAll(".pv2-task").Count); // subtasks are not top-level rows while closed
        Assert.Empty(cut.FindAll(".pv2-subrow"));

        cut.Find(".pv2-twisty.on").Click();
        var rows = cut.FindAll(".pv2-task").Select(r => r.QuerySelector(".pv2-tt")!.TextContent).ToList();
        Assert.Equal(4, rows.Count);
        Assert.Equal("Data migration", rows[0]);
        Assert.Equal(new[] { "Export SKUs", "Clean units" }.Order(), rows.Skip(1).Take(2).Order()); // under the parent, before the next task
        Assert.Equal("Other task", rows[3]);
        Assert.Equal(2, cut.FindAll(".pv2-subrow").Count);
        Assert.Contains(cut.FindAll(".pv2-subrow").Select(r => r.ClassName), c => c!.Contains("is-done"));
        Assert.Equal("true", cut.Find(".pv2-twisty.on").GetAttribute("aria-expanded"));

        cut.Find(".pv2-twisty.on").Click();
        Assert.Empty(cut.FindAll(".pv2-subrow"));
    }

    [Fact]
    public void The_one_of_three_badge_opens_the_subtasks_and_a_task_without_any_still_adds_one()
    {
        using var ctx = NewContext();
        var (parent, k1, k2, other) = Family();
        (Guid, string)? added = null;
        var cut = Render(ctx, [parent, k1, k2, other], more: p => p.Add(x => x.OnQuickAddSubtask, a => added = a));
        cut.FindAll(".pv2-sub")[0].Click();
        Assert.Equal(2, cut.FindAll(".pv2-subrow").Count);

        cut.FindAll(".pv2-sub")[1].Click(); // "Other task" has no subtasks: the add popover, not rows
        Assert.Equal(2, cut.FindAll(".pv2-subrow").Count);
        cut.Find("input[placeholder='Add subtask…']").Change("Pack boxes");
        cut.Find("input[placeholder='Add subtask…']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Equal((other.Id, "Pack boxes"), added);
    }

    [Fact]
    public void A_subtask_row_has_its_own_status_owner_due_but_leaves_the_other_columns_empty()
    {
        using var ctx = NewContext();
        var (parent, k1, k2, other) = Family();
        var cut = Render(ctx, [parent, k1, k2, other], fields: [Approved, Vendor]);
        cut.Find(".pv2-twisty.on").Click();
        var sub = cut.FindAll(".pv2-subrow")[0];
        Assert.NotNull(sub.QuerySelector(".pv2-st"));
        Assert.NotNull(sub.QuerySelector(".pv2-owner"));
        Assert.NotNull(sub.QuerySelector(".pv2-due"));
        Assert.Null(sub.QuerySelector(".pv2-pri, .pv2-pbar, .pv2-tl, .pf-check, .project-field-cell, .pv2-sub, .pv2-timer"));
        Assert.Equal("false", sub.GetAttribute("draggable")); // a subtask is moved with its parent
    }

    [Fact]
    public void Add_subtask_line_sits_under_the_last_subtask_for_writers_only()
    {
        using var ctx = NewContext();
        var (parent, k1, k2, other) = Family();
        (Guid, string)? added = null;
        var cut = Render(ctx, [parent, k1, k2, other], more: p => p.Add(x => x.OnQuickAddSubtask, a => added = a));
        cut.Find(".pv2-twisty.on").Click();
        var input = cut.Find(".pv2-subadd input");
        input.Input("Third step");
        input.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Equal((parent.Id, "Third step"), added);

        using var ctx2 = NewContext();
        var viewer = Render(ctx2, [parent, k1, k2, other], readOnly: true);
        viewer.Find(".pv2-twisty.on").Click();
        Assert.Equal(2, viewer.FindAll(".pv2-subrow").Count);
        Assert.Empty(viewer.FindAll(".pv2-subadd"));
        Assert.All(viewer.FindAll(".pv2-subrow .pv2-st"), b => Assert.True(b.HasAttribute("disabled")));
    }

    [Fact]
    public void A_visible_subtask_can_be_ticked_for_the_bulk_bar()
    {
        using var ctx = NewContext();
        var (parent, k1, k2, other) = Family();
        IReadOnlySet<Guid>? selection = null;
        var cut = Render(ctx, [parent, k1, k2, other], more: p => p.Add(x => x.OnSelectionChanged, s => selection = s));
        cut.Find(".pv2-twisty.on").Click();
        cut.FindAll(".pv2-subrow .pv2-cb")[0].Click();
        var picked = Assert.Single(selection!);
        Assert.Contains(picked, new[] { k1.Id, k2.Id });
        cut.Find(".pv2-row.pv2-head .pv2-cb").Click(); // select all: the open subtasks are in it
        Assert.Equal(4, selection!.Count);
    }

    // ---- Checkbox and Label cells ----

    [Fact]
    public void Checkbox_cell_toggles_true_and_back_to_empty()
    {
        using var ctx = NewContext();
        var t = MkTask("A");
        (Guid, Guid, string?)? saved = null;
        var values = new Dictionary<Guid, Dictionary<Guid, string>>();
        var cut = Render(ctx, [t], fields: [Approved], values: values, more: p => p.Add(x => x.OnSetFieldValue, v => saved = (v.TaskId, v.FieldId, v.Value)));
        var box = cut.Find(".pf-check");
        Assert.Equal("false", box.GetAttribute("aria-checked"));
        box.Click();
        Assert.Equal((t.Id, Approved.Id, "true"), saved);

        using var ctx2 = NewContext();
        var on = Render(ctx2, [t], fields: [Approved], values: new() { [t.Id] = new() { [Approved.Id] = "true" } },
            more: p => p.Add(x => x.OnSetFieldValue, v => saved = (v.TaskId, v.FieldId, v.Value)));
        Assert.Equal("true", on.Find(".pf-check").GetAttribute("aria-checked"));
        Assert.Contains("on", on.Find(".pf-check").ClassName);
        on.Find(".pf-check").Click();
        Assert.Equal((t.Id, Approved.Id, (string?)null), saved);
    }

    [Fact]
    public void Checkbox_is_read_only_for_a_Viewer()
    {
        using var ctx = NewContext();
        var t = MkTask("A");
        var calls = 0;
        var cut = Render(ctx, [t], readOnly: true, fields: [Approved], more: p => p.Add(x => x.OnSetFieldValue, _ => calls++));
        Assert.True(cut.Find(".pf-check").HasAttribute("disabled"));
        cut.Find(".pf-check").Click();
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Label_cell_shows_the_chosen_option_as_a_coloured_pill_and_an_empty_one_as_a_dash()
    {
        using var ctx = NewContext();
        var t1 = MkTask("A"); var t2 = MkTask("B");
        var cut = Render(ctx, [t1, t2], fields: [Vendor], values: new() { [t1.Id] = new() { [Vendor.Id] = "Globex" } });
        var pill = cut.Find(".pf-pill");
        Assert.Equal("Globex", pill.TextContent.Trim());
        Assert.Contains("--c:#e2445c", pill.GetAttribute("style"));
        Assert.Single(cut.FindAll(".pf-pill"));
        Assert.Contains("—", cut.FindAll(".project-field-cell.pf-label")[1].TextContent);
    }

    [Fact]
    public void Heading_of_a_field_can_be_deleted_by_a_writer_only()
    {
        using var ctx = NewContext();
        Guid? deleted = null;
        var cut = Render(ctx, [MkTask("A")], fields: [Vendor], more: p => p.Add(x => x.OnDeleteField, id => deleted = id));
        OpenColMenu(cut, ProjectTableColumns.FieldKey(Vendor.Id));
        Choose(cut, "Delete field");
        Assert.Equal(Vendor.Id, deleted);
    }

    [Fact]
    public void Clicking_a_Label_cell_opens_its_options_straight_away()
    {
        using var ctx = NewContext();
        var t = MkTask("A");
        var cut = Render(ctx, [t], fields: [Vendor], values: new() { [t.Id] = new() { [Vendor.Id] = "Acme" } });
        cut.Find(".pf-pill").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".app-select.open"))); // no second click on the select
        Assert.Equal(["—", "Acme", "Globex"], cut.FindAll(".app-select-opt").Select(o => o.TextContent.Trim()));
    }

    [Fact]
    public void Escape_clears_the_selection_unless_a_menu_is_open()
    {
        using var ctx = NewContext();
        var t = MkTask("A");
        IReadOnlySet<Guid>? selection = new HashSet<Guid> { t.Id };
        var cut = Render(ctx, [t], more: p => p.Add(x => x.SelectedIds, new HashSet<Guid> { t.Id }).Add(x => x.OnSelectionChanged, s => selection = s));
        OpenColMenu(cut, "owner");
        cut.Find(".pv2-root").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Single(selection!); // the open menu comes first
        cut.Find(".plist-backdrop").Click();
        cut.Find(".pv2-root").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(selection!);

        using var ctx2 = NewContext();
        var none = Render(ctx2, [t]);
        Assert.Null(none.Find(".pv2-root").GetAttribute("onkeydown")); // nothing selected: keys are not sent to .NET
    }

    [Fact]
    public void Field_cells_are_given_the_value_not_the_word_value()
    {
        // `Value="value"` on a string parameter is the literal text "value"; it must be `Value="@value"`.
        var root = Path.Combine(RepoRoot(), "src/IPop.Web/Components/Projects");
        foreach (var file in Directory.GetFiles(root, "*.razor"))
            Assert.DoesNotContain("Value=\"value\"", File.ReadAllText(file));
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
