using System.Net;
using Bunit;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme B2, the migration: it only adds the light checklist table and an index pair (up) and removes only that
/// table (down), so no existing project, task or subtask is touched by the deploy.
public class ProjectTaskChecklistItemsMigrationTests
{
    private static (IReadOnlyList<MigrationOperation> Up, IReadOnlyList<MigrationOperation> Down) Operations()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations, x => x.Key.EndsWith("_ProjectTaskChecklistItems"));
        var m = migrations.CreateMigration(entry.Value, db.Database.ProviderName!);
        return (m.UpOperations, m.DownOperations);
    }

    [Fact]
    public void Up_creates_only_the_table_with_a_cascade_to_the_task_and_the_TaskId_SortOrder_index()
    {
        var (up, _) = Operations();
        var table = Assert.Single(up.OfType<CreateTableOperation>());
        Assert.Equal("ProjectTaskChecklistItems", table.Name);
        Assert.Equal(["Id", "TaskId", "Text", "IsDone", "SortOrder", "CreatedAt", "CreatedById", "UpdatedAt"], table.Columns.Select(c => c.Name));
        Assert.Equal(300, table.Columns.Single(c => c.Name == "Text").MaxLength);
        Assert.True(table.Columns.Single(c => c.Name == "CreatedById").IsNullable);
        Assert.All(table.Columns.Where(c => c.Name != "CreatedById"), c => Assert.False(c.IsNullable));
        var toTask = Assert.Single(table.ForeignKeys, fk => fk.PrincipalTable == "ProjectTasks");
        Assert.Equal(ReferentialAction.Cascade, toTask.OnDelete);
        var toUser = Assert.Single(table.ForeignKeys, fk => fk.PrincipalTable == "Users");
        Assert.Equal(ReferentialAction.SetNull, toUser.OnDelete);
        var index = Assert.Single(up.OfType<CreateIndexOperation>(), i => i.Name == "IX_ProjectTaskChecklistItems_TaskId_SortOrder");
        Assert.Equal(["TaskId", "SortOrder"], index.Columns);
        Assert.Equal(1 + 2, up.Count);   // the table and its two indexes; no data operation, no existing table touched
    }

    [Fact]
    public void Down_drops_only_that_table()
    {
        var (_, down) = Operations();
        Assert.Equal("ProjectTaskChecklistItems", Assert.IsType<DropTableOperation>(Assert.Single(down)).Name);
    }
}

/// Follow-ups of the Table review (B1) that ship with B2: a duplicate does not repeat, and the column preference
/// is keyed by user id (the old NIK key is read once and copied).
public class ProjectB2FollowUpTests
{
    [Fact]
    public async Task A_duplicate_of_a_repeating_task_does_not_repeat_and_keeps_the_original_repeating()
    {
        using var w = new LightWorld();
        using (var db = w.Db.Verify())
        {
            var t = await db.ProjectTasks.SingleAsync(x => x.Id == w.TaskId);
            t.IsRecurring = true; t.RecurrenceRule = "FREQ=WEEKLY;INTERVAL=1";
            await db.SaveChangesAsync();
        }
        var res = await w.Fresh().BulkUpdateTasksAsync(w.Owner.Id, w.ProjectId, new BulkTaskRequest([w.TaskId], "duplicate", null), default);
        Assert.True(res.Success);
        var all = await w.Db.Verify().ProjectTasks.Where(t => t.ParentTaskId == null).ToListAsync();
        var copy = Assert.Single(all, t => t.Title == "Parent (copy)");
        Assert.False(copy.IsRecurring);
        Assert.Null(copy.RecurrenceRule);
        var original = all.Single(t => t.Id == w.TaskId);
        Assert.True(original.IsRecurring);
        Assert.Equal("FREQ=WEEKLY;INTERVAL=1", original.RecurrenceRule);
    }

    [Fact]
    public async Task A_duplicate_brings_the_light_checklist_unticked_and_leaves_the_original_alone()
    {
        using var w = new LightWorld();
        var items = await w.Add("Check barcode", "Share sheet");
        await w.Fresh().UpdateAsync(w.Owner.Id, w.TaskId, items[0].Id, new UpdateChecklistItemRequest(null, true), default);
        await w.Fresh().BulkUpdateTasksAsync(w.Owner.Id, w.ProjectId, new BulkTaskRequest([w.TaskId], "duplicate", null), default);
        var copyId = (await w.Db.Verify().ProjectTasks.SingleAsync(t => t.Title == "Parent (copy)")).Id;
        var copy = (await w.Fresh().ListAsync(w.Owner.Id, copyId, default))!;
        Assert.Equal(["Check barcode", "Share sheet"], copy.Select(i => i.Text));
        Assert.All(copy, i => Assert.False(i.IsDone));
        var orig = (await w.Fresh().ListAsync(w.Owner.Id, w.TaskId, default))!;
        Assert.Equal([true, false], orig.Select(i => i.IsDone));
        Assert.Empty(orig.Select(i => i.Id).Intersect(copy.Select(i => i.Id)));
    }

