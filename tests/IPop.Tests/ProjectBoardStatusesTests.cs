using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme A (A1): three status groups over the four stored stages, "+ Add status" on the Board (owner/manager),
/// Done folded into a strip that is remembered per user and project, priority pills, grouped Statuses modal.
public class ProjectBoardStatusesTests
{
    private sealed class Api : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Reply = "[]";
        public readonly List<(HttpMethod Method, string Url, string Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    private static BunitContext NewContext(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new TimerState(auth));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddSingleton(new ConfirmService());
        return ctx;
    }

    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly ProjectStatusOptionDto NotStarted = new(Guid.NewGuid(), "Not started", "#c4c4c4", "todo", 100, 1);
    private static readonly ProjectStatusOptionDto Working = new(Guid.NewGuid(), "Working on it", "#fdab3d", "doing", 200, 2);
    private static readonly ProjectStatusOptionDto Ready = new(Guid.NewGuid(), "Ready to check", "#579bfc", "review", 300, 1);
    private static readonly ProjectStatusOptionDto Done = new(Guid.NewGuid(), "Done", "#00c875", "done", 400, 3);
    private static List<ProjectStatusOptionDto> Options => [NotStarted, Working, Ready, Done];

    private static ProjectTaskDto Task(string title, string status, Guid? option, string priority = "medium") =>
        new(Guid.NewGuid(), Project, null, title, null, status, priority, null, DateTime.Today.AddDays(3),
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Owner",
            [], 0, 0, DateTime.UtcNow, DateTime.UtcNow, StatusOptionId: option);

    private static KanbanBoardDto Board(params ProjectTaskDto[] tasks) => new(Project,
        tasks.Where(t => t.Status == "todo").ToList(), tasks.Where(t => t.Status == "doing").ToList(),
        tasks.Where(t => t.Status == "review").ToList(), tasks.Where(t => t.Status == "done").ToList());

    private static IRenderedComponent<ProjectKanbanBoard> RenderBoard(BunitContext ctx, KanbanBoardDto board, bool canManage = false, bool readOnly = false,
        Action<ProjectStatusOptionDto[]>? saved = null, Action<(Guid, string, Guid?)>? moved = null) =>
        ctx.Render<ProjectKanbanBoard>(p => p
            .Add(x => x.Kanban, board).Add(x => x.StatusOptions, Options).Add(x => x.ProjectId, Project)
            .Add(x => x.CurrentUserId, Me).Add(x => x.CanManage, canManage).Add(x => x.ReadOnly, readOnly)
            .Add(x => x.OnStatusesSaved, (List<ProjectStatusOptionDto> l) => saved?.Invoke([.. l]))
            .Add(x => x.OnTaskMove, ((Guid TaskId, string TargetStatus, Guid? StatusOptionId) a) => moved?.Invoke((a.TaskId, a.TargetStatus, a.StatusOptionId))));

    // ---------- categories ----------

    [Theory]
    [InlineData("todo", "todo")]
    [InlineData("doing", "active")]
    [InlineData("review", "active")]
    [InlineData("done", "done")]
    public void Stages_fall_into_three_groups_and_review_is_needs_check_in_progress(string stage, string group)
    {
        Assert.Equal(group, ProjectStatusCategory.KeyOf(stage));
        Assert.Equal(stage == "review" ? "review" : group == "active" ? "doing" : stage, ProjectStatusCategory.StageFor(group, stage == "review"));
    }

    [Fact]
    public void A_new_status_goes_after_the_last_status_of_its_group_so_Done_stays_last()
    {
        var ordered = Options;
        Assert.Equal(1, ProjectStatusCategory.InsertIndex(ordered, "todo"));
        Assert.Equal(3, ProjectStatusCategory.InsertIndex(ordered, "active"));
        Assert.Equal(4, ProjectStatusCategory.InsertIndex(ordered, "done"));
        Assert.Equal(0, ProjectStatusCategory.InsertIndex([], "active"));
    }

