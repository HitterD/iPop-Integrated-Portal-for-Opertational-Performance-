using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Bunit.Rendering;
using IPop.Application.Projects;
using IPop.Web.Components.Phone.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme A2 in the browser components: the "Status set" row of the Statuses modal (apply, save as a set, delete)
/// and the phone Board that reads the project's own statuses per category.
public class ProjectStatusSetUiTests
{
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly ProjectStatusOptionDto NotStarted = new(Guid.NewGuid(), "Not started", "#c4c4c4", "todo", 100, 1);
    private static readonly ProjectStatusOptionDto Working = new(Guid.NewGuid(), "Working on it", "#fdab3d", "doing", 200, 2);
    private static readonly ProjectStatusOptionDto Stuck = new(Guid.NewGuid(), "Stuck", "#e2445c", "doing", 300, 1);
    private static readonly ProjectStatusOptionDto Ready = new(Guid.NewGuid(), "Ready to check", "#579bfc", "review", 400, 4);
    private static readonly ProjectStatusOptionDto Done = new(Guid.NewGuid(), "Done", "#00c875", "done", 500, 3);
    private static List<ProjectStatusOptionDto> Standard => [NotStarted, Working, Stuck, Ready, Done];

    private static ProjectStatusSetDto Built(Guid id) => ProjectStatusSetCatalog.All.Where(b => b.Id == id)
        .Select(b => new ProjectStatusSetDto(b.Id, b.Name, true, false, null, null, null, b.Statuses)).Single();
    private static readonly Guid MyId = Guid.NewGuid();
    private static readonly ProjectStatusSetDto Mine = new(MyId, "ICT standard", false, true, Guid.NewGuid(), "Sari", "ICT",
        [new("Not started", "#c4c4c4", "todo"), new("Waiting vendor", "#a25ddc", "doing"), new("Done", "#00c875", "done")]);

