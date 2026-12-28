using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using IPop.Web.Components.Projects;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Checklist items are subtasks. Bug: on desktop (side panel and full page) an item could not be edited or
/// deleted, because only the phone drawer had a delete button and nothing could rename. These tests cover the
/// service (rename, delete, order, Viewer read-only), the reorder endpoint and the shared ProjectChecklist rows.
public class ProjectChecklistServiceTests
{
    private sealed class World(TestDb db, ProjectService svc, User owner, User viewer, Guid projectId, Guid taskId, List<Guid> items) : IDisposable
    {
        public TestDb Db { get; } = db; public ProjectService Svc { get; } = svc; public User Owner { get; } = owner; public User Viewer { get; } = viewer;
        public Guid ProjectId { get; } = projectId; public Guid TaskId { get; } = taskId; public List<Guid> Items { get; } = items;
        public void Dispose() => Db.Dispose();
    }

    private static async Task<World> SeedAsync(int items = 3)
    {
        var db = new TestDb();
        var owner = db.AddUser("CL_OWNER"); var viewer = db.AddUser("CL_VIEW");
        var svc = new ProjectService(db.Verify());
        var project = (await svc.CreateProjectAsync(owner.Id, new CreateProjectRequest("CL", null, 2026, owner.Id, null, null, null, null), default)).Project!;
        await svc.AddMemberAsync(owner.Id, project.Id, new AddProjectMemberRequest(viewer.Id, "viewer"), default);
        var task = (await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, null, "Parent", null, "todo", null, null, null, null, null, null), default)).Task!;
        var ids = new List<Guid>();
        for (var i = 1; i <= items; i++)
            ids.Add((await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, task.Id, $"Item {i}", null, "todo", null, null, null, null, null, null), default)).Task!.Id);
        return new World(db, svc, owner, viewer, project.Id, task.Id, ids);
    }

    private static UpdateTaskRequest Rename(string title) =>
        new(title, null, null, null, null, null, null, null, null, null, null, null, null, null);

    private static async Task<List<string>> Titles(World w) =>
        (await w.Svc.GetTasksAsync(w.ProjectId, w.TaskId, default)).Select(t => t.Title).ToList();

    [Fact]
    public async Task Member_can_rename_a_checklist_item_and_the_change_is_logged()
    {
        using var w = await SeedAsync();
        var res = await w.Svc.UpdateTaskAsync(w.Owner.Id, w.Items[1], Rename("  Bring the tools  "), default);
        Assert.True(res.Success);
        Assert.Equal(["Item 1", "Bring the tools", "Item 3"], await Titles(w));
        var log = w.Db.Verify().ProjectTaskActivities.Single(a => a.TaskId == w.Items[1]);
        Assert.Equal(("title_changed", "Item 2", "Bring the tools"), (log.Action, log.OldValue, log.NewValue));
    }

    [Fact]
    public async Task Blank_or_overlong_rename_is_refused_and_keeps_the_text()
    {
        using var w = await SeedAsync();
        Assert.Equal("invalid_title", (await w.Svc.UpdateTaskAsync(w.Owner.Id, w.Items[0], Rename("   "), default)).Error);
        Assert.Equal("invalid_title", (await w.Svc.UpdateTaskAsync(w.Owner.Id, w.Items[0], Rename(new string('x', 301)), default)).Error);
        Assert.Equal("Item 1", (await Titles(w))[0]);
    }

    [Fact]
    public async Task Member_can_delete_a_checklist_item_and_undo_brings_it_back_in_place()
    {
        using var w = await SeedAsync();
        var del = await w.Svc.DeleteTaskAsync(w.Owner.Id, w.Items[1], default);
        Assert.True(del.Success);
        Assert.Equal(["Item 1", "Item 3"], await Titles(w));
        var parent = await w.Svc.GetTaskAsync(w.TaskId, w.Owner.Id, default);
        Assert.Equal(2, parent!.SubtaskCount);
        Assert.True((await w.Svc.RestoreTasksAsync(w.Owner.Id, w.ProjectId, del.BatchId!.Value, default)).Success);
        Assert.Equal(["Item 1", "Item 2", "Item 3"], await Titles(w));
    }

    [Fact]
    public async Task Viewer_cannot_rename_delete_or_reorder_the_checklist()
    {
        using var w = await SeedAsync();
        Assert.Equal("forbidden", (await w.Svc.UpdateTaskAsync(w.Viewer.Id, w.Items[0], Rename("Nope"), default)).Error);
        Assert.Equal("forbidden", (await w.Svc.DeleteTaskAsync(w.Viewer.Id, w.Items[0], default)).Error);
        Assert.Equal("forbidden", (await w.Svc.ReorderSubtasksAsync(w.Viewer.Id, w.TaskId, [w.Items[2], w.Items[1], w.Items[0]], default)).Error);
        Assert.Equal(["Item 1", "Item 2", "Item 3"], await Titles(w));
    }

    [Fact]
    public async Task Reorder_sets_the_new_order_for_every_item()
    {
        using var w = await SeedAsync();
        var res = await w.Svc.ReorderSubtasksAsync(w.Owner.Id, w.TaskId, [w.Items[2], w.Items[0], w.Items[1]], default);
        Assert.True(res.Success);
        Assert.Equal(["Item 3", "Item 1", "Item 2"], await Titles(w));
    }

    [Fact]
    public async Task Reorder_with_a_stale_or_wrong_list_is_refused_and_changes_nothing()
    {
        using var w = await SeedAsync();
        Assert.Equal("invalid_order", (await w.Svc.ReorderSubtasksAsync(w.Owner.Id, w.TaskId, [w.Items[1], w.Items[0]], default)).Error);
        Assert.Equal("invalid_order", (await w.Svc.ReorderSubtasksAsync(w.Owner.Id, w.TaskId, [w.Items[1], w.Items[1], w.Items[0]], default)).Error);
        Assert.Equal("invalid_order", (await w.Svc.ReorderSubtasksAsync(w.Owner.Id, w.TaskId, [w.Items[1], w.Items[0], Guid.NewGuid()], default)).Error);
        Assert.Equal("task_not_found", (await w.Svc.ReorderSubtasksAsync(w.Owner.Id, Guid.NewGuid(), [], default)).Error);
        Assert.Equal(["Item 1", "Item 2", "Item 3"], await Titles(w));
    }

    [Fact]
    public async Task Ticking_an_item_keeps_its_place_and_a_new_item_goes_to_the_end()
    {
        using var w = await SeedAsync();
        await w.Svc.ReorderSubtasksAsync(w.Owner.Id, w.TaskId, [w.Items[2], w.Items[0], w.Items[1]], default);
        // Tick the first row (Item 3), then add a new item: order must not jump.
        Assert.True((await w.Svc.MoveTaskAsync(w.Owner.Id, w.Items[2], new TaskMoveRequest("done", null), default)).Success);
        Assert.Equal(["Item 3", "Item 1", "Item 2"], await Titles(w));
        await w.Svc.CreateTaskAsync(w.Owner.Id, new CreateTaskRequest(w.ProjectId, w.TaskId, "Item 4", null, "todo", null, null, null, null, null, null), default);
        Assert.Equal(["Item 3", "Item 1", "Item 2", "Item 4"], await Titles(w));
        // And untick it again.
        Assert.True((await w.Svc.MoveTaskAsync(w.Owner.Id, w.Items[2], new TaskMoveRequest("todo", null), default)).Success);
        Assert.Equal(["Item 3", "Item 1", "Item 2", "Item 4"], await Titles(w));
    }

    [Fact]
    public async Task Moving_a_normal_task_still_goes_to_the_end_of_its_new_status()
    {
        using var w = await SeedAsync(0);
        var a = (await w.Svc.CreateTaskAsync(w.Owner.Id, new CreateTaskRequest(w.ProjectId, null, "A", null, "doing", null, null, null, null, null, null), default)).Task!;
        var b = (await w.Svc.CreateTaskAsync(w.Owner.Id, new CreateTaskRequest(w.ProjectId, null, "B", null, "todo", null, null, null, null, null, null), default)).Task!;
        var moved = (await w.Svc.MoveTaskAsync(w.Owner.Id, b.Id, new TaskMoveRequest("doing", null), default)).Task!;
        Assert.True(moved.SortOrder > a.SortOrder);
    }
}

