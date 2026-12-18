using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Phone.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme B1: the Add column panel (Checkbox and Label), the bulk bar wording + Duplicate, and the phone List per group.
[Collection("AvatarPhotos")] // the phone rows show avatars; AvatarPhotos is a static cache
public class ProjectTableB1PanelsTests : IDisposable
{
    public void Dispose() => AvatarPhotos.Clear();

    private static BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    // ---- Add column ----

    [Fact]
    public void Add_column_lists_the_seven_types_and_marks_Formula_and_File_as_later()
    {
        using var ctx = NewContext();
        var cut = ctx.Render<ProjectAddFieldPanel>();
        Assert.Equal(["Text", "Number", "Label", "Date", "People", "Checkbox", "Link"], cut.FindAll("[role=option] b").Select(b => b.TextContent.Trim().Split("new")[0].Trim()).ToList());
        Assert.Equal(2, cut.FindAll(".pv2-ac-type.later").Count);
        Assert.All(cut.FindAll(".pv2-ac-type.later"), l => Assert.Equal("true", l.GetAttribute("aria-disabled")));
        Assert.Contains("new", cut.Find("[role=option]:nth-of-type(6)").TextContent);
        Assert.True(cut.Find(".pv2-ac-go").HasAttribute("disabled")); // no name yet
    }

    [Fact]
    public void A_Checkbox_column_sends_just_a_name_and_type()
    {
        using var ctx = NewContext();
        CreateProjectFieldRequest? sent = null;
        var cut = ctx.Render<ProjectAddFieldPanel>(p => p.Add(x => x.OnCreate, r => sent = r));
        cut.FindAll("[role=option]").First(o => o.TextContent.Contains("Checkbox")).Click();
        cut.Find("input[aria-label='Field name']").Input("Approved");
        cut.Find(".pv2-ac-go").Click();
        Assert.Equal("Approved", sent!.Name);
        Assert.Equal("Checkbox", sent.Type);
        Assert.Null(sent.Options);
        Assert.Null(sent.OptionColors);
    }

    [Fact]
    public void A_Label_column_needs_named_options_and_sends_each_name_with_its_palette_colour()
    {
        using var ctx = NewContext();
        CreateProjectFieldRequest? sent = null;
        var cut = ctx.Render<ProjectAddFieldPanel>(p => p.Add(x => x.OnCreate, r => sent = r));
        cut.FindAll("[role=option]").First(o => o.TextContent.Contains("Label")).Click();
        Assert.Equal(2, cut.FindAll(".pv2-ac-opt").Count);
        cut.Find("input[aria-label='Field name']").Input("Vendor");
        Assert.True(cut.Find(".pv2-ac-go").HasAttribute("disabled")); // options still unnamed
        cut.Find("input[aria-label='Option 1 name']").Input("Acme");
        cut.Find("input[aria-label='Option 2 name']").Input("Globex");
        cut.Find(".pv2-ac-add").Click();
        cut.Find("input[aria-label='Option 3 name']").Input("Initech");
        cut.Find("button[aria-label='Colour of option 3']").Click();
        cut.Find(".pv2-ac-pal button[aria-label='Colour #e2445c']").Click();
        cut.Find("button[aria-label='Remove option 2']").Click();
        cut.Find(".pv2-ac-go").Click();
        Assert.Equal("Label", sent!.Type);
        Assert.Equal(["Acme", "Initech"], sent.Options);
        Assert.Equal(2, sent.OptionColors!.Count);
        Assert.Equal("#e2445c", sent.OptionColors[1]);
        Assert.NotEqual(sent.OptionColors[0], sent.OptionColors[1]);
        Assert.All(sent.OptionColors, c => Assert.Contains(c, ProjectStatusUi.Palette));
    }

