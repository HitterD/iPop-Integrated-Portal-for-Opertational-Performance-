using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Projects;

/// A task due today that nobody was reminded of gets one quiet line in the list (no pop-up), waiting in Needs action like a
/// reminder (owner decision 2026-12-23). Runs with every ProjectAutomationWorker tick from 08:00, so a task that gets its date
/// or its person during the day is told too; the key makes it once per task, person and day.
internal static class ProjectDueToday
{
    /// <param name="localNow">Due dates are plain dates (stored at midnight UTC), so "today" is the local calendar day.</param>
    internal static async Task SendAsync(IPopDbContext db, INotificationGatewayService gateway, INotificationNeeds? needs, DateTime localNow, ILogger log, CancellationToken ct)
    {
        var today = DateTime.SpecifyKind(localNow.Date, DateTimeKind.Utc);
        var next = today.AddDays(1);
        var tasks = await db.ProjectTasks.AsNoTracking()
            .Where(t => t.Status != "done" && !t.IsTemplate && t.DueDate >= today && t.DueDate < next && !db.ProjectTaskReminders.Any(r => r.TaskId == t.Id)
                && t.Project.IsActive && t.Project.Status != "completed" && t.Project.Status != "cancelled")
            .Select(t => new
            {
                t.Id, t.ProjectId, t.Title, ProjectName = t.Project.Name, DueDate = t.DueDate!.Value,
                People = t.Assignees.Where(a => a.User.IsActive && db.ProjectMembers.Any(m => m.ProjectId == t.ProjectId && m.UserId == a.UserId)).Select(a => a.UserId).ToList()
            }).ToListAsync(ct);
        foreach (var some in tasks.Where(t => t.People.Count > 0).Chunk(200))
        {
            // Told already, today or by yesterday's "Due tomorrow" (that one still waits in Needs action).
            string[] Keys(Guid task, Guid user) => [ProjectNotifications.StoredKey(ProjectNotifications.DueTodayKey(task, user, today)),
                ProjectNotifications.StoredKey(ProjectNotifications.DueTomorrowKey(task, user, today))];
            var keys = some.SelectMany(t => t.People.SelectMany(u => Keys(t.Id, u))).ToList();
            var told = (await db.NotificationRequests.AsNoTracking().Where(r => r.Client.ClientId == ProjectNotifications.Client && keys.Contains(r.IdempotencyKey)).Select(r => r.IdempotencyKey).ToListAsync(ct)).ToHashSet();
            foreach (var t in some)
            {
                var people = t.People.Where(u => !Keys(t.Id, u).Any(told.Contains)).ToList();
                if (people.Count == 0) continue;
                try
                {
                    foreach (var uid in people)
                        await ProjectNotifications.PublishAsync(db, gateway, t.ProjectId, uid, "project.task_due_today", $"Due today: {t.Title}",
                            $"\"{t.Title}\" in {t.ProjectName} is due today.", ProjectNotifications.DueTodayKey(t.Id, uid, today),
                            $"/projects/{t.ProjectId}?task={t.Id}", ct, meta: new NotificationMeta(Needs: NotificationNeed.Task, Silent: true));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    TargetNotifications.ForgetUnsaved(db);   // must not break the next task
                    log.LogWarning(ex, "Due today notice for task {TaskId} failed", t.Id);
                }
                await ProjectNeeds.RecheckAsync(db, needs, t.Id, t.DueDate, people, log);
            }
        }
    }
}