/// The reorder route on the real endpoint map: member 200 + projectChanged, Viewer 403, stale list 422.
public class ProjectChecklistEndpointTests
{
    private sealed class Realtime : IRealtime
    {
        public List<(string Evt, object? Payload)> Events { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) { lock (Events) Events.Add((evt, payload)); return Task.CompletedTask; }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => ToAllAsync(evt, payload, ct);
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Reorder_route_checks_the_role_the_list_and_tells_other_clients()
    {
        using var t = new TestDb();
        var owner = t.AddUser("CL_OWN"); var viewer = t.AddUser("CL_VIE");
        var svc = new ProjectService(t.Verify());
        var project = (await svc.CreateProjectAsync(owner.Id, new CreateProjectRequest("CL", null, 2026, owner.Id, null, null, null, null), default)).Project!;
        await svc.AddMemberAsync(owner.Id, project.Id, new AddProjectMemberRequest(viewer.Id, "viewer"), default);
        var parent = (await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, null, "P", null, "todo", null, null, null, null, null, null), default)).Task!;
        var ids = new List<Guid>();
        foreach (var n in new[] { "One", "Two" })
            ids.Add((await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, parent.Id, n, null, "todo", null, null, null, null, null, null), default)).Task!.Id);

        var realtime = new Realtime();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
        b.Services.AddSingleton<IRealtime>(realtime);
        b.Services.AddSingleton<INotificationGatewayService, HubWorld.Gateway>();
        b.Services.AddScoped<IProjectService, ProjectService>();
        b.Services.AddScoped<IProjectChecklistItems, ProjectService>();
        await using var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProjectChecklist();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        async Task<HttpStatusCode> Put(string nik, IReadOnlyList<Guid> order)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, $"/api/projects/tasks/{parent.Id}/subtasks/order") { Content = JsonContent.Create(new ReorderSubtasksRequest(order)) };
            req.Headers.Add("X-Test-Nik", nik);
            return (await http.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Put("CL_VIE", [ids[1], ids[0]]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Put("CL_OWN", [ids[1]]));
        Assert.Empty(realtime.Events);
        Assert.Equal(HttpStatusCode.OK, await Put("CL_OWN", [ids[1], ids[0]]));
        Assert.Equal([("projectChanged", (object?)project.Id)], realtime.Events.Select(e => (e.Evt, e.Payload)).ToList());
        Assert.Equal(["Two", "One"], (await new ProjectService(t.Verify()).GetTasksAsync(project.Id, parent.Id, default)).Select(x => x.Title));
        Assert.Contains(t.Verify().AuditLogs, a => a.Action == "projects.task.reorder-checklist" && a.EntityId == parent.Id.ToString());
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}