    private sealed class Api : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string Body)> Calls = [];
        public HttpStatusCode ApplyStatus = HttpStatusCode.OK;
        public string ApplyReply = "[]";
        public string PostReply = "{}";
        public HttpStatusCode PostStatus = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            string json = "[]"; var code = HttpStatusCode.OK;
            if (request.Method == HttpMethod.Get && path == "/api/projects/status-sets")
                json = JsonSerializer.Serialize(new[] { Built(ProjectStatusSetCatalog.SimpleId), Built(ProjectStatusSetCatalog.StandardId), Built(ProjectStatusSetCatalog.ApprovalId), Mine }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            else if (path.EndsWith("/statuses/apply")) { code = ApplyStatus; json = ApplyReply; }
            else if (request.Method == HttpMethod.Post && path == "/api/projects/status-sets") { code = PostStatus; json = PostReply; }
            else if (request.Method == HttpMethod.Delete) { code = HttpStatusCode.NoContent; json = ""; }
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static BunitContext NewContext(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new OverlayStack());
        return ctx;
    }

    private static IRenderedComponent<ProjectStatusesModal> RenderModal(BunitContext ctx, bool canEdit = true, Action<List<ProjectStatusOptionDto>>? saved = null)
    {
        var cut = ctx.Render<ProjectStatusesModal>(p => p.Add(x => x.ProjectId, Project).Add(x => x.Options, Standard).Add(x => x.CanEdit, canEdit)
            .Add(x => x.OnSaved, (List<ProjectStatusOptionDto> l) => saved?.Invoke(l)));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pa-set .app-select-opt")));
        return cut;
    }

    private static void ChooseSet(IRenderedComponent<ProjectStatusesModal> cut, string name)
    {
        cut.Find(".pa-set .app-select-trigger").Click();
        // AppSelect opens in two renders: one on the click, and one when its click handler ends after a 30 ms wait that
        // anchors the list. That second render gives the options new event handler ids, so an option looked up just
        // before it can carry a stale id (CI on Dec 19 failed twice on this). bUnit refuses a stale id before any
        // handler runs, so nothing is picked twice: look the option up again and pick it then.
        var deadline = DateTime.UtcNow + BunitContext.DefaultWaitTimeout;
        while (true)
        {
            try
            {
                cut.FindAll(".pa-set .app-select-opt").Single(o => o.TextContent.Contains(name)).MouseDown();
                return;
            }
            catch (UnknownEventHandlerIdException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }
        }
    }

    // ---------- Statuses modal: Status set row ----------

    [Fact]
    public void Status_set_row_names_the_set_the_project_matches_or_says_Custom()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderModal(ctx);
        Assert.Equal("Standard", cut.Find(".pa-set .app-select-label").TextContent.Trim());
        var options = cut.FindAll(".pa-set .app-select-opt").Select(o => o.TextContent).ToList();
        Assert.Contains(options, o => o.StartsWith("Custom (5)"));
        Assert.Contains(options, o => o.Contains("ICT standard") && o.Contains("Saved by you"));
        Assert.True(cut.Find(".pa-set .app-select-opt[aria-disabled='true']").TextContent.StartsWith("Custom"));
        cut.Find(".pa-add").Click();   // a sixth status: no longer any set
        Assert.Equal("Custom (6)", cut.Find(".pa-set .app-select-label").TextContent.Trim());
    }

    [Fact]
    public void Choosing_a_set_previews_how_many_tasks_change_and_applying_posts_it_and_shows_the_result()
    {
        var api = new Api();
        var approval = new[]
        {
            NotStarted with { TaskCount = 1 }, Working with { TaskCount = 3 },
            Ready with { Label = "Waiting approval", TaskCount = 4 }, Done with { TaskCount = 3 },
        };
        api.ApplyReply = JsonSerializer.Serialize(approval);
        using var ctx = NewContext(api);
        List<ProjectStatusOptionDto>? saved = null;
        var cut = RenderModal(ctx, saved: l => saved = l);

        ChooseSet(cut, "Approval");
        cut.WaitForAssertion(() => Assert.Contains("Apply “Approval”?", cut.Find(".pa-setpanel").TextContent));
        var panel = cut.Find(".pa-setpanel");
        Assert.Contains("Apply “Approval”?", panel.TextContent);
        Assert.Contains("5 tasks will show a different status", panel.TextContent);   // Stuck (1, moved) + Ready to check (4, renamed)
        Assert.DoesNotContain(api.Calls, c => c.Url.EndsWith("/statuses/apply"));

        cut.Find(".pa-setpanel .pv2-btn.pri").Click();
        cut.WaitForAssertion(() => Assert.NotNull(saved));
        var call = api.Calls.Single(c => c.Url.EndsWith("/statuses/apply"));
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal($"/api/projects/{Project}/statuses/apply", call.Url);
        Assert.Equal(ProjectStatusSetCatalog.ApprovalId, JsonDocument.Parse(call.Body).RootElement.GetProperty("setId").GetGuid());
        Assert.Equal(4, saved!.Count);
        Assert.Equal(["Not started", "Working on it", "Waiting approval", "Done"], cut.FindAll(".pa-sel .pv2-nm").Select(i => i.GetAttribute("value")));
        Assert.Empty(cut.FindAll(".pa-setpanel"));
        Assert.Equal("Approval", cut.Find(".pa-set .app-select-label").TextContent.Trim());
    }

    [Fact]
    public void Cancel_keeps_the_statuses_and_a_refused_apply_shows_the_reason()
    {
        var api = new Api { ApplyStatus = HttpStatusCode.Forbidden, ApplyReply = """{"code":"forbidden","message":"forbidden"}""" };
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);

        ChooseSet(cut, "Simple");
        cut.WaitForAssertion(() => Assert.Contains("Apply “Simple”?", cut.Find(".pa-setpanel").TextContent));
        cut.FindAll(".pa-setpanel .pv2-btn").Single(b => b.TextContent == "Cancel").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pa-setpanel")));
        Assert.DoesNotContain(api.Calls, c => c.Url.EndsWith("/statuses/apply"));
        Assert.Equal(5, cut.FindAll(".pa-sel").Count);

        ChooseSet(cut, "Simple");
        cut.WaitForAssertion(() => Assert.Contains("Apply “Simple”?", cut.Find(".pa-setpanel").TextContent));
        cut.Find(".pa-setpanel .pv2-btn.pri").Click();
        cut.WaitForAssertion(() => Assert.Contains("Only the project owner or a manager", cut.Find(".pa-setbar .pv2-err").TextContent));
        Assert.Equal(5, cut.FindAll(".pa-sel").Count);
    }

    [Fact]
    public void Save_as_a_set_posts_the_current_statuses_and_adds_it_to_the_list()
    {
        var api = new Api();
        var made = new ProjectStatusSetDto(Guid.NewGuid(), "Plant flow", false, true, Guid.NewGuid(), "Sari", "ICT", [new("Not started", "#c4c4c4", "todo"), new("Done", "#00c875", "done")]);
        api.PostReply = JsonSerializer.Serialize(made, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);

        cut.Find(".pa-set .pv2-btn.sm").Click();
        Assert.Contains("people in your department", cut.Find(".pa-setpanel").TextContent);
        cut.Find(".pa-setpanel input").Input("Plant flow");
        cut.FindAll(".pa-setpanel .pv2-btn").Single(b => b.TextContent == "Save set").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pa-setpanel")));
        var call = api.Calls.Single(c => c.Method == HttpMethod.Post && c.Url == "/api/projects/status-sets");
        using var doc = JsonDocument.Parse(call.Body);
        Assert.Equal("Plant flow", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(["Not started", "Working on it", "Stuck", "Ready to check", "Done"], doc.RootElement.GetProperty("statuses").EnumerateArray().Select(s => s.GetProperty("label").GetString()));
        cut.Find(".pa-set .app-select-trigger").Click();
        Assert.Contains(cut.FindAll(".pa-set .app-select-opt"), o => o.TextContent.Contains("Plant flow"));
    }

    [Fact]
    public void A_name_that_is_taken_shows_the_server_reason_and_keeps_the_panel_open()
    {
        var api = new Api { PostStatus = HttpStatusCode.UnprocessableEntity, PostReply = """{"code":"duplicate_name","message":"duplicate_name"}""" };
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);
        cut.Find(".pa-set .pv2-btn.sm").Click();
        cut.Find(".pa-setpanel input").Input("ICT standard");
        cut.FindAll(".pa-setpanel .pv2-btn").Single(b => b.TextContent == "Save set").Click();
        cut.WaitForAssertion(() => Assert.Contains("already have a set with that name", cut.Find(".pa-setbar .pv2-err").TextContent));
        Assert.NotEmpty(cut.FindAll(".pa-setpanel input"));
    }

    [Fact]
    public void Only_my_own_set_offers_delete_and_a_built_in_never_does()
    {
        var api = new Api();
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);

        ChooseSet(cut, "Simple");
        cut.WaitForAssertion(() => Assert.Contains("Apply “Simple”?", cut.Find(".pa-setpanel").TextContent));
        Assert.DoesNotContain(cut.FindAll(".pa-setpanel .pv2-btn"), b => b.TextContent == "Delete set");
        cut.FindAll(".pa-setpanel .pv2-btn").Single(b => b.TextContent == "Cancel").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pa-setpanel")));

        ChooseSet(cut, "ICT standard");
        cut.WaitForAssertion(() => Assert.Contains("Apply “ICT standard”?", cut.Find(".pa-setpanel").TextContent));
        cut.FindAll(".pa-setpanel .pv2-btn").Single(b => b.TextContent == "Delete set").Click();
        cut.WaitForAssertion(() => Assert.Contains("Projects that already use it keep their statuses", cut.Find(".pa-setpanel").TextContent));
        cut.Find(".pa-setpanel .pv2-btn.danger").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pa-setpanel")));
        Assert.Contains(api.Calls, c => c.Method == HttpMethod.Delete && c.Url == $"/api/projects/status-sets/{MyId}");
        cut.Find(".pa-set .app-select-trigger").Click();
        Assert.DoesNotContain(cut.FindAll(".pa-set .app-select-opt"), o => o.TextContent.Contains("ICT standard"));
    }

    [Fact]
    public void A_member_who_cannot_edit_cannot_pick_or_save_a_set()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderModal(ctx, canEdit: false);
        Assert.True(cut.Find(".pa-set .app-select-trigger").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".pa-set .pv2-btn"));
    }

    // ---------- Phone Board ----------

    private static ProjectTaskDto Task(string title, string status, Guid? option, string priority = "medium", int done = 0, int total = 0, DateTime? due = null) =>
        new(Guid.NewGuid(), Project, null, title, null, status, priority, null, due, null, null, 0, null, false, null, false, null,
            Guid.NewGuid(), "Owner", [new ProjectTaskAssigneeDto(Guid.NewGuid(), null, "Jane Doe", "owner", DateTime.UtcNow)], total, done, DateTime.UtcNow, DateTime.UtcNow,
            CommentCount: 2, StatusOptionId: option);

    private static IRenderedComponent<BoardPhone> RenderPhone(BunitContext ctx, IReadOnlyList<ProjectTaskDto> tasks, bool readOnly = false, Action<(Guid, string, Guid?)>? moved = null) =>
        ctx.Render<BoardPhone>(p => p.Add(x => x.Tasks, tasks).Add(x => x.StatusOptions, Standard).Add(x => x.ReadOnly, readOnly)
            .Add(x => x.OnMove, ((Guid TaskId, string TargetStatus, Guid? StatusOptionId) a) => moved?.Invoke(a)));

    [Fact]
    public void Phone_tabs_are_the_project_statuses_with_counts_and_Done_at_the_right()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderPhone(ctx, [Task("A", "doing", Stuck.Id), Task("B", "doing", Stuck.Id), Task("C", "doing", Working.Id), Task("D", "done", Done.Id)]);
        var tabs = cut.FindAll("[role='tab']");
        Assert.Equal(["Not started 0", "Working on it 1", "Stuck 2", "Ready to check 0", "Done 1"], tabs.Select(t => string.Join(' ', t.TextContent.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))));
        Assert.Equal(Stuck.Id.ToString(), tabs[2].GetAttribute("data-status"));
        Assert.Equal("true", tabs[0].GetAttribute("aria-selected"));

        tabs[2].Click();
        Assert.Equal(["A", "B"], cut.FindAll(".m-project-task-open strong").Select(s => s.TextContent));
        Assert.Equal("true", cut.FindAll("[role='tab']")[2].GetAttribute("aria-selected"));
    }

    [Fact]
    public void Phone_card_is_compact_with_priority_late_due_comments_progress_and_people()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderPhone(ctx, [Task("Barcode scanner driver", "doing", Working.Id, "high", 1, 4, DateTime.Today.AddDays(-2))]);
        cut.FindAll("[role='tab']")[1].Click();
        var card = cut.Find(".pa-mcard");
        Assert.Contains($"--st:{Working.Color}", card.GetAttribute("style"));
        Assert.Equal("High", card.QuerySelector(".pa-mprio")!.TextContent.Trim());
        Assert.Contains("overdue", card.QuerySelector(".pa-mdue")!.ClassList);
        Assert.Contains("late", card.QuerySelector(".pa-mdue")!.TextContent);
        Assert.Equal("2", card.QuerySelector(".pa-mcnt")!.TextContent.Trim());
        Assert.Contains("width:25%", card.QuerySelector(".pa-mbar > i")!.GetAttribute("style"));
        Assert.Contains("1 / 4 subtasks", card.TextContent);
        Assert.Contains("Jane Doe", card.QuerySelector(".pa-mpeople")!.GetAttribute("aria-label"));
        Assert.DoesNotContain("99999", card.InnerHtml);
    }

    [Fact]
    public void Phone_move_sheet_groups_the_statuses_by_category_ticks_the_current_one_and_sends_the_option()
    {
        using var ctx = NewContext(new Api());
        var task = Task("Check", "doing", Working.Id);
        (Guid, string, Guid?)? moved = null;
        var cut = RenderPhone(ctx, [task], moved: m => moved = m);
        cut.FindAll("[role='tab']")[1].Click();
        cut.Find("button[aria-label='Move task']").Click();

        var groups = cut.FindAll(".pa-mgroup");
        Assert.Equal(["Not started", "In progress", "Done"], groups.Select(g => g.QuerySelector(".pa-mgroup-h")!.TextContent));
        Assert.Equal(["Working on it", "Stuck", "Ready to check"], groups[1].QuerySelectorAll(".pa-mmove span").Select(s => s.TextContent));
        Assert.Equal("true", groups[1].QuerySelector($"button[data-move='{Working.Id}']")!.GetAttribute("aria-current"));
        Assert.Contains("Move “Check”", cut.Markup);

        cut.Find($"button[data-move='{Ready.Id}']").Click();   // Needs check status of the In progress group
        Assert.Equal((task.Id, "review", (Guid?)Ready.Id), moved);
    }

    [Fact]
    public void Phone_moving_to_the_status_a_task_already_has_does_nothing_and_view_only_hides_the_menu()
    {
        using var ctx = NewContext(new Api());
        var task = Task("Check", "doing", Working.Id);
        (Guid, string, Guid?)? moved = null;
        var cut = RenderPhone(ctx, [task], moved: m => moved = m);
        cut.FindAll("[role='tab']")[1].Click();
        cut.Find("button[aria-label='Move task']").Click();
        cut.Find($"button[data-move='{Working.Id}']").Click();
        Assert.Null(moved);

        using var ctx2 = NewContext(new Api());
        Assert.Empty(RenderPhone(ctx2, [task], readOnly: true).FindAll("button[aria-label='Move task']"));
    }

    [Fact]
    public void Phone_without_loaded_statuses_falls_back_to_the_four_stages_and_moves_by_stage()
    {
        using var ctx = NewContext(new Api());
        var task = Task("Legacy", "todo", null);
        (Guid, string, Guid?)? moved = null;
        var cut = ctx.Render<BoardPhone>(p => p.Add(x => x.Tasks, new[] { task })
            .Add(x => x.OnMove, ((Guid TaskId, string TargetStatus, Guid? StatusOptionId) a) => moved = a));
        Assert.Equal(["todo", "doing", "review", "done"], cut.FindAll("[role='tab']").Select(t => t.GetAttribute("data-status")));
        cut.Find("button[aria-label='Move task']").Click();
        cut.Find("button[data-move='review']").Click();
        Assert.Equal((task.Id, "review", (Guid?)null), moved);
    }
}
