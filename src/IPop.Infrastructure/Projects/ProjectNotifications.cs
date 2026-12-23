using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// Project notifications follow their source: whoever leaves the project loses theirs (everyone, when it is deleted), and a
/// deleted comment reads "Message deleted", a deleted task "Task deleted" (CleanDeletedTasksAsync). Staged work is saved by the caller with TargetNotifications.SaveSkippingDeletedAsync.
public static class ProjectNotifications
{
    internal const string Client = "projects";

    // The time tells a second round apart: added again after a removal must notify again.
    internal static string MemberKey(Guid projectId, Guid userId, DateTime joinedAt) => $"member-{projectId:N}-{userId:N}-{joinedAt.Ticks:x}";
    internal static string AssignKey(Guid taskId, Guid userId, DateTime assignedAt) => $"assign-{taskId:N}-{userId:N}-{assignedAt.Ticks:x}";
    internal static string UnassignKey(Guid taskId, Guid userId, DateTime at) => $"unassign-{taskId:N}-{userId:N}-{at.Ticks:x}";
    internal static string StuckKey(Guid taskId, Guid userId, DateTime at) => $"stuck-{taskId:N}-{userId:N}-{at.Ticks:x}";
    internal static string RequestUpdateKey(Guid taskId, Guid userId, DateTime at) => $"request-update-{taskId:N}-{userId:N}-{at.Ticks:x}";
    // These happen once per source, so a retry does not send them twice.
    internal static string RequestKey(Guid taskId, Guid userId) => $"request-{taskId:N}-{userId:N}";
    internal static string DueTomorrowKey(Guid taskId, Guid userId, DateTime dueDay) => $"due-tomorrow-{taskId:N}-{userId:N}-{dueDay:yyyyMMdd}";
    internal static string DueTodayKey(Guid taskId, Guid userId, DateTime dueDay) => $"due-today-{taskId:N}-{userId:N}-{dueDay:yyyyMMdd}";
    internal static string ReminderKey(Guid reminderId, Guid userId) => $"reminder-{reminderId:N}-{userId:N}";
    internal static string TimerKey(Guid entryId) => $"timer-{entryId:N}";
    internal static string CommentKey(Guid commentId) => $"comment-{commentId:N}";

    /// How the gateway stores a key of this module.
    internal static string StoredKey(string key) => $"{Client}-{key}";

    public static Task StageCommentDeletedAsync(IPopDbContext db, Guid commentId, CancellationToken ct) =>
        NotificationCleanup.StageMessageDeletedAsync(db, Client, CommentKey(commentId), ct);

    internal static Task StageMemberRemovedAsync(IPopDbContext db, Guid projectId, Guid userId, CancellationToken ct) =>
        TargetNotifications.StageRemoveForUserAsync(db, userId, "project.", $"/projects/{projectId}", ct);

    /// The project was deleted: nobody can open it or its chat room any more.
    internal static async Task StageProjectDeletedAsync(IPopDbContext db, Guid projectId, Guid? roomId, CancellationToken ct)
    {
        // Admins too: one may have been told about a request without being in the project.
        var members = db.ProjectMembers.Where(m => m.ProjectId == projectId).Select(m => m.UserId);
        var admins = db.UserRoles.Where(r => r.Role.Name == "Admin").Select(r => r.UserId);
        foreach (var user in await members.Union(admins).ToListAsync(ct))
            await StageMemberRemovedAsync(db, projectId, user, ct);
        if (roomId is not { } room) return;
        // The room can also hold people who are not in the project.
        foreach (var user in await db.ChatRoomMembers.Where(m => m.RoomId == room && m.LeftAt == null).Select(m => m.UserId).Distinct().ToListAsync(ct))
            await ChatNotificationCleanup.StageRoomLeftAsync(db, room, user, ct);
    }

    /// How long after a delete the notifications change: the Undo button is gone by then. The API still restores for 24 hours;
    /// a task restored that late keeps "Task deleted" in its old notifications, their text is gone.
    internal static readonly TimeSpan UndoGrace = TimeSpan.FromMinutes(2);