    [Fact]
    public void Column_caption_names_the_group_only_when_the_name_differs_and_flags_review()
    {
        Assert.Null(ProjectStatusCategory.Caption(NotStarted));
        Assert.Equal("In progress", ProjectStatusCategory.Caption(Working));
        Assert.Equal("In progress · Needs check", ProjectStatusCategory.Caption(Ready));
        Assert.Equal("Needs check", ProjectStatusCategory.Caption(new(Guid.NewGuid(), "In progress", "#fff", "review", 0, 0)));
        Assert.Null(ProjectStatusCategory.Caption(Done));
    }

    [Fact]
    public void Default_new_status_name_never_collides()
    {
        Assert.Equal("New status", ProjectStatusCategory.UniqueLabel(["Done"], "New status"));
        Assert.Equal("New status 3", ProjectStatusCategory.UniqueLabel(["new status", "New status 2"], "New status"));
    }

    // ---------- board ----------

    [Fact]
    public void Board_shows_the_group_under_the_column_name_and_a_priority_pill_on_open_cards()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderBoard(ctx, Board(Task("Fix scanner", "doing", Working.Id, "high"), Task("Old", "done", Done.Id, "high")));
        var cols = cut.FindAll(".kanban-column:not(.pa-folded)");
        Assert.Equal("In progress", cols[1].QuerySelector(".pa-colcat")!.TextContent.Trim());
        Assert.Equal("In progress · Needs check", cols[2].QuerySelector(".pa-colcat")!.TextContent.Trim());
        Assert.Null(cols[0].QuerySelector(".pa-colcat"));
        var pill = cols[1].QuerySelector(".kc-pill.pa-prio")!;
        Assert.Equal("High", pill.TextContent.Trim());
        Assert.Contains("high", pill.ClassList);
    }

    [Fact]
    public void Done_is_folded_by_default_with_its_task_count()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderBoard(ctx, Board(Task("Shipped", "done", Done.Id), Task("Shipped 2", "done", Done.Id)));
        var strip = cut.Find(".kanban-column.pa-folded");
        Assert.Equal("2", strip.QuerySelector(".pa-fold-n")!.TextContent.Trim());
        Assert.Equal("Done", strip.QuerySelector(".pa-fold-t")!.TextContent.Trim());
        Assert.Equal("false", strip.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".kanban-task-card"));
    }

    [Fact]
    public void Clicking_the_strip_opens_Done_and_remembers_it_per_user_and_project()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderBoard(ctx, Board(Task("Shipped", "done", Done.Id)));
        cut.Find(".kanban-column.pa-folded").Click();
        Assert.Empty(cut.FindAll(".pa-folded"));
        Assert.Single(cut.FindAll(".kanban-task-card"));
        var key = $"projects.doneOpen.{Me}.{Project}";
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.prefSet" && (string?)i.Arguments[0] == key && (string?)i.Arguments[1] == "1");

        cut.Find(".pa-fold-btn").Click();
        Assert.Single(cut.FindAll(".pa-folded"));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.prefSet" && (string?)i.Arguments[0] == key && (string?)i.Arguments[1] == "0");
    }

    [Fact]
    public void A_remembered_open_choice_is_restored_on_load()
    {
        using var ctx = NewContext(new Api());
        ctx.JSInterop.Setup<string?>("ipop.prefGet", $"projects.doneOpen.{Me}.{Project}").SetResult("1");
        var cut = RenderBoard(ctx, Board(Task("Shipped", "done", Done.Id)));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".pa-folded")));
        Assert.Single(cut.FindAll(".kanban-task-card"));
    }

    [Fact]
    public void A_deep_link_to_a_task_inside_the_folded_Done_opens_Done_without_saving_that_as_the_users_choice()
    {
        using var ctx = NewContext(new Api());
        var linked = Task("Shipped", "done", Done.Id);
        var cut = ctx.Render<ProjectKanbanBoard>(p => p
            .Add(x => x.Kanban, Board(linked, Task("Shipped 2", "done", Done.Id))).Add(x => x.StatusOptions, Options).Add(x => x.ProjectId, Project)
            .Add(x => x.CurrentUserId, Me).Add(x => x.HighlightTaskId, linked.Id));
        Assert.Empty(cut.FindAll(".pa-folded"));
        Assert.Equal(2, cut.FindAll(".kanban-task-card").Count);
        Assert.Contains("task-highlight", cut.Find($"#task-card-{linked.Id}").ClassList);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.prefSet");

        // A link to a card that is not in Done leaves it folded.
        using var ctx2 = NewContext(new Api());
        var open = Task("Fix scanner", "doing", Working.Id);
        var cut2 = ctx2.Render<ProjectKanbanBoard>(p => p
            .Add(x => x.Kanban, Board(open, Task("Shipped", "done", Done.Id))).Add(x => x.StatusOptions, Options).Add(x => x.ProjectId, Project)
            .Add(x => x.CurrentUserId, Me).Add(x => x.HighlightTaskId, open.Id));
        Assert.Single(cut2.FindAll(".pa-folded"));
    }

    [Fact]
    public void The_saved_Done_choice_is_read_before_the_first_render_when_the_browser_allows_it()
    {
        var js = new InProcessJs { Pref = "1" };
        using var ctx = NewContext(new Api());
        ctx.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(js);
        var cut = RenderBoard(ctx, Board(Task("Shipped", "done", Done.Id)));
        Assert.Empty(cut.FindAll(".pa-folded"));
        Assert.Equal(1, cut.RenderCount);   // no folded-then-open flash: nothing re-rendered after the first paint
        Assert.Equal($"projects.doneOpen.{Me}.{Project}", js.AskedKey);

        var folded = new InProcessJs { Pref = null };
        using var ctx2 = NewContext(new Api());
        ctx2.Services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(folded);
        Assert.Single(RenderBoard(ctx2, Board(Task("Shipped", "done", Done.Id))).FindAll(".pa-folded"));
    }

    private sealed class InProcessJs : Microsoft.JSInterop.IJSInProcessRuntime
    {
        public string? Pref; public string? AskedKey;
        public TValue Invoke<TValue>(string identifier, params object?[]? args)
        {
            if (identifier == "ipop.prefGet") AskedKey = args?[0] as string;
            return identifier == "ipop.prefGet" ? (TValue)(object?)Pref! : default!;
        }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => new(Invoke<TValue>(identifier, args));
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => new(Invoke<TValue>(identifier, args));
    }

    [Fact]
    public void Dropping_a_card_on_the_Done_strip_moves_it_to_Done()
    {
        using var ctx = NewContext(new Api());
        var t = Task("Fix scanner", "doing", Working.Id);
        (Guid, string, Guid?)? moved = null;
        var cut = RenderBoard(ctx, Board(t, Task("Shipped", "done", Done.Id)), moved: m => moved = m);
        cut.Find($"#task-card-{t.Id}").DragStart();
        cut.Find(".kanban-column.pa-folded").Drop();
        Assert.Equal((t.Id, "done", (Guid?)Done.Id), moved);
    }

    [Fact]
    public void Add_status_column_is_for_owner_and_manager_only()
    {
        using var ctx = NewContext(new Api());
        Assert.Empty(RenderBoard(ctx, Board(), canManage: false).FindAll(".pa-addcol"));
        Assert.Empty(RenderBoard(ctx, Board(), canManage: true, readOnly: true).FindAll(".pa-addcol"));
        Assert.Single(RenderBoard(ctx, Board(), canManage: true).FindAll(".pa-addcol"));
    }

    [Fact]
    public void Add_status_saves_through_the_statuses_endpoint_before_Done_and_hands_back_the_saved_list()
    {
        var api = new Api();
        using var ctx = NewContext(api);
        var fresh = new ProjectStatusOptionDto(Guid.NewGuid(), "Waiting parts", "#e05a9b", "doing", 250, 0);
        api.Reply = JsonSerializer.Serialize(new[] { NotStarted, Working, Ready, fresh, Done });
        ProjectStatusOptionDto[]? saved = null;
        var cut = RenderBoard(ctx, Board(), canManage: true, saved: l => saved = l);

        cut.Find(".pa-addcol-open").Click();
        cut.Find(".pa-in").Input("Waiting parts");
        cut.Find(".pa-sw[aria-label='Colour #e05a9b']").Click();
        cut.Find(".pa-addcol .pv2-btn.pri").Click();

        cut.WaitForAssertion(() => Assert.NotNull(saved));
        var call = Assert.Single(api.Calls);
        Assert.Equal(HttpMethod.Put, call.Method);
        Assert.Equal($"/api/projects/{Project}/statuses", call.Url);
        using var doc = JsonDocument.Parse(call.Body);
        var rows = doc.RootElement.GetProperty("options").EnumerateArray().ToList();
        Assert.Equal(new[] { "Not started", "Working on it", "Ready to check", "Waiting parts", "Done" }, rows.Select(r => r.GetProperty("label").GetString()));
        var added = rows[3];
        Assert.Equal("doing", added.GetProperty("stage").GetString());
        Assert.Equal("#e05a9b", added.GetProperty("color").GetString());
        Assert.Equal(JsonValueKind.Null, added.GetProperty("id").ValueKind);
        Assert.Equal(Working.Id, rows[1].GetProperty("id").GetGuid());
        Assert.Equal(5, saved!.Length);
        Assert.Empty(cut.FindAll(".pa-addcol.open"));
    }

    [Fact]
    public void Add_status_counts_as_picks_the_stage_and_a_server_refusal_is_shown()
    {
        var api = new Api { Status = HttpStatusCode.Forbidden, Reply = "{\"error\":\"forbidden\"}" };
        using var ctx = NewContext(api);
        var cut = RenderBoard(ctx, Board(), canManage: true);
        cut.Find(".pa-addcol-open").Click();
        cut.Find(".pa-in").Input("Blocked by IT");
        cut.Find(".pa-addcol .pv2-btn.pri").Click();
        cut.WaitForAssertion(() => Assert.Contains("owner or a manager", cut.Find(".pa-err").TextContent));
        Assert.Single(cut.FindAll(".pa-addcol.open"));
    }

    [Fact]
    public void Add_status_rejects_an_empty_or_duplicate_name_without_calling_the_server()
    {
        var api = new Api();
        using var ctx = NewContext(api);
        var cut = RenderBoard(ctx, Board(), canManage: true);
        cut.Find(".pa-addcol-open").Click();
        cut.Find(".pa-addcol .pv2-btn.pri").Click();
        Assert.Contains("name", cut.Find(".pa-err").TextContent);
        cut.Find(".pa-in").Input("done");
        cut.Find(".pa-addcol .pv2-btn.pri").Click();
        Assert.Contains("same name", cut.Find(".pa-err").TextContent);
        Assert.Empty(api.Calls);
    }

    // ---------- modal ----------

    private static IRenderedComponent<ProjectStatusesModal> RenderModal(BunitContext ctx, bool canEdit = true) =>
        ctx.Render<ProjectStatusesModal>(p => p.Add(x => x.ProjectId, Project).Add(x => x.Options, Options).Add(x => x.CanEdit, canEdit));

    [Fact]
    public void Modal_groups_statuses_in_three_categories_with_task_counts_and_needs_check()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderModal(ctx);
        var groups = cut.FindAll(".pa-cat");
        Assert.Equal(new[] { "todo", "active", "done" }, groups.Select(g => g.GetAttribute("data-cat")));
        Assert.Equal(2, groups[1].QuerySelectorAll(".pv2-sel").Length);
        Assert.Equal("1 task", groups[0].QuerySelector(".pa-cnt")!.TextContent.Trim());
        Assert.Equal("2 tasks", groups[1].QuerySelector(".pa-cnt")!.TextContent.Trim());
        var checks = groups[1].QuerySelectorAll(".pa-chk");
        Assert.Equal(new[] { "false", "true" }, checks.Select(c => c.GetAttribute("aria-checked")));
        Assert.Empty(groups[0].QuerySelectorAll(".pa-chk"));
        Assert.Equal(new[] { "Add to Not started", "Add to In progress", "Add to Done" }, groups.Select(g => g.QuerySelector(".pa-add")!.TextContent.Trim()));
    }

    [Fact]
    public void Modal_last_status_of_Not_started_or_Done_cannot_be_deleted()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderModal(ctx);
        var groups = cut.FindAll(".pa-cat");
        Assert.True(groups[0].QuerySelector(".pv2-ibtn")!.HasAttribute("disabled"));
        Assert.True(groups[2].QuerySelector(".pv2-ibtn")!.HasAttribute("disabled"));
        Assert.All(groups[1].QuerySelectorAll(".pv2-ibtn"), b => Assert.False(b.HasAttribute("disabled")));
    }

    [Fact]
    public void Modal_add_to_a_group_saves_a_status_in_that_group_and_needs_check_flips_the_stage()
    {
        var api = new Api { Reply = "[]" };
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);
        cut.FindAll(".pa-cat")[1].QuerySelector(".pa-add")!.Click();
        Assert.Equal(3, cut.FindAll(".pa-cat")[1].QuerySelectorAll(".pv2-sel").Length);
        cut.FindAll(".pa-cat")[1].QuerySelectorAll(".pa-chk")[0].Click();   // Working on it -> Needs check
        cut.WaitForAssertion(() => Assert.NotEmpty(api.Calls), TimeSpan.FromSeconds(5));
        using var doc = JsonDocument.Parse(api.Calls[^1].Body);
        var rows = doc.RootElement.GetProperty("options").EnumerateArray().ToList();
        Assert.Equal(new[] { "Not started", "Working on it", "Ready to check", "New status", "Done" }, rows.Select(r => r.GetProperty("label").GetString()));
        Assert.Equal(new[] { "todo", "review", "review", "doing", "done" }, rows.Select(r => r.GetProperty("stage").GetString()));
    }

    [Fact]
    public void Modal_dragging_a_status_to_another_group_changes_its_stage()
    {
        var api = new Api();
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);
        cut.FindAll(".pa-cat")[1].QuerySelectorAll(".pv2-sel")[0].DragStart();       // Working on it
        cut.FindAll(".pa-cat")[2].Drop();                                           // onto Done
        Assert.Equal(2, cut.FindAll(".pa-cat")[2].QuerySelectorAll(".pv2-sel").Length);
        cut.WaitForAssertion(() => Assert.NotEmpty(api.Calls), TimeSpan.FromSeconds(5));
        using var doc = JsonDocument.Parse(api.Calls[^1].Body);
        var rows = doc.RootElement.GetProperty("options").EnumerateArray().Select(r => (r.GetProperty("label").GetString(), r.GetProperty("stage").GetString())).ToList();
        Assert.Equal([("Not started", "todo"), ("Ready to check", "review"), ("Done", "done"), ("Working on it", "done")], rows);
    }

    [Fact]
    public void Modal_refuses_to_empty_the_Done_group_by_dragging_its_only_status_away()
    {
        var api = new Api();
        using var ctx = NewContext(api);
        var cut = RenderModal(ctx);
        cut.FindAll(".pa-cat")[2].QuerySelector(".pv2-sel")!.DragStart();
        cut.FindAll(".pa-cat")[1].Drop();
        Assert.Single(cut.FindAll(".pa-cat")[2].QuerySelectorAll(".pv2-sel"));
        Assert.Contains("at least one", cut.Find(".pv2-err").TextContent);
        Assert.DoesNotContain(api.Calls, c => c.Method != HttpMethod.Get);   // nothing was saved (the set bar only reads the sets)
    }

    [Fact]
    public void Modal_deleting_a_status_in_use_suggests_a_status_of_the_same_group()
    {
        using var ctx = NewContext(new Api());
        var closed = new ProjectStatusOptionDto(Guid.NewGuid(), "Closed", "#00c875", "done", 500, 2);
        var cut = ctx.Render<ProjectStatusesModal>(p => p
            .Add(x => x.ProjectId, Project).Add(x => x.Options, [NotStarted, Working, Done, closed]).Add(x => x.CanEdit, true));
        cut.Find("button[aria-label='Delete Closed']").Click();
        Assert.Equal("Done", cut.Find(".pv2-reassign .app-select-label").TextContent.Trim());
    }

    [Fact]
    public void Modal_is_read_only_without_edit_rights()
    {
        using var ctx = NewContext(new Api());
        var cut = RenderModal(ctx, canEdit: false);
        Assert.Empty(cut.FindAll(".pa-add"));
        Assert.All(cut.FindAll(".pv2-nm"), n => Assert.True(n.HasAttribute("disabled")));
        Assert.All(cut.FindAll(".pa-chk"), n => Assert.True(n.HasAttribute("disabled")));
    }
}
