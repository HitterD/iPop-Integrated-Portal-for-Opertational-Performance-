using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Projects;

/// Needs action of a project task (notification contract section 4). A due reminder waits until the task is done, due later
/// or no longer that person's; a mention until the task is opened or replied to. Nothing here for a removed member or a
/// deleted project (their notifications are deleted) or a deleted task ("Task deleted" does not count as waiting).
public static class ProjectNeeds
{
    /// <param name="Over">Tasks that are done or due later: nobody has to act on the reminder any more.</param>
    /// <param name="Left">People taken off a task.</param>
    internal sealed record Settled(List<Guid> Over, List<(Guid Task, Guid User)> Left);

    /// What the unsaved changes settle. Call right before the save: it compares with the values that were loaded.
    internal static Settled Before(IPopDbContext db)
    {
        var over = db.ChangeTracker.Entries<ProjectTask>().Where(e => e.State == EntityState.Modified)
            .Where(e => (e.Entity.Status == "done" && e.Property(t => t.Status).OriginalValue != "done")
                || (e.Property(t => t.DueDate).OriginalValue is { } old && (e.Entity.DueDate is not { } due || due > old)))
            .Select(e => e.Entity.Id).ToList();
        var left = db.ChangeTracker.Entries<ProjectTaskAssignee>().Where(e => e.State == EntityState.Deleted)
            .Select(e => (e.Entity.TaskId, e.Entity.UserId)).ToList();
        return new(over, left);
    }

    /// Call once the change is committed. Never throws and ignores the request's token: what the person did is already saved.
    internal static Task ResolveAsync(IPopDbContext db, INotificationNeeds? needs, Settled settled, ILogger? log)
    {
        if (needs is null || (settled.Over.Count == 0 && settled.Left.Count == 0)) return Task.CompletedTask;
        return NeedsHelper.QuietlyAsync(log, "task reminders", async () =>
        {
            var over = settled.Over.Select(Key).ToHashSet();
            var left = settled.Left.Select(l => (Key(l.Task), l.User)).ToHashSet();
            var keys = over.Concat(left.Select(l => l.Item1)).Distinct().ToList();
            var open = await db.NotificationDeliveries.AsNoTracking()
                .Where(d => d.TargetKey != null && keys.Contains(d.TargetKey) && d.Needs == NotificationNeed.Task && d.NeedsResolvedAt == null)
                .Select(d => new { Key = d.TargetKey!, d.UserId }).Distinct().ToListAsync(CancellationToken.None);
            foreach (var task in open.Where(o => over.Contains(o.Key) || left.Contains((o.Key, o.UserId))).GroupBy(o => o.Key))
                await needs.ResolveAsync(task.Select(o => o.UserId).ToList(), task.Key, NotificationNeed.Task, CancellationToken.None);
        });
    }

    /// For a reminder written at the same moment: the task was finished, postponed or given to someone else while it was sent.
    internal static Task RecheckAsync(IPopDbContext db, INotificationNeeds? needs, Guid taskId, DateTime due, IReadOnlyCollection<Guid> told, ILogger? log)
    {
        if (needs is null || told.Count == 0) return Task.CompletedTask;
        return NeedsHelper.QuietlyAsync(log, "task reminder", async () =>
        {
            var task = await db.ProjectTasks.AsNoTracking().Where(t => t.Id == taskId)
                .Select(t => new { t.Status, t.DueDate, Assignees = t.Assignees.Select(a => a.UserId).ToList() }).FirstOrDefaultAsync(CancellationToken.None);
            if (task is null) return;   // deleted
            var over = task.Status == "done" || task.DueDate is not { } now || now > due;
            var done = over ? told : told.Except(task.Assignees).ToList();
            if (done.Count > 0) await needs.ResolveAsync(done, Key(taskId), NotificationNeed.Task, CancellationToken.None);
        });
    }

    /// The person opened the task's comments or wrote one: mentions of them there are answered.
    public static Task MentionSeenAsync(INotificationNeeds? needs, Guid taskId, Guid userId, ILogger? log = null) =>
        needs is null ? Task.CompletedTask : NeedsHelper.QuietlyAsync(log, "task mention",
            () => needs.ResolveAsync([userId], Key(taskId), NotificationNeed.Reply, CancellationToken.None));

    private static string Key(Guid taskId) => NotificationTargetKey.For("task", taskId);
}
