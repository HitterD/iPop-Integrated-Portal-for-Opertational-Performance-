using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Theme B2: the light checklist of a task, kept apart from the subtasks. The service rules (who writes, what an
/// item may hold, the all-or-nothing order and Make subtask) and the real endpoint map (403/404/422 and the
/// projectChanged push).
internal sealed class LightWorld : IDisposable
{
    public TestDb Db { get; } = new();
    public ProjectService Svc { get; }
    public User Owner { get; }
    public User Member { get; }
    public User Viewer { get; }
    public User Outsider { get; }
    public Guid ProjectId { get; }
    public Guid TaskId { get; }
    public Guid OtherTaskId { get; }

    public LightWorld()
    {
        Owner = Db.AddUser("LC_OWNER"); Member = Db.AddUser("LC_MEMBER"); Viewer = Db.AddUser("LC_VIEWER"); Outsider = Db.AddUser("LC_OUTSIDE");
        Svc = new ProjectService(Db.Verify());
        var project = Svc.CreateProjectAsync(Owner.Id, new CreateProjectRequest("LC", null, 2026, Owner.Id, null, null, null, null), default).Result.Project!;
        Svc.AddMemberAsync(Owner.Id, project.Id, new AddProjectMemberRequest(Member.Id, "member"), default).Wait();
        Svc.AddMemberAsync(Owner.Id, project.Id, new AddProjectMemberRequest(Viewer.Id, "viewer"), default).Wait();
        ProjectId = project.Id;
        new ProjectStatusService(Db.Verify()).GetAsync(project.Id, Owner.Id, default).Wait();   // the project's own statuses, as a real project has
        TaskId = NewTask("Parent");
        OtherTaskId = NewTask("Other");
    }

    public ProjectService Fresh() => new(Db.Verify());

    public Guid NewTask(string title, Guid? parent = null) =>
        Svc.CreateTaskAsync(Owner.Id, new CreateTaskRequest(ProjectId, parent, title, null, "todo", null, null, null, null, null, null), default).Result.Task!.Id;

    public async Task<List<ChecklistItemDto>> Add(params string[] texts)
    {
        var list = new List<ChecklistItemDto>();
        foreach (var t in texts) list.Add((await Fresh().AddAsync(Owner.Id, TaskId, t, default)).Value!);
        return list;
    }

    public async Task<List<string>> Texts(Guid? task = null) =>
        (await Fresh().ListAsync(Owner.Id, task ?? TaskId, default))!.Select(i => i.Text).ToList();

    public void Dispose() => Db.Dispose();
}

public class ProjectLightChecklistServiceTests
{
    [Fact]
    public async Task Items_start_empty_and_go_to_the_end_in_steps_of_100_trimmed()
    {
        using var w = new LightWorld();
        Assert.Empty((await w.Svc.ListAsync(w.Owner.Id, w.TaskId, default))!);
        var items = await w.Add("  Check barcode format  ", "Share mapping sheet", "Confirm UoM list");
        Assert.Equal([100, 200, 300], items.Select(i => i.SortOrder));
        Assert.Equal(["Check barcode format", "Share mapping sheet", "Confirm UoM list"], await w.Texts());
        Assert.All(items, i => { Assert.False(i.IsDone); Assert.Equal(w.TaskId, i.TaskId); });
        var row = w.Db.Verify().ProjectTaskChecklistItems.First();
        Assert.Equal(w.Owner.Id, row.CreatedById);
    }

    [Fact]
    public async Task Blank_overlong_and_too_many_are_refused()
    {
        using var w = new LightWorld();
        Assert.Equal("invalid_text", (await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, "   ", default)).Error);
        Assert.Equal("invalid_text", (await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, null, default)).Error);
        Assert.Equal("invalid_text", (await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, new string('x', 301), default)).Error);
        Assert.True((await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, new string('x', 300), default)).Success);

        using var db = w.Db.Verify();
        for (var n = 2; n <= IProjectChecklistItems.MaxItems; n++)
            db.ProjectTaskChecklistItems.Add(new ProjectTaskChecklistItem { Id = Guid.NewGuid(), TaskId = w.TaskId, Text = $"i{n}", SortOrder = n * 100, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.Equal("too_many_items", (await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, "one too many", default)).Error);
        Assert.Equal(IProjectChecklistItems.MaxItems, w.Db.Verify().ProjectTaskChecklistItems.Count());
    }

    [Fact]
    public async Task Rename_and_tick_change_only_their_field_and_a_blank_text_keeps_the_old_one()
    {
        using var w = new LightWorld();
        var a = (await w.Add("Old text"))[0];
        var ticked = await w.Fresh().UpdateAsync(w.Member.Id, w.TaskId, a.Id, new UpdateChecklistItemRequest(null, true), default);
        Assert.True(ticked.Value!.IsDone);
        Assert.Equal("Old text", ticked.Value.Text);
        var renamed = await w.Fresh().UpdateAsync(w.Member.Id, w.TaskId, a.Id, new UpdateChecklistItemRequest("  New text ", null), default);
        Assert.Equal("New text", renamed.Value!.Text);
        Assert.True(renamed.Value.IsDone);
        Assert.Equal("invalid_text", (await w.Fresh().UpdateAsync(w.Member.Id, w.TaskId, a.Id, new UpdateChecklistItemRequest("  ", null), default)).Error);
        var untick = await w.Fresh().UpdateAsync(w.Member.Id, w.TaskId, a.Id, new UpdateChecklistItemRequest(null, false), default);
        Assert.False(untick.Value!.IsDone);
        Assert.Equal("New text", (await w.Texts()).Single());
    }

    [Fact]
    public async Task Delete_removes_the_item_and_a_second_delete_says_it_is_gone()
    {
        using var w = new LightWorld();
        var items = await w.Add("A", "B");
        Assert.True((await w.Fresh().DeleteAsync(w.Member.Id, w.TaskId, items[0].Id, default)).Success);
        Assert.Equal(["B"], await w.Texts());
        Assert.Equal("item_not_found", (await w.Fresh().DeleteAsync(w.Member.Id, w.TaskId, items[0].Id, default)).Error);
    }

    [Fact]
    public async Task An_item_must_belong_to_the_task_in_the_request()
    {
        using var w = new LightWorld();
        var item = (await w.Add("Mine"))[0];
        var s = w.Fresh();
        Assert.Equal("item_not_found", (await s.UpdateAsync(w.Owner.Id, w.OtherTaskId, item.Id, new UpdateChecklistItemRequest("Hijack", true), default)).Error);
        Assert.Equal("item_not_found", (await s.DeleteAsync(w.Owner.Id, w.OtherTaskId, item.Id, default)).Error);
        Assert.Equal("item_not_found", (await s.MakeSubtaskAsync(w.Owner.Id, w.OtherTaskId, item.Id, default)).Error);
        Assert.Equal("invalid_order", (await s.ReorderAsync(w.Owner.Id, w.OtherTaskId, [item.Id], default)).Error);   // the other task has no items
        Assert.Equal(["Mine"], await w.Texts());
        Assert.False((await w.Fresh().ListAsync(w.Owner.Id, w.TaskId, default))![0].IsDone);
        Assert.Empty((await w.Fresh().GetTasksAsync(w.ProjectId, w.OtherTaskId, default)));
    }

    [Fact]
    public async Task Order_needs_the_full_list_and_a_stale_one_changes_nothing()
    {
        using var w = new LightWorld();
        var ids = (await w.Add("One", "Two", "Three")).Select(i => i.Id).ToList();
        Assert.True((await w.Fresh().ReorderAsync(w.Member.Id, w.TaskId, [ids[2], ids[0], ids[1]], default)).Success);
        Assert.Equal(["Three", "One", "Two"], await w.Texts());
        Assert.Equal([100, 200, 300], (await w.Fresh().ListAsync(w.Owner.Id, w.TaskId, default))!.Select(i => i.SortOrder));

        foreach (var bad in new[] { new List<Guid> { ids[0], ids[1] }, [ids[0], ids[0], ids[1]], [ids[0], ids[1], ids[2], Guid.NewGuid()], [ids[0], ids[1], Guid.NewGuid()] })
            Assert.Equal("invalid_order", (await w.Fresh().ReorderAsync(w.Member.Id, w.TaskId, bad, default)).Error);
        Assert.Equal(["Three", "One", "Two"], await w.Texts());

        // a new item goes after the moved ones
        await w.Add("Four");
        Assert.Equal(["Three", "One", "Two", "Four"], await w.Texts());
    }

    [Fact]
    public async Task A_viewer_reads_but_cannot_write_and_a_stranger_sees_nothing()
    {
        using var w = new LightWorld();
        var item = (await w.Add("Shared"))[0];
        Assert.Equal(["Shared"], (await w.Fresh().ListAsync(w.Viewer.Id, w.TaskId, default))!.Select(i => i.Text));
        Assert.Null(await w.Fresh().ListAsync(w.Outsider.Id, w.TaskId, default));
        Assert.Null(await w.Fresh().ListAsync(w.Viewer.Id, Guid.NewGuid(), default));

        foreach (var who in new[] { w.Viewer, w.Outsider })
        {
            var s = w.Fresh();
            Assert.Equal("forbidden", (await s.AddAsync(who.Id, w.TaskId, "x", default)).Error);
            Assert.Equal("forbidden", (await s.UpdateAsync(who.Id, w.TaskId, item.Id, new UpdateChecklistItemRequest("x", true), default)).Error);
            Assert.Equal("forbidden", (await s.DeleteAsync(who.Id, w.TaskId, item.Id, default)).Error);
            Assert.Equal("forbidden", (await s.ReorderAsync(who.Id, w.TaskId, [item.Id], default)).Error);
            Assert.Equal("forbidden", (await s.MakeSubtaskAsync(who.Id, w.TaskId, item.Id, default)).Error);
        }
        Assert.Equal(["Shared"], await w.Texts());
        Assert.Empty(await w.Fresh().GetTasksAsync(w.ProjectId, w.TaskId, default));
    }

    [Fact]
    public async Task A_missing_or_deleted_task_is_not_found()
    {
        using var w = new LightWorld();
        Assert.Equal("task_not_found", (await w.Fresh().AddAsync(w.Owner.Id, Guid.NewGuid(), "x", default)).Error);
        await w.Add("Item");
        await w.Fresh().DeleteTaskAsync(w.Owner.Id, w.TaskId, default);
        Assert.Equal("task_not_found", (await w.Fresh().AddAsync(w.Owner.Id, w.TaskId, "x", default)).Error);
        Assert.Null(await w.Fresh().ListAsync(w.Owner.Id, w.TaskId, default));
    }

    [Fact]
    public async Task Only_a_task_that_is_not_a_subtask_has_a_checklist()
    {
        using var w = new LightWorld();
        var sub = w.NewTask("Child", w.TaskId);
        Assert.Equal("not_top_level", (await w.Fresh().AddAsync(w.Owner.Id, sub, "x", default)).Error);
    }

    [Fact]
    public async Task Items_never_change_the_task_progress_which_stays_with_the_subtasks()
    {
        using var w = new LightWorld();
        var s1 = w.NewTask("S1", w.TaskId); w.NewTask("S2", w.TaskId);
        await w.Fresh().MoveTaskAsync(w.Owner.Id, s1, new TaskMoveRequest("done", null), default);
        async Task<(int, int)> Counts() { var t = (await w.Fresh().GetTaskAsync(w.TaskId, w.Owner.Id, default))!; return (t.SubtaskCount, t.SubtaskDoneCount); }
        Assert.Equal((2, 1), await Counts());
        var items = await w.Add("a", "b", "c");
        foreach (var i in items) await w.Fresh().UpdateAsync(w.Owner.Id, w.TaskId, i.Id, new UpdateChecklistItemRequest(null, true), default);
        Assert.Equal((2, 1), await Counts());
        var project = (await w.Fresh().GetProjectAsync(w.ProjectId, w.Owner.Id, default))!;
        var before = project.Progress;
        await w.Fresh().DeleteAsync(w.Owner.Id, w.TaskId, items[0].Id, default);
        Assert.Equal((2, 1), await Counts());
        Assert.Equal(before, (await w.Fresh().GetProjectAsync(w.ProjectId, w.Owner.Id, default))!.Progress);
    }

    // ───────── Make subtask ─────────

    [Fact]
    public async Task Make_subtask_creates_a_not_started_subtask_with_the_text_and_removes_the_item()
    {
        using var w = new LightWorld();
        var items = await w.Add("Check barcode format per SKU", "Share mapping sheet");
        w.NewTask("Existing subtask", w.TaskId);
        var res = await w.Fresh().MakeSubtaskAsync(w.Member.Id, w.TaskId, items[0].Id, default);
        Assert.True(res.Success);

        Assert.Equal(["Share mapping sheet"], await w.Texts());
        var subs = await w.Fresh().GetTasksAsync(w.ProjectId, w.TaskId, default);
        Assert.Equal(["Existing subtask", "Check barcode format per SKU"], subs.Select(s => s.Title));   // goes last
        var made = subs.Single(s => s.Id == res.Value!.SubtaskId);
        Assert.Equal(("todo", w.TaskId), (made.Status, made.ParentTaskId));
        Assert.Empty(made.Assignees);
        Assert.Null(made.DueDate);
        Assert.Equal(w.Member.Id, made.CreatedById);
        var parent = (await w.Fresh().GetTaskAsync(w.TaskId, w.Owner.Id, default))!;
        Assert.Equal(made.GroupId, parent.GroupId);
        Assert.Equal((2, 0), (parent.SubtaskCount, parent.SubtaskDoneCount));   // the new subtask counts toward progress
        var option = w.Db.Verify().ProjectStatusOptions.Where(o => o.ProjectId == w.ProjectId && o.Stage == "todo").Select(o => o.Id).ToList();
        Assert.Contains(w.Db.Verify().ProjectTasks.Single(t => t.Id == made.Id).StatusOptionId!.Value, option);
    }

    [Fact]
    public async Task A_ticked_item_becomes_a_done_subtask()
    {
        using var w = new LightWorld();
        var item = (await w.Add("Already done"))[0];
        await w.Fresh().UpdateAsync(w.Owner.Id, w.TaskId, item.Id, new UpdateChecklistItemRequest(null, true), default);
        var res = await w.Fresh().MakeSubtaskAsync(w.Owner.Id, w.TaskId, item.Id, default);
        var sub = w.Db.Verify().ProjectTasks.Single(t => t.Id == res.Value!.SubtaskId);
        Assert.Equal("done", sub.Status);
        Assert.NotNull(sub.CompletedAt);
        Assert.Equal("done", w.Db.Verify().ProjectStatusOptions.Single(o => o.Id == sub.StatusOptionId).Stage);
        var parent = (await w.Fresh().GetTaskAsync(w.TaskId, w.Owner.Id, default))!;
        Assert.Equal((1, 1), (parent.SubtaskCount, parent.SubtaskDoneCount));
        Assert.Empty(await w.Texts());
    }

    [Fact]
    public async Task Make_subtask_twice_makes_one_subtask()
    {
        using var w = new LightWorld();
        var item = (await w.Add("Once"))[0];
        Assert.True((await w.Fresh().MakeSubtaskAsync(w.Owner.Id, w.TaskId, item.Id, default)).Success);
        Assert.Equal("item_not_found", (await w.Fresh().MakeSubtaskAsync(w.Owner.Id, w.TaskId, item.Id, default)).Error);
        Assert.Single(await w.Fresh().GetTasksAsync(w.ProjectId, w.TaskId, default));
    }

    [Fact]
    public async Task A_failure_in_the_middle_of_Make_subtask_keeps_the_item_and_creates_no_subtask()
    {
        using var w = new LightWorld();
        var items = await w.Add("Keep me", "Other");
        // The database refuses the new subtask row, after the service has already asked to remove the item.
        w.Db.Db.Database.ExecuteSqlRaw("CREATE TRIGGER fail_subtask BEFORE INSERT ON ProjectTasks BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => w.Fresh().MakeSubtaskAsync(w.Owner.Id, w.TaskId, items[0].Id, default));
        Assert.Equal(["Keep me", "Other"], await w.Texts());
        Assert.Empty(await w.Fresh().GetTasksAsync(w.ProjectId, w.TaskId, default));

        w.Db.Db.Database.ExecuteSqlRaw("DROP TRIGGER fail_subtask");
        Assert.True((await w.Fresh().MakeSubtaskAsync(w.Owner.Id, w.TaskId, items[0].Id, default)).Success);   // and it works again afterwards
        Assert.Equal(["Other"], await w.Texts());
    }

    [Fact]
    public async Task Deleting_a_task_for_good_takes_its_items_with_it()
    {
        using var w = new LightWorld();
        await w.Add("A", "B");
        using (var db = w.Db.Verify())
        {
            await db.ProjectTasks.IgnoreQueryFilters().Where(t => t.Id == w.TaskId).ExecuteDeleteAsync();
        }
        Assert.Empty(w.Db.Verify().ProjectTaskChecklistItems);
    }
}

