using System.Data.Common;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPop.Tests;

/// D4: moving or saving a task must not read the project's other tasks, and the progress and marks stay right.
public class ProjectMoveCostTests
{
    private sealed class RowMeter : DbCommandInterceptor
    {
        public int Rows;
        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData data, InterceptionResult result)
        { Rows += data.ReadCount; return result; }
    }

    private static async Task<(TestDb T, Guid Owner, Guid Project, ProjectTaskDto Task)> World()
    {
        var t = new TestDb();
        var owner = t.AddUser("MC_O").Id;
        var p = (await new ProjectService(t.Verify()).CreateProjectAsync(owner,
            new CreateProjectRequest("Cost", null, 2026, owner, null, null, null, null), default)).Project!.Id;
        var task = (await new ProjectService(t.Verify()).CreateTaskAsync(owner,
            new CreateTaskRequest(p, null, "moved", null, "todo", null, null, null, null, null, null), default)).Task!;
        return (t, owner, p, task);
    }

    [Fact]
    public async Task Move_reads_a_handful_of_rows_however_many_tasks_the_project_has()
    {
        var (t, owner, p, task) = await World();
        using var _ = t;
        var group = t.Db.ProjectTasks.AsNoTracking().Single(x => x.Id == task.Id).GroupId;
        var now = DateTime.UtcNow;
        for (var i = 0; i < 200; i++)
            t.Db.ProjectTasks.Add(new ProjectTask { Id = Guid.NewGuid(), ProjectId = p, GroupId = group, Title = "T" + i, Status = "todo", Priority = "medium", CreatedById = owner, CreatedAt = now, UpdatedAt = now });
        await t.Db.SaveChangesAsync();
        var meter = new RowMeter();
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(meter).Options);

        var moved = await new ProjectService(db).MoveTaskAsync(owner, task.Id, new TaskMoveRequest("done", null), default);

        Assert.True(moved.Success);
        Assert.InRange(meter.Rows, 1, 40);
    }

    [Fact]
    public async Task Progress_counts_live_top_level_tasks_and_moves_UpdatedAt()
    {
        var (t, owner, p, task) = await World();
        using var _ = t;
        async Task<ProjectTaskDto> Add(string title, Guid? parent = null) => (await new ProjectService(t.Verify()).CreateTaskAsync(owner,
            new CreateTaskRequest(p, parent, title, null, "todo", null, null, null, null, null, null), default)).Task!;
        await Add("open"); await Add("sub", task.Id);
        var gone = await Add("gone");
        await new ProjectService(t.Verify()).DeleteTaskAsync(owner, gone.Id, default);
        var before = t.Verify().Projects.Single(x => x.Id == p).UpdatedAt;
        await Task.Delay(20);

        await new ProjectService(t.Verify()).MoveTaskAsync(owner, task.Id, new TaskMoveRequest("done", null), default);

        var project = t.Verify().Projects.Single(x => x.Id == p);
        Assert.Equal(50, project.Progress);   // "moved" of "moved" + "open"
        Assert.True(project.UpdatedAt > before);
        Assert.Equal(0, await new ProjectService(t.Verify()).RecalculateProgressAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task The_answer_of_a_save_counts_live_comments_and_pending_reminders()
    {
        var (t, owner, _, task) = await World();
        using var __ = t;
        var now = DateTime.UtcNow;
        t.Db.ProjectTaskComments.AddRange(
            new ProjectTaskComment { Id = Guid.NewGuid(), TaskId = task.Id, AuthorId = owner, Content = "a", CreatedAt = now },
            new ProjectTaskComment { Id = Guid.NewGuid(), TaskId = task.Id, AuthorId = owner, Content = "b", CreatedAt = now, IsDeleted = true });
        t.Db.ProjectTaskReminders.Add(new ProjectTaskReminder { Id = Guid.NewGuid(), TaskId = task.Id, OffsetHours = 24, CreatedAt = now });
        await t.Db.SaveChangesAsync();

        var saved = (await new ProjectService(t.Verify()).MoveTaskAsync(owner, task.Id, new TaskMoveRequest("doing", null), default)).Task!;

        Assert.Equal((1, 0, true), (saved.CommentCount, saved.AttachmentCount, saved.HasReminder));
    }
}