    /// Notifications about tasks deleted longer ago than UndoGrace read "Task deleted" and no longer name the task. Runs every
    /// minute (ProjectAutomationWorker) and looks at every task still in the bin, so a notification written late is caught too.
    internal static async Task<int> CleanDeletedTasksAsync(IPopDbContext db, DateTime utcNow, CancellationToken ct)
    {
        var before = utcNow - UndoGrace;
        var tasks = await db.ProjectTasks.IgnoreQueryFilters().Where(t => t.DeletedAt != null && t.DeletedAt <= before)
            .Select(t => new { t.Id, t.ProjectId }).ToListAsync(ct);
        var changed = 0;
        foreach (var some in tasks.Chunk(500))
        {
            var ids = some.Select(t => t.Id).ToList();
            var links = some.Select(t => $"/projects/{t.ProjectId}?task={t.Id}").ToList();
            // The timer notice links to the project, not to the task.
            var timers = (await db.TaskTimeEntries.IgnoreQueryFilters().Where(e => e.AutoStopped && ids.Contains(e.TaskId)).Select(e => e.Id).ToListAsync(ct))
                .Select(e => StoredKey(TimerKey(e))).ToList();
            var rows = await db.NotificationRequests.Include(r => r.Deliveries)
                .Where(r => r.Client.ClientId == Client && r.Body != NotificationCleanup.TaskDeletedText
                    && (links.Contains(r.TargetUrl!) || timers.Contains(r.IdempotencyKey))).ToListAsync(ct);
            if (rows.Count == 0) continue;
            NotificationCleanup.StageDeletedText(rows, NotificationCleanup.TaskDeletedText);
            foreach (var r in rows)
            {
                r.Title = TitleWithoutTask(r.Title);
                if (r.CreatedAt > DateTime.UtcNow - NotificationCleanup.ToastLife)
                    NotificationCleanup.StageClose(db, r.Deliveries.Select(d => d.UserId).ToList(), $"notif:{r.Id:N}", r.Id);
            }
            await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
            changed += rows.Count;
        }
        return changed;
    }

    /// "Stuck: Fix pump" -> "Stuck", "Sari mentioned you in Fix pump" -> "Sari mentioned you in a task".
    internal static string TitleWithoutTask(string title)
    {
        if (title.IndexOf(MentionedIn, StringComparison.Ordinal) is > 0 and var at) return title[..(at + MentionedIn.Length)] + "a task";
        return title.IndexOf(": ", StringComparison.Ordinal) is > 0 and var colon ? title[..colon] : title;
    }

    internal const string MentionedIn = " mentioned you in ";

    /// asAdmin: an application Admin, who may open a project without being in it.
    internal static Task<bool> CanOpenAsync(IPopDbContext db, Guid projectId, Guid userId, CancellationToken ct, bool asAdmin = false) => asAdmin
        ? db.UserRoles.AnyAsync(r => r.UserId == userId && r.Role.Name == "Admin" && db.Projects.Any(p => p.Id == projectId && p.IsActive), ct)
        : db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId && m.Project.IsActive, ct);

    private const int MaxTitle = 200;   // NotificationRequest.Title

    /// A task title may be 300 characters; PostgreSQL refuses a notification title that does not fit.
    internal static string Fit(string title)
    {
        if (title.Length <= MaxTitle) return title;
        var end = MaxTitle - 1;
        if (char.IsHighSurrogate(title[end - 1])) end--;   // never half an emoji
        return title[..end] + "…";
    }

    /// Tells one person in the project something. Nothing is sent to someone who cannot open the project, and what was
    /// written while they lost access is taken back.
    internal static async Task PublishAsync(IPopDbContext db, INotificationGatewayService gateway, Guid projectId, Guid userId, string eventType,
        string title, string message, string key, string targetUrl, CancellationToken ct, Guid? actorId = null, string priority = "normal", bool asAdmin = false,
        NotificationMeta? meta = null)
    {
        if (!await CanOpenAsync(db, projectId, userId, ct, asAdmin)) return;
        title = Fit(title);
        var target = new NotificationTarget(UserId: userId);
        if (meta is null) await gateway.PublishInternalAsync(Client, eventType, title, message, target, actorId, key, priority, targetUrl, ct);
        else await gateway.PublishInternalAsync(Client, eventType, title, message, target, meta, actorId, key, priority, targetUrl, ct);
        await RecheckAsync(db, projectId, userId, ct, asAdmin: asAdmin);
    }

    /// For a notification written at the same moment: the person was removed, or the project or comment deleted, while it was being made.
    internal static async Task RecheckAsync(IPopDbContext db, Guid projectId, Guid userId, CancellationToken ct, Guid? commentId = null, bool asAdmin = false)
    {
        try
        {
            var removed = !await CanOpenAsync(db, projectId, userId, ct, asAdmin);
            var deleted = commentId is { } c && await db.ProjectTaskComments.AnyAsync(x => x.Id == c && x.IsDeleted, ct);
            if (!removed && !deleted) return;
            if (deleted) await StageCommentDeletedAsync(db, commentId!.Value, ct);
            if (removed) await StageMemberRemovedAsync(db, projectId, userId, ct);
            await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        }
        catch
        {
            TargetNotifications.ForgetUnsaved(db);   // must not break the caller's next save
            throw;
        }
    }
}