    // ───────── column preference key ─────────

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

    private const string Saved = "{\"v\":2,\"order\":[\"task\",\"priority\",\"status\"],\"hidden\":[],\"widths\":{}}";
    private static readonly Guid Project = Guid.NewGuid(), Group = Guid.NewGuid();

    private static IRenderedComponent<ProjectTableView> Render(BunitContext ctx, string? key, string? legacy)
    {
        var task = new ProjectTaskDto(Guid.NewGuid(), Project, null, "A", null, "todo", "high", null, null, null, null, 0, null, false, null, false, null,
            Guid.NewGuid(), "Owner", [], 0, 0, DateTime.UtcNow, DateTime.UtcNow, GroupId: Group);
        return ctx.Render<ProjectTableView>(p => p
            .Add(x => x.Tasks, [task]).Add(x => x.Groups, [new ProjectGroupDto(Group, Project, "Phase", "#34C759", 0, 1, 0, 0)])
            .Add(x => x.PrefKey, key).Add(x => x.LegacyPrefKey, legacy));
    }

    private static List<string> Head(IRenderedComponent<ProjectTableView> cut) => cut.FindAll(".pv2-head > .pv2-hc").Select(e => e.GetAttribute("data-col")!).ToList();

    [Fact]
    public void The_old_NIK_key_is_read_once_when_the_user_id_key_is_empty_and_copied_to_it()
    {
        using var ctx = NewContext();
        ctx.JSInterop.Setup<string?>("ipop.prefGet", "projects.cols.U1.P1").SetResult(null);
        ctx.JSInterop.Setup<string?>("ipop.prefGet", "projects.cols.NIK1.P1").SetResult(Saved);
        var cut = Render(ctx, "projects.cols.U1.P1", "projects.cols.NIK1.P1");
        Assert.Equal(["task", "priority", "status"], Head(cut).Take(3));   // the old choice is applied
        var writes = ctx.JSInterop.Invocations.Where(i => i.Identifier == "ipop.prefSet").ToList();
        var write = Assert.Single(writes);
        Assert.Equal(["projects.cols.U1.P1", Saved], write.Arguments.Select(a => a?.ToString()));
        Assert.DoesNotContain(writes, i => (string?)i.Arguments[0] == "projects.cols.NIK1.P1");   // the old key is never written
    }

    [Fact]
    public void A_value_under_the_user_id_key_wins_and_the_old_key_is_not_read()
    {
        using var ctx = NewContext();
        ctx.JSInterop.Setup<string?>("ipop.prefGet", "projects.cols.U1.P1").SetResult("{\"v\":2,\"order\":[\"task\",\"due\",\"status\"],\"hidden\":[],\"widths\":{}}");
        var cut = Render(ctx, "projects.cols.U1.P1", "projects.cols.NIK1.P1");
        Assert.Equal(["task", "due", "status"], Head(cut).Take(3));
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.prefGet" && (string?)i.Arguments[0] == "projects.cols.NIK1.P1");
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.prefSet");
    }

    [Fact]
    public void Without_a_user_id_nothing_is_read_or_written_under_a_shared_key()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, null, "projects.cols.NIK1.P1");
        Assert.Equal("task", Head(cut)[0]);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier is "ipop.prefGet" or "ipop.prefSet");
    }

    [Fact]
    public void The_page_builds_the_key_from_the_user_id_and_the_NIK_one_only_for_the_one_time_read()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        var page = File.ReadAllText(Path.Combine(dir!.FullName, "src/IPop.Web/Pages/Projects.razor"));
        Assert.Contains("PrefKey=\"@(currentUserId is { } colsUser ? $\"projects.cols.{colsUser}.{selectedProjectId}\" : null)\"", page);
        Assert.Contains("LegacyPrefKey=\"@(string.IsNullOrEmpty(currentUserNik) ? null : $\"projects.cols.{currentUserNik}.{selectedProjectId}\")\"", page);
        Assert.DoesNotContain("PrefKey=\"@($\"projects.cols.{currentUserNik}", page);
    }
}