/// The routes on the real endpoint map (loopback host): member 200 + projectChanged + audit row, Viewer 403,
/// stranger 403 (write) / 404 (read), unknown ids 404, bad body or stale order 422.
public class ProjectLightChecklistEndpointTests
{
    private sealed class Realtime : IRealtime
    {
        public List<(string Evt, object? Payload)> Events { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) { lock (Events) Events.Add((evt, payload)); return Task.CompletedTask; }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => ToAllAsync(evt, payload, ct);
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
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

    private sealed class Host(LightWorld w, WebApplication app, HttpClient http, Realtime rt) : IAsyncDisposable
    {
        public LightWorld W { get; } = w; public Realtime Rt { get; } = rt;
        public async ValueTask DisposeAsync() { http.Dispose(); await app.DisposeAsync(); W.Dispose(); }

        public async Task<(HttpStatusCode Code, JsonElement Body)> Call(User? who, HttpMethod m, string path, object? body = null)
        {
            var req = new HttpRequestMessage(m, $"/api/projects/tasks/{path}");
            if (who is not null) req.Headers.Add("X-Test-Nik", who.Nik);
            if (body is not null) req.Content = JsonContent.Create(body);
            var res = await http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }
    }

    private static async Task<Host> StartAsync()
    {
        var w = new LightWorld();
        var rt = new Realtime();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(w.Db.Options));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
        b.Services.AddSingleton<IRealtime>(rt);
        b.Services.AddSingleton<INotificationGatewayService, HubWorld.Gateway>();
        b.Services.AddScoped<IProjectService, ProjectService>();
        b.Services.AddScoped<IProjectChecklistItems, ProjectService>();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProjectChecklist();
        await app.StartAsync();
        return new Host(w, app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, rt);
    }