    [Fact]
    public void Enter_in_the_name_adds_the_column_and_Escape_closes_the_panel()
    {
        using var ctx = NewContext();
        CreateProjectFieldRequest? sent = null; var closed = false;
        var cut = ctx.Render<ProjectAddFieldPanel>(p => p.Add(x => x.OnCreate, r => sent = r).Add(x => x.OnClose, () => closed = true));
        cut.Find("input[aria-label='Field name']").Input("Notes");
        cut.Find("input[aria-label='Field name']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Equal(("Notes", "Text"), (sent!.Name, sent.Type));
        cut.Find("input[aria-label='Field name']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.True(closed);
    }

    // ---- bulk bar ----

    [Fact]
    public void Bulk_bar_says_Owner_and_Move_to_group_and_has_Duplicate()
    {
        using var ctx = NewContext();
        var groups = new List<ProjectGroupDto> { new(Guid.NewGuid(), Guid.NewGuid(), "A", "#0A84FF", 0, 1, 0, 0), new(Guid.NewGuid(), Guid.NewGuid(), "B", "#34C759", 1, 0, 0, 0) };
        (string, string?)? action = null;
        var cut = ctx.Render<ProjectBulkBar>(p => p.Add(x => x.Count, 2).Add(x => x.Groups, groups).Add(x => x.OnAction, a => action = a));
        var labels = cut.FindAll(".pbulk-btn").Select(b => b.TextContent.Trim()).ToList();
        Assert.Equal(["Status", "Owner", "Due", "Move to group", "Priority", "Duplicate", "Delete"], labels);
        cut.FindAll(".pbulk-btn").First(b => b.TextContent.Contains("Duplicate")).Click();
        Assert.Equal(("duplicate", (string?)null), action);

        var one = ctx.Render<ProjectBulkBar>(p => p.Add(x => x.Count, 1).Add(x => x.Groups, groups.Take(1).ToList()));
        Assert.DoesNotContain("Move to group", one.Markup); // one group: nothing to move to
    }

    [Fact]
    public void Bulk_bar_Duplicate_waits_while_busy()
    {
        using var ctx = NewContext();
        var calls = 0;
        var cut = ctx.Render<ProjectBulkBar>(p => p.Add(x => x.Count, 1).Add(x => x.Busy, true).Add(x => x.OnAction, _ => calls++));
        cut.FindAll(".pbulk-btn").First(b => b.TextContent.Contains("Duplicate")).Click();
        Assert.Equal(0, calls);
    }

    // ---- phone List ----

    private static readonly Guid Project = Guid.NewGuid(), G1 = Guid.NewGuid(), G2 = Guid.NewGuid(), Me = Guid.NewGuid();
    private static readonly ProjectStatusOptionDto Working = new(Guid.NewGuid(), "Working on it", "#fdab3d", "doing", 1, 0);
    private static readonly ProjectStatusOptionDto Stuck = new(Guid.NewGuid(), "Stuck", "#e2445c", "doing", 2, 0);

    private static ProjectTaskDto T(string title, Guid group, ProjectStatusOptionDto opt, Guid? parent = null, int subs = 0, int done = 0, int dueIn = 3, string? priority = null, bool mine = false) =>
        new(Guid.NewGuid(), Project, parent, title, null, opt.Stage, priority, null, DateTime.Today.AddDays(dueIn), null, null, 0, null, false, null, false, null,
            Guid.NewGuid(), "Creator", mine ? [new ProjectTaskAssigneeDto(Me, null, "Me Myself", null, DateTime.UtcNow)] : [], subs, done,
            DateTime.UtcNow, DateTime.UtcNow, GroupId: group, StatusOptionId: opt.Id);

    private static List<ProjectGroupDto> Groups() =>
        [new(G1, Project, "Preparation", "#0A84FF", 0, 2, 0, 0), new(G2, Project, "Build & test", "#34C759", 1, 2, 0, 0), new(Guid.NewGuid(), Project, "Empty one", "#8E8E93", 2, 0, 0, 0)];

    [Fact]
    public void Phone_list_groups_tasks_shows_the_project_status_and_marks_late_ones()
    {
        using var ctx = NewContext();
        var a = T("Map receiving flow", G1, Working, mine: true);
        var b = T("Approve printer", G1, Stuck, dueIn: -2, priority: "high");
        var c = T("Barcode driver", G2, Working, priority: "urgent");
        var all = new List<ProjectTaskDto> { a, b, c };
        var cut = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, all).Add(x => x.AllTasks, all).Add(x => x.Groups, Groups()).Add(x => x.StatusOptions, [Working, Stuck]).Add(x => x.CurrentUserId, Me));
        Assert.Equal(["Preparation", "Build & test"], cut.FindAll(".m-ptl-gh b").Select(e => e.TextContent).ToList()); // the empty group is left out
        var rows = cut.FindAll(".m-ptl-row");
        Assert.Equal(3, rows.Count);
        Assert.Equal("Working on it", rows[0].QuerySelector(".m-ptl-st")!.TextContent);
        Assert.Contains("--st:#fdab3d", rows[0].GetAttribute("style"));
        Assert.Equal("Stuck", rows[1].QuerySelector(".m-ptl-st")!.TextContent);
        Assert.NotNull(rows[1].QuerySelector(".m-ptl-due.overdue"));
        Assert.Null(rows[0].QuerySelector(".m-ptl-due.overdue"));
        Assert.Equal("High", rows[1].QuerySelector(".m-ptl-pri")!.TextContent);
        Assert.Equal("Urgent", rows[2].QuerySelector(".m-ptl-pri")!.TextContent);
        Assert.NotNull(rows[0].QuerySelector(".m-ptl-who"));
        Assert.DoesNotContain("todo ·", cut.Markup); // no technical stage codes
    }

