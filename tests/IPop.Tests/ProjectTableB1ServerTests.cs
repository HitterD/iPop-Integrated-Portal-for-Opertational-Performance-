using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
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

/// Theme B1 server side: the Checkbox and Label field types (no migration: a string type and the same JSON column)
/// and the bulk "duplicate" action. The Table itself is covered by ProjectTableB1ViewTests.
public class ProjectFieldTypesB1Tests
{
    private static async Task<(TestDb Db, ProjectFieldService Svc, User Owner, Guid ProjectId, Guid TaskId)> SeedAsync()
    {
        var db = new TestDb();
        var owner = db.AddUser("B1_OWNER");
        var p = db.AddProject("B1", owner.Id);
        var ctx = db.Verify();
        var group = await ctx.ProjectGroups.FirstAsync(g => g.ProjectId == p.Id);
        var task = new ProjectTask { Id = Guid.NewGuid(), ProjectId = p.Id, GroupId = group.Id, Title = "T", Status = "todo", CreatedById = owner.Id };
        ctx.ProjectTasks.Add(task);
        await ctx.SaveChangesAsync();
        return (db, new ProjectFieldService(db.Verify()), owner, p.Id, task.Id);
    }

    [Fact]
    public async Task Checkbox_stores_true_and_unticking_removes_the_value()
    {
        var (db, svc, owner, pid, tid) = await SeedAsync();
        using var _ = db;
        var field = (await svc.CreateAsync(owner.Id, pid, new("Approved", "checkbox", null), default)).Data!;
        Assert.Equal("Checkbox", field.Type);
        Assert.Equal("true", (await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "true", default)).Data!.Value);
        Assert.Equal("true", Assert.Single((await svc.GetTaskValuesAsync(owner.Id, pid, tid, default)).Data!).Value);
        Assert.Equal("invalid_value", (await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "maybe", default)).Error);
        Assert.True((await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "false", default)).Success);
        Assert.Empty((await svc.GetTaskValuesAsync(owner.Id, pid, tid, default)).Data!);
    }

    [Fact]
    public async Task Label_keeps_names_and_colours_and_only_accepts_a_listed_name()
    {
        var (db, svc, owner, pid, tid) = await SeedAsync();
        using var _ = db;
        var field = (await svc.CreateAsync(owner.Id, pid,
            new("Vendor", "Label", ["Datacom", "Sinar Jaya"], ["#579BFC", "#a25ddc"]), default)).Data!;
        Assert.Equal(["Datacom", "Sinar Jaya"], field.Options);
        Assert.Equal(["#579bfc", "#a25ddc"], field.OptionColors);
        Assert.Equal("Sinar Jaya", (await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "Sinar Jaya", default)).Data!.Value);
        Assert.Equal("invalid_value", (await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "Other", default)).Error);
        var listed = Assert.Single((await svc.ListAsync(owner.Id, pid, default)).Data!);
        Assert.Equal(["#579bfc", "#a25ddc"], listed.OptionColors);
    }

    [Fact]
    public async Task Label_without_colours_gets_the_palette_and_bad_colours_are_refused()
    {
        var (db, svc, owner, pid, _) = await SeedAsync();
        using var _d = db;
        var plain = (await svc.CreateAsync(owner.Id, pid, new("Plain", "Label", ["A", "B"]), default)).Data!;
        Assert.Equal([ProjectFieldOptions.Palette[0], ProjectFieldOptions.Palette[1]], plain.OptionColors);
        Assert.Equal("invalid_options", (await svc.CreateAsync(owner.Id, pid, new("Bad", "Label", ["A"], ["red"]), default)).Error);
        Assert.Equal("invalid_options", (await svc.CreateAsync(owner.Id, pid, new("Dup", "Label", ["A", "a"]), default)).Error);
        Assert.Equal("invalid_options", (await svc.CreateAsync(owner.Id, pid, new("None", "Label", []), default)).Error);
        Assert.Null((await svc.CreateAsync(owner.Id, pid, new("Dd", "Dropdown", ["x"]), default)).Data!.OptionColors);
    }

    [Fact]
    public async Task Label_options_can_be_recoloured_but_not_dropped_while_in_use()
    {
        var (db, svc, owner, pid, tid) = await SeedAsync();
        using var _ = db;
        var field = (await svc.CreateAsync(owner.Id, pid, new("Vendor", "Label", ["A", "B"], ["#579bfc", "#a25ddc"]), default)).Data!;
        await svc.SetTaskValueAsync(owner.Id, pid, tid, field.Id, "A", default);
        var recoloured = (await svc.UpdateAsync(owner.Id, pid, field.Id, new(null, null, null, ["#e2445c", "#a25ddc"]), default)).Data!;
        Assert.Equal(["A", "B"], recoloured.Options);
        Assert.Equal(["#e2445c", "#a25ddc"], recoloured.OptionColors);
        Assert.Equal("option_in_use", (await svc.UpdateAsync(owner.Id, pid, field.Id, new(null, ["B", "C"], null), default)).Error);
        var edited = (await svc.UpdateAsync(owner.Id, pid, field.Id, new(null, ["A", "C"], null, ["#e2445c", "#00c875"]), default)).Data!;
        Assert.Equal(["A", "C"], edited.Options);
    }

    [Fact]
    public async Task A_dropdown_stored_before_Label_existed_still_reads_and_validates()
    {
        var (db, svc, owner, pid, tid) = await SeedAsync();
        using var _ = db;
        var ctx = db.Verify();
        var legacy = new ProjectField { Id = Guid.NewGuid(), ProjectId = pid, Name = "Old", Type = "Dropdown", OptionsJson = "[\"Low\",\"High\"]", CreatedAt = DateTime.UtcNow };
        ctx.Set<ProjectField>().Add(legacy);
        await ctx.SaveChangesAsync();
        var listed = (await svc.ListAsync(owner.Id, pid, default)).Data!.Single(f => f.Name == "Old");
        Assert.Equal(["Low", "High"], listed.Options);
        Assert.Null(listed.OptionColors);
        Assert.Equal("High", (await svc.SetTaskValueAsync(owner.Id, pid, tid, legacy.Id, "High", default)).Data!.Value);
    }
}