    [Fact]
    public async Task A_member_adds_ticks_renames_orders_and_deletes_and_every_change_is_pushed_and_audited()
    {
        await using var h = await StartAsync();
        var t = h.W.TaskId; var me = h.W.Member;
        var a = await h.Call(me, HttpMethod.Post, $"{t}/checklist", new { text = "First" });
        Assert.Equal(HttpStatusCode.OK, a.Code);
        var aId = a.Body.GetProperty("id").GetGuid();
        var b = await h.Call(me, HttpMethod.Post, $"{t}/checklist", new { text = "Second" });
        var bId = b.Body.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await h.Call(me, HttpMethod.Put, $"{t}/checklist/{aId}", new { isDone = true })).Code);
        Assert.Equal(HttpStatusCode.OK, (await h.Call(me, HttpMethod.Put, $"{t}/checklist/{bId}", new { text = "Second!" })).Code);
        Assert.Equal(HttpStatusCode.OK, (await h.Call(me, HttpMethod.Put, $"{t}/checklist/order", new { ids = new[] { bId, aId } })).Code);

        var list = await h.Call(me, HttpMethod.Get, $"{t}/checklist");
        Assert.Equal(HttpStatusCode.OK, list.Code);
        Assert.Equal(["Second!", "First"], list.Body.EnumerateArray().Select(e => e.GetProperty("text").GetString()));
        Assert.Equal([false, true], list.Body.EnumerateArray().Select(e => e.GetProperty("isDone").GetBoolean()));

        Assert.Equal(HttpStatusCode.OK, (await h.Call(me, HttpMethod.Delete, $"{t}/checklist/{bId}")).Code);
        Assert.Equal(6, h.Rt.Events.Count(e => e.Evt == "projectChanged" && (Guid)e.Payload! == h.W.ProjectId));   // 2 adds, tick, rename, order, delete; the read pushes nothing
        var actions = h.W.Db.Verify().AuditLogs.Select(x => x.Action).ToList();
        foreach (var act in new[] { "add", "update", "reorder", "delete" })
            Assert.Contains($"projects.checklist.{act}", actions);
    }

    [Fact]
    public async Task Make_subtask_answers_with_the_new_subtask_and_pushes_projectChanged()
    {
        await using var h = await StartAsync();
        var item = (await h.W.Add("Turn me into a subtask"))[0];
        h.Rt.Events.Clear();
        var res = await h.Call(h.W.Member, HttpMethod.Post, $"{h.W.TaskId}/checklist/{item.Id}/make-subtask");
        Assert.Equal(HttpStatusCode.OK, res.Code);
        var subId = res.Body.GetProperty("subtaskId").GetGuid();
        Assert.Equal("Turn me into a subtask", (await h.W.Fresh().GetTasksAsync(h.W.ProjectId, h.W.TaskId, default)).Single(s => s.Id == subId).Title);
        Assert.Empty(await h.W.Texts());
        Assert.Single(h.Rt.Events, e => e.Evt == "projectChanged" && (Guid)e.Payload! == h.W.ProjectId);
        Assert.Contains(h.W.Db.Verify().AuditLogs, a => a.Action == "projects.checklist.make-subtask" && a.EntityId == h.W.TaskId.ToString());
        Assert.False(res.Body.TryGetProperty("nik", out _));
    }

    [Fact]
    public async Task Viewer_and_stranger_get_403_on_every_write_and_the_item_is_untouched()
    {
        await using var h = await StartAsync();
        var item = (await h.W.Add("Safe"))[0]; var t = h.W.TaskId;
        h.Rt.Events.Clear();
        foreach (var who in new[] { h.W.Viewer, h.W.Outsider })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Call(who, HttpMethod.Post, $"{t}/checklist", new { text = "x" })).Code);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Call(who, HttpMethod.Put, $"{t}/checklist/{item.Id}", new { isDone = true })).Code);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Call(who, HttpMethod.Put, $"{t}/checklist/order", new { ids = new[] { item.Id } })).Code);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Call(who, HttpMethod.Post, $"{t}/checklist/{item.Id}/make-subtask")).Code);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.Call(who, HttpMethod.Delete, $"{t}/checklist/{item.Id}")).Code);
        }
        Assert.Empty(h.Rt.Events);
        Assert.Equal(["Safe"], await h.W.Texts());
        // a Viewer may read; a stranger finds nothing
        Assert.Equal(HttpStatusCode.OK, (await h.Call(h.W.Viewer, HttpMethod.Get, $"{t}/checklist")).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(h.W.Outsider, HttpMethod.Get, $"{t}/checklist")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Call(null, HttpMethod.Get, $"{t}/checklist")).Code);
    }

    [Fact]
    public async Task Unknown_ids_are_404_an_item_of_another_task_is_404_and_bad_bodies_are_422()
    {
        await using var h = await StartAsync();
        var item = (await h.W.Add("Mine"))[0]; var me = h.W.Member;
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(me, HttpMethod.Post, $"{Guid.NewGuid()}/checklist", new { text = "x" })).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(me, HttpMethod.Put, $"{h.W.TaskId}/checklist/{Guid.NewGuid()}", new { isDone = true })).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(me, HttpMethod.Put, $"{h.W.OtherTaskId}/checklist/{item.Id}", new { isDone = true })).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(me, HttpMethod.Post, $"{h.W.OtherTaskId}/checklist/{item.Id}/make-subtask")).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Call(me, HttpMethod.Delete, $"{h.W.OtherTaskId}/checklist/{item.Id}")).Code);

        var blank = await h.Call(me, HttpMethod.Post, $"{h.W.TaskId}/checklist", new { text = " " });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blank.Code);
        Assert.Equal("invalid_text", blank.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await h.Call(me, HttpMethod.Post, $"{h.W.TaskId}/checklist", new { text = new string('y', 301) })).Code);
        var stale = await h.Call(me, HttpMethod.Put, $"{h.W.TaskId}/checklist/order", new { ids = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stale.Code);
        Assert.Equal("invalid_order", stale.Body.GetProperty("code").GetString());
        Assert.Empty(h.Rt.Events);
        Assert.Equal(["Mine"], await h.W.Texts());
    }
}