    [Fact]
    public void Phone_list_group_folds_and_the_badge_opens_the_subtasks()
    {
        using var ctx = NewContext();
        var parent = T("Data migration", G2, Working, subs: 2, done: 1);
        var s1 = T("Export SKUs", G2, Working, parent.Id); var s2 = T("Clean units", G2, Stuck, parent.Id);
        var all = new List<ProjectTaskDto> { parent, s1, s2 };
        ProjectTaskDto? opened = null;
        var cut = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, all).Add(x => x.AllTasks, all).Add(x => x.Groups, Groups()).Add(x => x.StatusOptions, [Working, Stuck]).Add(x => x.OnOpen, t => opened = t));
        Assert.Single(cut.FindAll(".m-ptl-row")); // subtasks are not rows of their own
        Assert.Equal("1/2", cut.Find(".m-ptl-subs").TextContent.Trim());
        Assert.Equal("false", cut.Find(".m-ptl-subs").GetAttribute("aria-expanded"));
        cut.Find(".m-ptl-subs").Click();
        Assert.Equal(2, cut.FindAll(".m-ptl-sub").Count);
        Assert.Equal(["Clean units", "Export SKUs"], cut.FindAll(".m-ptl-stt").Select(e => e.TextContent).ToList()); // by title
        cut.FindAll(".m-ptl-sub")[0].Click();
        Assert.Equal(s2.Id, opened!.Id);
        cut.Find(".m-ptl-open").Click();
        Assert.Equal(parent.Id, opened.Id);

        cut.Find(".m-ptl-gh").Click(); // fold the group
        Assert.Empty(cut.FindAll(".m-ptl-row"));
        Assert.Equal("false", cut.Find(".m-ptl-gh").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void Phone_list_chips_count_everything_and_report_the_pick()
    {
        using var ctx = NewContext();
        var mineLate = T("Mine, late", G1, Working, dueIn: -1, mine: true);
        var other = T("Someone else's", G1, Working);
        var kid = T("A subtask", G1, Working, mineLate.Id, mine: true);
        var all = new List<ProjectTaskDto> { mineLate, other, kid };
        var picked = new List<string>(); var filter = 0;
        var cut = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, all).Add(x => x.AllTasks, all).Add(x => x.Groups, Groups()).Add(x => x.CurrentUserId, Me)
            .Add(x => x.OnQuick, c => picked.Add(c)).Add(x => x.OnFilter, () => filter++));
        string Chip(string k) => cut.Find($"[data-chip={k}]").TextContent.Trim();
        Assert.Equal("All 2", Chip("all")); // subtasks are not counted as tasks
        Assert.Equal("My tasks 1", Chip("mine"));
        Assert.Equal("Late 1", Chip("late"));
        Assert.Equal("true", cut.Find("[data-chip=all]").GetAttribute("aria-pressed"));
        cut.Find("[data-chip=mine]").Click(); cut.Find("[data-chip=late]").Click(); cut.Find("[data-chip=all]").Click(); cut.Find("[data-chip=filter]").Click();
        Assert.Equal(["mine", "late", "all"], picked);
        Assert.Equal(1, filter);

        var late = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, [mineLate]).Add(x => x.AllTasks, all).Add(x => x.Groups, Groups()).Add(x => x.OverdueOnly, true));
        Assert.Equal("true", late.Find("[data-chip=late]").GetAttribute("aria-pressed"));
        Assert.Equal("false", late.Find("[data-chip=all]").GetAttribute("aria-pressed"));
    }

    [Fact]
    public void Phone_list_falls_back_to_the_four_stages_and_says_when_nothing_matches()
    {
        using var ctx = NewContext();
        var stage = new ProjectStatusOptionDto(Guid.Empty, "x", "#8b9198", "todo", 0, 0);
        var t = T("Plain task", G1, stage) with { StatusOptionId = null };
        var cut = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, [t]).Add(x => x.AllTasks, [t]).Add(x => x.Groups, Groups()));
        Assert.Equal("To Do", cut.Find(".m-ptl-st").TextContent.Trim());
        var none = ctx.Render<TaskListPhone>(p => p.Add(x => x.Tasks, []).Add(x => x.AllTasks, [t]).Add(x => x.Groups, Groups()));
        Assert.Contains("No tasks match the filters.", none.Markup);
    }

    [Fact]
    public void Page_phone_List_uses_the_grouped_list_and_the_chips_flip_the_two_filters()
    {
        var root = ProjectTableB1ViewTests.RepoRoot();
        var page = File.ReadAllText(Path.Combine(root, "src/IPop.Web/Pages/Projects.razor"));
        Assert.Contains("<TaskListPhone ", page);
        Assert.DoesNotContain("<ListRow Title=\"@task.Title\"", page); // the old plain rows with "todo · medium"
        Assert.Contains("OnQuick=\"SetPhoneQuickFilter\"", page);
        var chips = File.ReadAllText(Path.Combine(root, "src/IPop.Web/Pages/Projects.Phone.cs"));
        Assert.Contains("myTasksOnly = chip == \"mine\"", chips);
        Assert.Contains("overdueOnly = chip == \"late\"", chips);
    }
}
