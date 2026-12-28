using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme B2 in the browser layer: the light "Checklist" next to the "Subtasks" on the three task surfaces
/// (side panel, full page, phone drawer). The checklist talks to its own API (a small in-memory fake here), so
/// these tests show what the person sees and which calls leave.
public class ProjectLightChecklistUiTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// The task checklist API in memory: lists, adds, ticks, renames, orders, deletes and makes subtasks; a status
    /// can be forced for the next call and a call can be held until released.
    private sealed class FakeApi(Guid taskId, params string[] texts) : HttpMessageHandler
    {
        public List<ChecklistItemDto> Items { get; } = texts.Select((t, n) => new ChecklistItemDto(Guid.NewGuid(), taskId, t, false, (n + 1) * 100)).ToList();
        public List<string> Calls { get; } = [];
        public List<string> Bodies { get; } = [];
        public HttpStatusCode? ForceNext { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public bool ListFails { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (!path.Contains("/checklist")) return new(HttpStatusCode.NotFound);   // the host surfaces' other calls (files, comments, time) find nothing
            var call = $"{req.Method} {path.Replace(taskId.ToString(), "{task}")}";
            foreach (var i in Items) call = call.Replace(i.Id.ToString(), "{item}");
            lock (Calls) Calls.Add(call);
            var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (Calls) Bodies.Add(body);
            if (Hold is { } hold && req.Method != HttpMethod.Get) await hold.Task;
            if (req.Method == HttpMethod.Get) return ListFails ? new(HttpStatusCode.InternalServerError) : Json(Items);
            if (ForceNext is { } forced) { ForceNext = null; return new(forced) { Content = JsonContent.Create(new { code = forced == HttpStatusCode.Forbidden ? "forbidden" : "item_not_found" }) }; }

            if (path.EndsWith("/checklist") && req.Method == HttpMethod.Post)
            {
                var text = JsonDocument.Parse(body).RootElement.GetProperty("text").GetString()!;
                var item = new ChecklistItemDto(Guid.NewGuid(), taskId, text, false, (Items.Count + 1) * 100);
                Items.Add(item);
                return Json(item);
            }
            if (path.EndsWith("/checklist/order"))
            {
                var ids = JsonDocument.Parse(body).RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetGuid()).ToList();
                var byId = Items.ToDictionary(i => i.Id);
                var ordered = ids.Select(id => byId[id]).ToList();
                Items.Clear(); Items.AddRange(ordered);
                return Json(true);
            }
            var last = path[(path.LastIndexOf('/') + 1)..];
            var itemId = Guid.TryParse(last, out var g) ? g : Guid.Parse(path.Split('/')[^2]);
            var at = Items.FindIndex(i => i.Id == itemId);
            if (at < 0) return new(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { code = "item_not_found" }) };
            if (path.EndsWith("/make-subtask")) { Items.RemoveAt(at); return Json(new MakeSubtaskResultDto(Guid.NewGuid())); }
            if (req.Method == HttpMethod.Delete) { Items.RemoveAt(at); return Json(true); }
            var doc = JsonDocument.Parse(body).RootElement;
            var cur = Items[at];
            if (doc.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String) cur = cur with { Text = tx.GetString()! };
            if (doc.TryGetProperty("isDone", out var dn) && dn.ValueKind is JsonValueKind.True or JsonValueKind.False) cur = cur with { IsDone = dn.GetBoolean() };
            Items[at] = cur;
            return Json(cur);
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: Web) };
    }

    private static BunitContext NewCtx(FakeApi api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new TimerState(auth));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new MediaStream(auth, http));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<PeopleLinks>();
        ctx.Services.AddScoped<CalendarLinks>();
        ctx.Services.AddSingleton(new ChatAttachments(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new ConfirmService());
        return ctx;
    }

    private static ProjectTaskDto Task(Guid id, string title = "Parent", Guid? parent = null) =>
        new(id, Guid.NewGuid(), parent, title, null, "todo", "medium", null, null,
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Owner", [], 0, 0, DateTime.UtcNow, DateTime.UtcNow);

    private static ProjectTaskDto Sub(string title, string status = "todo") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), title, null, status, null, null, null,
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Owner", [], 0, 0, DateTime.UtcNow, DateTime.UtcNow);

    private static IRenderedComponent<ProjectLightChecklist> Render(BunitContext ctx, Guid taskId, string variant, bool ro = false, Action? made = null)
    {
        var cut = ctx.Render<ProjectLightChecklist>(p => p
            .Add(x => x.TaskId, taskId).Add(x => x.ProjectId, Guid.NewGuid()).Add(x => x.Variant, variant).Add(x => x.ReadOnly, ro)
            .Add(x => x.OnSubtaskMade, EventCallback.Factory.Create(new object(), () => made?.Invoke())));
        cut.WaitForState(() => cut.FindAll(".cl-row").Count > 0 || cut.FindAll(".pv2-err").Count > 0 || cut.FindAll(".pv2p-muted, .tp-muted").Count > 0 || cut.FindAll("input.cll-add").Count > 0, TimeSpan.FromSeconds(5));
        return cut;
    }

    private static string RowSel(string variant) => variant switch { "panel" => ".pv2p-cl", "drawer" => ".td-subtask", _ => ".tp-li.cl-row" };

    // ───────── the light checklist itself ─────────

    [Theory]
    [InlineData("panel", "1/3")]
    [InlineData("page", "1 of 3")]
    [InlineData("drawer", "1 of 3")]
    public void Items_load_with_a_small_done_count_on_every_surface(string variant, string count)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Confirm UoM list", "Check barcode format", "Share mapping sheet");
        api.Items[0] = api.Items[0] with { IsDone = true };
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        Assert.Equal(3, cut.FindAll(RowSel(variant)).Count);
        Assert.Contains("Checklist", cut.Markup);
        Assert.Equal(count, cut.Find(variant == "drawer" ? ".td-sub-head span:last-child" : ".pv2-num").TextContent.Trim());
        Assert.Single(cut.FindAll(".pv2-cb.on, .tp-ckb[aria-checked=true], .td-sub-check.on"));   // only the ticked item
        Assert.Equal(["GET /api/projects/tasks/{task}/checklist"], api.Calls);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void Typing_text_and_pressing_Enter_adds_an_item_at_the_end(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "First");
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        var input = cut.Find("input.cll-add");
        Assert.Equal("300", input.GetAttribute("maxlength"));
        input.Input("  Second thing ");
        input.KeyDown(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(RowSel(variant)).Count));
        Assert.Contains("Second thing", cut.FindAll(RowSel(variant))[1].TextContent);
        Assert.Equal("", cut.Find("input.cll-add").GetAttribute("value") ?? "");
        Assert.Contains("POST /api/projects/tasks/{task}/checklist", api.Calls);
        Assert.Equal("Second thing", JsonDocument.Parse(api.Bodies.Last()).RootElement.GetProperty("text").GetString());

        // empty text does nothing
        cut.Find("input.cll-add").Input("   ");
        cut.Find("input.cll-add").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal(1, api.Calls.Count(c => c.StartsWith("POST ")));
    }

    [Theory]
    [InlineData("panel", ".pv2-cb")]
    [InlineData("page", ".tp-ckb")]
    [InlineData("drawer", ".td-sub-check")]
    public void Ticking_updates_the_count_at_once_and_a_refusal_puts_it_back(string variant, string box)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Tick me", "Other");
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        cut.FindAll(box)[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("1", cut.Find(variant == "drawer" ? ".td-sub-head span:last-child" : ".pv2-num").TextContent));
        Assert.True(api.Items[0].IsDone);
        Assert.Contains("PUT /api/projects/tasks/{task}/checklist/{item}", api.Calls);
        Assert.True(JsonDocument.Parse(api.Bodies.Last()).RootElement.GetProperty("isDone").GetBoolean());

        api.ForceNext = HttpStatusCode.Forbidden;
        cut.FindAll(box)[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("can read this checklist but not change it", cut.Markup));
        Assert.StartsWith("1", cut.Find(variant == "drawer" ? ".td-sub-head span:last-child" : ".pv2-num").TextContent.Trim());   // still one done: the refused tick was undone
        Assert.False(api.Items[1].IsDone);
        Assert.Single(cut.FindAll(".pv2-cb.on, .tp-ckb[aria-checked=true], .td-sub-check.on"));
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void Click_the_text_edit_Enter_saves_and_Esc_cancels(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Old text", "Keep");
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        cut.FindAll(".cl-text")[0].Click();
        var box = cut.Find("input.cl-edit");
        Assert.Equal("300", box.GetAttribute("maxlength"));
        box.Input("New text");
        box.KeyDown(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Assert.Equal("New text", api.Items[0].Text));
        Assert.Empty(cut.FindAll("input.cl-edit"));
        Assert.Contains("New text", cut.Markup);

        var calls = api.Calls.Count;
        cut.FindAll(".cl-text")[1].Click();
        cut.Find("input.cl-edit").Input("Thrown away");
        cut.Find("input.cl-edit").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal(calls, api.Calls.Count);
        Assert.Equal("Keep", api.Items[1].Text);
        Assert.Contains("Keep", cut.Markup);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void The_bin_deletes_the_item(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "A", "B");
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        cut.FindAll("button.cl-del")[0].Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(RowSel(variant))));
        Assert.Equal(["B"], api.Items.Select(i => i.Text));
        Assert.Contains("DELETE /api/projects/tasks/{task}/checklist/{item}", api.Calls);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void Move_down_sends_the_full_list_in_the_new_order(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "One", "Two", "Three");
        var before = api.Items.Select(i => i.Id).ToList();
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant);
        cut.FindAll("button.cl-more")[0].Click();
        cut.Find("[data-move=down]").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Two", "One", "Three"], cut.FindAll(".cl-text, .tx").Select(e => e.TextContent.Trim()).Where(t => t is "One" or "Two" or "Three").ToList()));
        Assert.Contains("PUT /api/projects/tasks/{task}/checklist/order", api.Calls);
        var sent = JsonDocument.Parse(api.Bodies.Last()).RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetGuid()).ToList();
        Assert.Equal([before[1], before[0], before[2]], sent);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void Make_subtask_removes_the_item_and_tells_the_host_once(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Check barcode format", "Share sheet");
        var made = 0;
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant, made: () => made++);
        var button = cut.FindAll("button.cl-mk")[0];
        Assert.Equal("Make subtask", button.TextContent.Trim());
        button.Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(RowSel(variant))));
        Assert.Equal(1, made);
        Assert.Equal(["Share sheet"], api.Items.Select(i => i.Text));
        Assert.Contains("POST /api/projects/tasks/{task}/checklist/{item}/make-subtask", api.Calls);
        Assert.DoesNotContain("Check barcode format", cut.Markup);
    }

    [Fact]
    public void A_second_click_while_Make_subtask_is_running_sends_nothing_more()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "One", "Two") { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var made = 0;
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, "panel", made: () => made++);
        cut.FindAll("button.cl-mk")[0].Click();
        cut.FindAll("button.cl-mk")[1].Click();
        api.Hold.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(1, made));
        Assert.Equal(1, api.Calls.Count(c => c.EndsWith("/make-subtask")));
        Assert.Single(api.Items);
    }

    [Fact]
    public void When_Make_subtask_is_refused_the_item_stays_and_the_host_is_not_told()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Stay") { ForceNext = HttpStatusCode.Forbidden };
        var made = 0;
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, "panel", made: () => made++);
        cut.Find("button.cl-mk").Click();
        cut.WaitForAssertion(() => Assert.Contains("can read this checklist but not change it", cut.Markup));
        Assert.Equal(0, made);
        Assert.Single(cut.FindAll(".pv2p-cl"));
        Assert.Contains("Stay", cut.Markup);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("page")]
    [InlineData("drawer")]
    public void A_viewer_sees_the_items_and_no_controls(string variant)
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Read only", "Me too");
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, variant, ro: true);
        Assert.Equal(2, cut.FindAll(RowSel(variant)).Count);
        Assert.Empty(cut.FindAll("input"));
        Assert.Empty(cut.FindAll("button.cl-del, button.cl-more, button.cl-mk, .cl-text"));
        Assert.All(cut.FindAll("button.pv2-cb, button.tp-ckb, button.td-sub-check"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.Single(api.Calls);   // only the read
    }

    [Fact]
    public void An_empty_read_only_checklist_says_so_and_a_failed_load_offers_Try_again()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id);
        using var ctx = NewCtx(api);
        var cut = Render(ctx, id, "page", ro: true);
        Assert.Contains("No checklist items.", cut.Markup);

        var failing = new FakeApi(id, "X") { ListFails = true };
        using var ctx2 = NewCtx(failing);
        var cut2 = Render(ctx2, id, "panel");
        Assert.Contains("Couldn't load the checklist", cut2.Markup);
        Assert.Empty(cut2.FindAll(".pv2p-cl"));
        failing.ListFails = false;
        cut2.Find(".pv2-err button").Click();
        cut2.WaitForAssertion(() => Assert.Single(cut2.FindAll(".pv2p-cl")));
    }

    // ───────── the three surfaces: Subtasks and Checklist, two separate sections ─────────

    [Fact]
    public void Side_panel_has_Subtasks_and_a_separate_Checklist()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Quick to-do", "Another");
        using var ctx = NewCtx(api);
        var subs = new List<ProjectTaskDto> { Sub("Export SKUs", "done"), Sub("Clean units"), Sub("Load into ERP") };
        var made = 0;
        var cut = ctx.Render<ProjectTaskPanel>(p => p
            .Add(x => x.Task, Task(id)).Add(x => x.Subtasks, subs).Add(x => x.Today, DateTime.Today).Add(x => x.Options, ProjectStatusUi.StageDefaults)
            .Add(x => x.OnSubtaskMade, EventCallback.Factory.Create(new object(), () => made++)));
        cut.WaitForState(() => cut.FindAll("[data-sec=checklist] .pv2p-cl").Count == 2, TimeSpan.FromSeconds(5));

        var subtasks = cut.Find("[data-sec=subtasks]");
        Assert.StartsWith("Subtasks", subtasks.QuerySelector("h4")!.TextContent.Trim());
        Assert.Equal("1/3", subtasks.QuerySelector(".pv2-num")!.TextContent.Trim());
        Assert.Equal(3, subtasks.QuerySelectorAll(".pv2p-cl").Length);
        Assert.Equal("Add a subtask", subtasks.QuerySelector("input")!.GetAttribute("placeholder"));
        Assert.DoesNotContain("Quick to-do", subtasks.TextContent);

        var checklist = cut.Find("[data-sec=checklist]");
        Assert.StartsWith("Checklist", checklist.QuerySelector("h4")!.TextContent.Trim());
        Assert.Equal("0/2", checklist.QuerySelector(".pv2-num")!.TextContent.Trim());
        Assert.Equal(["Quick to-do", "Another"], checklist.QuerySelectorAll(".cl-text").Select(e => e.TextContent.Trim()));
        Assert.DoesNotContain("Export SKUs", checklist.TextContent);

        cut.Find("[data-sec=checklist] button.cl-mk").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, made));
        Assert.Equal(1, cut.FindAll("[data-sec=checklist] .pv2p-cl").Count);
        Assert.Equal("1/3", cut.Find("[data-sec=subtasks] .pv2-num").TextContent.Trim());   // light items never move the subtask count
    }

    [Fact]
    public void Full_page_has_Subtasks_and_a_separate_Checklist_card()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Page to-do");
        using var ctx = NewCtx(api);
        var made = 0;
        var cut = ctx.Render<ProjectTaskPage>(p => p
            .Add(x => x.Task, Task(id)).Add(x => x.Subtasks, new List<ProjectTaskDto> { Sub("Real subtask", "done"), Sub("Second") })
            .Add(x => x.OnSubtaskMade, EventCallback.Factory.Create(new object(), () => made++)));
        cut.WaitForState(() => cut.FindAll(".cll .cl-row").Count == 1, TimeSpan.FromSeconds(5));

        var heads = cut.FindAll(".tp-sec-h h3").Select(h => h.TextContent.Trim()).ToList();
        Assert.Contains("Subtasks", heads);
        Assert.Contains("Checklist", heads);
        Assert.True(heads.IndexOf("Subtasks") < heads.IndexOf("Checklist"));
        var subs = cut.FindAll(".tp-sec").First(s => s.QuerySelector("h3")!.TextContent.Trim() == "Subtasks");
        Assert.Equal("1 of 2", subs.QuerySelector(".pv2-num")!.TextContent.Trim());
        Assert.Contains("Real subtask", subs.TextContent);
        Assert.Equal("Add a subtask and press Enter", subs.QuerySelector("input")!.GetAttribute("placeholder"));
        var list = cut.Find(".cll");
        Assert.Equal("0 of 1", list.QuerySelector(".pv2-num")!.TextContent.Trim());
        Assert.DoesNotContain("Real subtask", list.TextContent);
        Assert.Contains("width:50%", cut.Find(".tp-meter i").GetAttribute("style"));   // the task's progress bar stays the subtask one (1 of 2)

        cut.Find(".cll button.cl-mk").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, made));
    }

    [Fact]
    public void Phone_drawer_has_Subtasks_and_a_separate_Checklist()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id, "Phone to-do");
        using var ctx = NewCtx(api);
        var made = 0;
        var cut = ctx.Render<ProjectTaskDrawer>(p => p
            .Add(x => x.Task, Task(id)).Add(x => x.Subtasks, new List<ProjectTaskDto> { Sub("Real subtask") })
            .Add(x => x.OnSubtaskMade, EventCallback.Factory.Create(new object(), () => made++)));
        cut.WaitForState(() => cut.FindAll(".cll-drawer .td-subtask").Count == 1, TimeSpan.FromSeconds(5));

        var heads = cut.FindAll(".td-sub-head > span:first-child").Select(h => h.TextContent.Trim()).ToList();
        Assert.Equal(["Subtasks", "Checklist"], heads);
        Assert.Equal("Add a subtask and press Enter", cut.FindAll(".td-sub-add input")[0].GetAttribute("placeholder"));
        Assert.Equal("Add a checklist item and press Enter", cut.Find(".cll-drawer .td-sub-add input").GetAttribute("placeholder"));
        cut.Find(".cll-drawer button.cl-mk").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, made));
    }

    [Fact]
    public void A_subtask_has_no_checklist_section_on_any_surface()
    {
        var id = Guid.NewGuid();
        var api = new FakeApi(id);
        using var ctx = NewCtx(api);
        var child = Task(id, "Child", parent: Guid.NewGuid());
        var page = ctx.Render<ProjectTaskPage>(p => p.Add(x => x.Task, child));
        Assert.Empty(page.FindAll(".cll"));
        var drawer = ctx.Render<ProjectTaskDrawer>(p => p.Add(x => x.Task, child));
        Assert.Empty(drawer.FindAll(".cll"));
        var panel = ctx.Render<ProjectTaskPanel>(p => p.Add(x => x.Task, child).Add(x => x.Today, DateTime.Today).Add(x => x.Options, ProjectStatusUi.StageDefaults));
        panel.WaitForState(() => panel.FindAll(".pv2p-b .pv2p-kvs").Count > 0, TimeSpan.FromSeconds(5));
        Assert.Empty(panel.FindAll("[data-sec=checklist]"));
        Assert.DoesNotContain(api.Calls, c => c.Contains("/checklist"));
    }

    [Fact]
    public void The_page_hands_the_refresh_to_the_panel_the_full_page_and_the_phone_drawer()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "src/IPop.Web/Pages/Projects.razor"));
        foreach (var host in new[] { "<ProjectTaskPage ", "<ProjectTaskPanel ", "<ProjectTaskDrawer " })
        {
            var tag = page[page.IndexOf(host, StringComparison.Ordinal)..];
            tag = tag[..tag.IndexOf("/>", StringComparison.Ordinal)];
            Assert.Contains("OnSubtaskMade=\"HandleSubtaskMade\"", tag);
        }
    }
}