public class ProjectDuplicateB1Tests
{
    private sealed class World(TestDb db, ProjectService svc, User owner, User member, User viewer, ProjectDto project, ProjectTaskDto parent, List<ProjectTaskDto> kids) : IDisposable
    {
        public TestDb Db { get; } = db; public ProjectService Svc { get; } = svc; public User Owner { get; } = owner;
        public User Member { get; } = member; public User Viewer { get; } = viewer; public ProjectDto Project { get; } = project;
        public ProjectTaskDto Parent { get; } = parent; public List<ProjectTaskDto> Kids { get; } = kids;
        public void Dispose() => Db.Dispose();
    }

    private static async Task<World> SeedAsync()
    {
        var db = new TestDb();
        var owner = db.AddUser("DUP_OWNER"); var member = db.AddUser("DUP_MEMBER"); var viewer = db.AddUser("DUP_VIEW");
        var svc = new ProjectService(db.Verify());
        var project = (await svc.CreateProjectAsync(owner.Id, new CreateProjectRequest("Dup", null, 2026, owner.Id, null, null, null, null), default)).Project!;
        await svc.AddMemberAsync(owner.Id, project.Id, new AddProjectMemberRequest(member.Id, "member"), default);
        await svc.AddMemberAsync(owner.Id, project.Id, new AddProjectMemberRequest(viewer.Id, "viewer"), default);
        var parent = (await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, null, "Migrate data", "Notes\n\n[EVIDENCE_DATA]{\"x\":1}[/EVIDENCE_DATA]", "doing", "high", null, new DateTime(2026, 12, 20), null, null, null), default)).Task!;
        await svc.AssignUserAsync(owner.Id, parent.Id, member.Id, null, default);
        var kids = new List<ProjectTaskDto>();
        foreach (var n in new[] { "Export", "Clean" })
            kids.Add((await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(project.Id, parent.Id, n, null, "todo", null, null, null, null, null, null), default)).Task!);
        await svc.MoveTaskAsync(owner.Id, kids[0].Id, new TaskMoveRequest("done", 0), default);
        return new World(db, svc, owner, member, viewer, project, parent, kids);
    }

    private static Task<BulkTaskResultDto> Duplicate(World w, User actor, params Guid[] ids) =>
        w.Svc.BulkUpdateTasksAsync(actor.Id, w.Project.Id, new BulkTaskRequest(ids, "duplicate", null), default);

    [Fact]
    public async Task Duplicate_copies_fields_owners_and_subtasks_and_leaves_the_original_alone()
    {
        using var w = await SeedAsync();
        var ctx = w.Db.Verify();
        var field = new ProjectField { Id = Guid.NewGuid(), ProjectId = w.Project.Id, Name = "Cost", Type = "Number", CreatedAt = DateTime.UtcNow };
        ctx.Set<ProjectField>().Add(field);
        ctx.ProjectTaskFieldValues.Add(new ProjectTaskFieldValue { Id = Guid.NewGuid(), ProjectTaskId = w.Parent.Id, ProjectFieldId = field.Id, Value = "42" });
        await ctx.SaveChangesAsync();

        var res = await Duplicate(w, w.Member, w.Parent.Id);

        Assert.True(res.Success);
        Assert.Equal(1, res.Updated);
        var all = w.Db.Verify().ProjectTasks.AsNoTracking().Where(t => t.ProjectId == w.Project.Id).ToList();
        var copy = Assert.Single(all, t => t.Title == "Migrate data (copy)");
        Assert.Equal(("todo", "high", w.Parent.GroupId), (copy.Status, copy.Priority, copy.GroupId));
        Assert.Equal(new DateTime(2026, 12, 20), copy.DueDate!.Value.Date);
        Assert.Equal("Notes", copy.Description);
        Assert.Equal(w.Member.Id, Assert.Single(w.Db.Verify().ProjectTaskAssignees.Where(a => a.TaskId == copy.Id)).UserId);
        Assert.Equal("42", Assert.Single(w.Db.Verify().ProjectTaskFieldValues.Where(v => v.ProjectTaskId == copy.Id)).Value);
        var copies = all.Where(t => t.ParentTaskId == copy.Id).OrderBy(t => t.SortOrder).ToList();
        Assert.Equal(["Export", "Clean"], copies.Select(c => c.Title));
        Assert.All(copies, c => Assert.Equal("todo", c.Status));
        var original = all.Single(t => t.Id == w.Parent.Id);
        Assert.Equal(("doing", "Migrate data"), (original.Status, original.Title));
        Assert.Equal(2, all.Count(t => t.ParentTaskId == w.Parent.Id));
        Assert.Equal(6, all.Count);
    }

    [Fact]
    public async Task A_subtask_selected_with_its_parent_is_not_copied_twice_and_one_alone_stays_under_its_parent()
    {
        using var w = await SeedAsync();
        var both = await Duplicate(w, w.Owner, w.Parent.Id, w.Kids[0].Id);
        Assert.Equal(1, both.Updated);
        Assert.Contains(both.Skipped, s => s.Id == w.Kids[0].Id && s.Reason == "copied_with_parent");
        Assert.Equal(6, w.Db.Verify().ProjectTasks.Count(t => t.ProjectId == w.Project.Id));

        var alone = await Duplicate(w, w.Owner, w.Kids[1].Id);
        Assert.Equal(1, alone.Updated);
        var copy = w.Db.Verify().ProjectTasks.Single(t => t.ParentTaskId == w.Parent.Id && t.Title == "Clean" && t.Id != w.Kids[1].Id);
        Assert.Equal("todo", copy.Status);
        Assert.True(copy.SortOrder > w.Kids[1].SortOrder);
    }

    [Fact]
    public async Task Viewer_and_unknown_tasks_are_refused_and_nothing_is_copied()
    {
        using var w = await SeedAsync();
        var before = w.Db.Verify().ProjectTasks.Count();
        Assert.Equal("forbidden", (await Duplicate(w, w.Viewer, w.Parent.Id)).Error);
        Assert.Equal("invalid_tasks", (await Duplicate(w, w.Owner, Guid.NewGuid())).Error);
        Assert.Equal(before, w.Db.Verify().ProjectTasks.Count());
    }

    [Fact]
    public async Task Duplicate_route_gives_Viewer_403_member_200_and_tells_other_clients()
    {
        using var w = await SeedAsync();
        var realtime = new HubWorld.Realtime();
        var (app, http) = await HostAsync(w.Db, realtime);
        await using var _ = app;
        using var __ = http;
        async Task<HttpStatusCode> Post(string nik)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{w.Project.Id}/tasks/bulk")
                { Content = JsonContent.Create(new BulkTaskRequest([w.Parent.Id], "duplicate", null)) };
            req.Headers.Add("X-Test-Nik", nik);
            return (await http.SendAsync(req)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.Forbidden, await Post("DUP_VIEW"));
        Assert.Equal(HttpStatusCode.OK, await Post("DUP_MEMBER"));
        Assert.Contains(w.Db.Verify().ProjectTasks, t => t.Title == "Migrate data (copy)");
        Assert.Contains(w.Db.Verify().AuditLogs, a => a.Action == "projects.task.bulk.duplicate");
    }

    private static async Task<(WebApplication App, HttpClient Client)> HostAsync(TestDb t, IRealtime realtime)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var s = b.Services;
        s.AddScoped(_ => new IPopDbContext(t.Options));
        s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        s.AddAuthorization();
        s.AddSingleton<IPermissionEvaluator, AllowAll>();
        s.AddSingleton(realtime);
        s.AddSingleton<INotificationGatewayService, HubWorld.Gateway>();
        s.AddSingleton<IChatNotifier>(_ => throw new NotSupportedException("not used"));
        s.AddScoped<ITaskFileService>(_ => throw new NotSupportedException("not used"));
        s.AddScoped<IProjectService, ProjectService>();
        s.AddScoped<IProjectFieldService, ProjectFieldService>();
        s.AddScoped<IProjectStatusService, ProjectStatusService>();
        s.AddScoped<IProjectStatusSetService, ProjectStatusSetService>();
        s.AddScoped<IPortfolioService, PortfolioService>();
        s.AddScoped<IMyWorkService, MyWorkService>();
        s.AddScoped<IProjectFormService, ProjectFormService>();
        s.AddScoped<IProjectCloseService, ProjectCloseService>();
        s.AddScoped<IProjectAutomationService, ProjectAutomationService>();
        s.AddScoped<IProjectOverviewService, ProjectOverviewService>();
        s.AddScoped<IGanttService, GanttService>();
        s.AddScoped<IMilestoneService, MilestoneService>();
        s.AddScoped<IProjectTemplateService, ProjectTemplateService>();
        s.AddScoped<IProjectTimeService, ProjectTimeService>();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProjects();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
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