/// The shared rows: click the text to edit (Enter saves, Esc cancels), bin deletes, drag reorders, Viewer reads.
public class ProjectChecklistRowsTests
{
    private static ProjectTaskDto Item(string title, string status = "todo") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), title, null, status, null, null, null,
            null, null, 0, null, false, null, false, null, Guid.NewGuid(), "Owner", [], 0, 0, DateTime.UtcNow, DateTime.UtcNow);

    private static BunitContext NewCtx()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<IPop.Web.Services.OverlayStack>();
        return ctx;
    }

    private sealed class Spy
    {
        public List<(Guid Id, string Title)> Renamed { get; } = [];
        public List<Guid> Deleted { get; } = [];
        public List<ProjectTaskDto> Toggled { get; } = [];
        public List<IReadOnlyList<Guid>> Orders { get; } = [];
    }

    private static IRenderedComponent<ProjectChecklist> Render(BunitContext ctx, string variant, IReadOnlyList<ProjectTaskDto> items, Spy spy, bool ro = false) =>
        ctx.Render<ProjectChecklist>(p => p
            .Add(x => x.Variant, variant).Add(x => x.Items, items).Add(x => x.ReadOnly, ro)
            .Add(x => x.OnRename, ((Guid Id, string Title) a) => spy.Renamed.Add(a))
            .Add(x => x.OnDelete, (Guid id) => spy.Deleted.Add(id))
            .Add(x => x.OnToggle, (ProjectTaskDto t) => spy.Toggled.Add(t))
            .Add(x => x.OnReorder, (IReadOnlyList<Guid> ids) => spy.Orders.Add(ids)));

    [Theory]
    [InlineData("page", ".tp-li.cl-row")]
    [InlineData("panel", ".pv2p-cl.cl-row")]
    [InlineData("drawer", ".td-subtask.cl-row")]
    public void Click_the_text_edit_then_Enter_saves_and_Esc_cancels(string variant, string row)
    {
        using var ctx = NewCtx();
        var a = Item("Buy cable"); var b = Item("Test cable");
        var spy = new Spy();
        var cut = Render(ctx, variant, [a, b], spy);
        Assert.Equal(2, cut.FindAll(row).Count);

        cut.FindAll(".cl-text")[0].Click();
        var box = cut.Find("input.cl-edit");
        Assert.Equal("Buy cable", box.GetAttribute("value"));
        box.Input("Buy two cables");
        box.KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal([(a.Id, "Buy two cables")], spy.Renamed);
        Assert.Empty(cut.FindAll("input.cl-edit"));

        cut.FindAll(".cl-text")[1].Click();
        var second = cut.Find("input.cl-edit");
        second.Input("Throw away");
        second.KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Single(spy.Renamed);
        Assert.Empty(cut.FindAll("input.cl-edit"));
        Assert.Contains("Test cable", cut.Markup);
    }

    [Fact]
    public void Blank_or_unchanged_text_saves_nothing_and_blur_keeps_the_edit()
    {
        using var ctx = NewCtx();
        var a = Item("Keep me"); var spy = new Spy();
        var cut = Render(ctx, "page", [a], spy);
        cut.Find(".cl-text").Click();
        cut.Find("input.cl-edit").Input("   ");
        cut.Find("input.cl-edit").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        cut.Find(".cl-text").Click();
        cut.Find("input.cl-edit").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Empty(spy.Renamed);
        cut.Find(".cl-text").Click();
        cut.Find("input.cl-edit").Input("Changed on blur");
        cut.Find("input.cl-edit").Blur();
        Assert.Equal([(a.Id, "Changed on blur")], spy.Renamed);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("panel")]
    [InlineData("drawer")]
    public void Each_row_has_a_delete_button_and_a_tick_box(string variant)
    {
        using var ctx = NewCtx();
        var a = Item("One"); var b = Item("Two", "done"); var spy = new Spy();
        var cut = Render(ctx, variant, [a, b], spy);
        cut.FindAll("button.cl-del")[1].Click();
        Assert.Equal([b.Id], spy.Deleted);
        cut.FindAll("button[aria-label], button.td-sub-check")
           .First(x => x.ClassList.Contains("tp-ckb") || x.ClassList.Contains("pv2-cb") || x.ClassList.Contains("td-sub-check")).Click();
        Assert.Equal([a.Id], spy.Toggled.Select(t => t.Id));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("panel")]
    public void Dragging_a_row_onto_another_sends_the_full_new_order(string variant)
    {
        using var ctx = NewCtx();
        var a = Item("A"); var b = Item("B"); var c = Item("C"); var spy = new Spy();
        var cut = Render(ctx, variant, [a, b, c], spy);
        var rows = cut.FindAll(".cl-row");
        Assert.All(rows, r => Assert.Equal("true", r.GetAttribute("draggable")));

        rows[0].DragStart();                    // A onto C: A goes after C
        cut.FindAll(".cl-row")[2].Drop();
        Assert.Equal([b.Id, c.Id, a.Id], spy.Orders[0]);

        cut.FindAll(".cl-row")[2].DragStart();  // C onto A: C goes before A
        cut.FindAll(".cl-row")[0].Drop();
        Assert.Equal([c.Id, a.Id, b.Id], spy.Orders[1]);

        cut.FindAll(".cl-row")[1].DragStart();  // dropping on itself is not a change
        cut.FindAll(".cl-row")[1].Drop();
        Assert.Equal(2, spy.Orders.Count);
    }

    [Fact]
    public void Phone_drawer_rows_do_not_drag()
    {
        using var ctx = NewCtx();
        var cut = Render(ctx, "drawer", [Item("A"), Item("B")], new Spy());
        Assert.All(cut.FindAll(".cl-row"), r => Assert.Equal("false", r.GetAttribute("draggable")));
        Assert.Empty(cut.FindAll(".cl-grip"));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("panel")]
    [InlineData("drawer")]
    public void Viewer_sees_the_items_but_cannot_edit_delete_drag_or_tick(string variant)
    {
        using var ctx = NewCtx();
        var cut = Render(ctx, variant, [Item("A"), Item("B", "done")], new Spy(), ro: true);
        Assert.Equal(2, cut.FindAll(".cl-row").Count);
        Assert.Empty(cut.FindAll(".cl-text, input.cl-edit, .cl-del, .cl-grip"));
        Assert.All(cut.FindAll(".cl-row"), r => Assert.Equal("false", r.GetAttribute("draggable")));
        Assert.All(cut.FindAll(".cl-row button"), x => Assert.True(x.HasAttribute("disabled")));
    }

    [Theory]
    [InlineData("page")]
    [InlineData("panel")]
    [InlineData("drawer")]
    public void Move_menu_offers_up_and_down_but_not_past_the_ends(string variant)
    {
        using var ctx = NewCtx();
        var a = Item("A"); var b = Item("B"); var c = Item("C"); var spy = new Spy();
        var cut = Render(ctx, variant, [a, b, c], spy);
        Assert.Equal(3, cut.FindAll("button.cl-more").Count);
        Assert.Empty(cut.FindAll(".cl-menu"));

        cut.FindAll("button.cl-more")[0].Click();
        Assert.Equal(["down"], cut.FindAll(".cl-menu [data-move]").Select(x => x.GetAttribute("data-move")));
        cut.FindAll("button.cl-more")[0].Click();                       // the same button closes it
        Assert.Empty(cut.FindAll(".cl-menu"));

        cut.FindAll("button.cl-more")[1].Click();
        Assert.Equal(["up", "down"], cut.FindAll(".cl-menu [data-move]").Select(x => x.GetAttribute("data-move")));
        cut.Find(".cl-menu-scrim").Click();                              // a tap outside closes it
        Assert.Empty(cut.FindAll(".cl-menu"));

        cut.FindAll("button.cl-more")[2].Click();
        Assert.Equal(["up"], cut.FindAll(".cl-menu [data-move]").Select(x => x.GetAttribute("data-move")));
        Assert.Contains("Move up", cut.Find(".cl-menu").TextContent);
        Assert.DoesNotContain("Move down", cut.Find(".cl-menu").TextContent);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("drawer")]
    public void Move_up_and_Move_down_send_the_full_new_order_and_close_the_menu(string variant)
    {
        using var ctx = NewCtx();
        var a = Item("A"); var b = Item("B"); var c = Item("C"); var spy = new Spy();
        var cut = Render(ctx, variant, [a, b, c], spy);

        cut.FindAll("button.cl-more")[1].Click();
        cut.Find(".cl-menu [data-move=down]").Click();                   // B down: A C B
        Assert.Equal([a.Id, c.Id, b.Id], spy.Orders[0]);
        Assert.Empty(cut.FindAll(".cl-menu"));

        cut.FindAll("button.cl-more")[2].Click();
        cut.Find(".cl-menu [data-move=up]").Click();                     // C up: A C B (the host has not reloaded, so rows are still A B C)
        Assert.Equal([a.Id, c.Id, b.Id], spy.Orders[1]);

        cut.FindAll("button.cl-more")[0].Click();
        cut.Find(".cl-menu [data-move=down]").Click();                   // A down: B A C
        Assert.Equal([b.Id, a.Id, c.Id], spy.Orders[2]);
    }

    [Fact]
    public async Task Escape_and_phone_Back_close_the_move_menu_first_without_reordering()
    {
        using var ctx = NewCtx();
        var stack = ctx.Services.GetRequiredService<IPop.Web.Services.OverlayStack>();
        var spy = new Spy();
        var cut = Render(ctx, "drawer", [Item("A"), Item("B")], spy);
        Assert.False(stack.Any);
        cut.FindAll("button.cl-more")[0].Click();
        Assert.True(stack.Any);                                           // Esc / Back now close the menu, not the sheet behind it
        Assert.True(await stack.CloseTopAsync());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".cl-menu")));
        Assert.False(stack.Any);
        Assert.Empty(spy.Orders);

        cut.FindAll("button.cl-more")[0].Click();                         // picking an item and a tap outside both release the layer
        cut.Find(".cl-menu [data-move=down]").Click();
        Assert.False(stack.Any);
        cut.FindAll("button.cl-more")[1].Click();
        cut.Find(".cl-menu-scrim").Click();
        Assert.False(stack.Any);
    }

    [Fact]
    public async Task Overlay_layer_is_released_when_the_open_menus_item_disappears()
    {
        using var ctx = NewCtx();
        var stack = ctx.Services.GetRequiredService<IPop.Web.Services.OverlayStack>();
        var a = Item("A"); var b = Item("B"); var c = Item("C");
        var cut = Render(ctx, "page", [a, b, c], new Spy());
        cut.FindAll("button.cl-more")[1].Click();
        Assert.True(stack.Any);
        cut.Render(p => p.Add(x => x.Items, (IReadOnlyList<ProjectTaskDto>)[a, c]));   // B was deleted by someone else
        Assert.Empty(cut.FindAll(".cl-menu"));
        Assert.False(stack.Any);                                                         // Esc now reaches the sheet, not a dead menu
        Assert.False(await stack.CloseTopAsync());
    }

    [Fact]
    public async Task A_second_Move_while_the_first_call_is_running_is_ignored()
    {
        using var ctx = NewCtx();
        var a = Item("A"); var b = Item("B"); var c = Item("C");
        var gate = new TaskCompletionSource();
        var orders = new List<IReadOnlyList<Guid>>();
        var cut = ctx.Render<ProjectChecklist>(p => p
            .Add(x => x.Variant, "drawer").Add(x => x.Items, (IReadOnlyList<ProjectTaskDto>)[a, b, c])
            .Add(x => x.OnReorder, async (IReadOnlyList<Guid> ids) => { orders.Add(ids); await gate.Task; }));

        cut.FindAll("button.cl-more")[0].Click();
        cut.Find(".cl-menu [data-move=down]").Click();                  // first call starts and waits
        cut.FindAll("button.cl-more")[1].Click();
        cut.Find(".cl-menu [data-move=down]").Click();                  // second tap while the first is in flight
        Assert.Single(orders);
        Assert.Equal([b.Id, a.Id, c.Id], orders[0]);

        gate.SetResult();
        await cut.InvokeAsync(() => Task.Delay(20));
        cut.FindAll("button.cl-more")[1].Click();
        cut.Find(".cl-menu [data-move=down]").Click();                  // free again
        Assert.Equal(2, orders.Count);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("panel")]
    [InlineData("drawer")]
    public void Viewer_and_a_single_item_have_no_move_menu(string variant)
    {
        using var ctx = NewCtx();
        var viewer = Render(ctx, variant, [Item("A"), Item("B")], new Spy(), ro: true);
        Assert.Empty(viewer.FindAll("button.cl-more, .cl-menu, .cl-menu-scrim"));
        var single = Render(ctx, variant, [Item("Only")], new Spy());
        Assert.Empty(single.FindAll("button.cl-more"));
        Assert.Single(single.FindAll("button.cl-del"));
    }

    [Fact]
    public void Phone_sheet_passes_the_reorder_handler_through()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "src/IPop.Web/Pages/Projects.razor"));
        Assert.Contains("OnReorderSubtasks=\"HandleReorderSubtasks\"", page[page.IndexOf("<ProjectTaskDrawer ", StringComparison.Ordinal)..]);
        var drawer = File.ReadAllText(Path.Combine(dir.FullName, "src/IPop.Web/Components/Projects/ProjectTaskDrawer.razor"));
        Assert.Contains("OnReorder=\"OnReorderSubtasks\"", drawer);
    }

    private sealed class NoApi : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static BunitContext NewSurfaceCtx()
    {
        var ctx = NewCtx();
        var http = new HttpClient(new NoApi()) { BaseAddress = new Uri("http://localhost/") };
        var auth = new IPop.Web.Services.AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new IPop.Web.Services.TimerState(auth));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new IPop.Web.Services.MediaStream(auth, http));
        ctx.Services.AddSingleton<IPop.Web.Services.ToastService>();
        ctx.Services.AddScoped<IPop.Web.Services.OverlayStack>();
        ctx.Services.AddScoped<IPop.Web.Services.PeopleLinks>();
        ctx.Services.AddScoped<IPop.Web.Services.CalendarLinks>();
        ctx.Services.AddSingleton(new IPop.Web.Services.ChatAttachments(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new IPop.Web.Services.ConfirmService());
        return ctx;
    }

    [Fact]
    public void Full_page_wires_delete_rename_and_reorder_through_and_keeps_the_add_input()
    {
        using var ctx = NewSurfaceCtx();
        var parent = Item("Parent"); var a = Item("A"); var b = Item("B");
        var deleted = new List<Guid>(); var renamed = new List<(Guid, string)>(); var orders = new List<IReadOnlyList<Guid>>();
        var cut = ctx.Render<ProjectTaskPage>(p => p
            .Add(x => x.Task, parent).Add(x => x.Subtasks, new List<ProjectTaskDto> { a, b })
            .Add(x => x.OnDeleteSubtask, (Guid id) => deleted.Add(id))
            .Add(x => x.OnRenameSubtask, ((Guid Id, string Title) m) => renamed.Add((m.Id, m.Title)))
            .Add(x => x.OnReorderSubtasks, (IReadOnlyList<Guid> ids) => orders.Add(ids)));
        cut.FindAll("button.cl-del")[0].Click();
        Assert.Equal([a.Id], deleted);
        cut.FindAll(".cl-text")[1].Click();
        cut.Find("input.cl-edit").Input("B2");
        cut.Find("input.cl-edit").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal([(b.Id, "B2")], renamed);
        cut.FindAll(".cl-row")[0].DragStart();
        cut.FindAll(".cl-row")[1].Drop();
        Assert.Equal([[b.Id, a.Id]], orders.Select(o => o.ToList()).ToList());
        Assert.NotEmpty(cut.FindAll(".tp-li.add"));
    }

    [Fact]
    public void Side_panel_wires_delete_and_rename_through()
    {
        using var ctx = NewSurfaceCtx();
        var parent = Item("Parent"); var a = Item("A");
        var deleted = new List<Guid>(); var renamed = new List<(Guid, string)>();
        var cut = ctx.Render<ProjectTaskPanel>(p => p
            .Add(x => x.Task, parent).Add(x => x.Subtasks, new List<ProjectTaskDto> { a })
            .Add(x => x.Today, DateTime.Today).Add(x => x.Options, ProjectStatusUi.StageDefaults)
            .Add(x => x.OnDeleteSubtask, (Guid id) => deleted.Add(id))
            .Add(x => x.OnRenameSubtask, ((Guid Id, string Title) m) => renamed.Add((m.Id, m.Title))));
        cut.WaitForState(() => cut.FindAll(".pv2p-cl .cl-del").Count > 0, TimeSpan.FromSeconds(5));
        // The panel body renders one frame late and again after it shows; let that settle before clicking.
        System.Threading.Thread.Sleep(60);
        cut.WaitForState(() => cut.FindAll(".pv2p-cl .cl-del").Count > 0, TimeSpan.FromSeconds(5));
        cut.Find(".pv2p-cl .cl-del").Click();
        Assert.Equal([a.Id], deleted);
        cut.Find(".pv2p-cl .cl-text").Click();
        cut.Find("input.cl-edit").Input("A2");
        cut.Find("input.cl-edit").KeyDown(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal([(a.Id, "A2")], renamed);
        Assert.NotEmpty(cut.FindAll(".pv2p-add"));
    }

    [Fact]
    public void The_page_passes_the_checklist_handlers_to_the_panel_the_full_page_and_the_phone_sheet()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "src/IPop.Web/Pages/Projects.razor"));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(page,
            "OnDeleteSubtask=\"HandleDeleteSubtask\" OnRenameSubtask=\"HandleRenameSubtask\" OnReorderSubtasks=\"HandleReorderSubtasks\"").Count);
        Assert.Contains("OnRenameSubtask=\"HandleRenameSubtask\"", page[page.IndexOf("<ProjectTaskDrawer ", StringComparison.Ordinal)..]);
    }
}
