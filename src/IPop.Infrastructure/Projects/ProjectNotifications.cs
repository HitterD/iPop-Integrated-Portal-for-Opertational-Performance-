using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// Project notifications follow their source: whoever leaves the project loses theirs, and a deleted comment reads
/// "Message deleted". Staged work is saved by the caller with TargetNotifications.SaveSkippingDeletedAsync.
public static class ProjectNotifications
{
    private const string Client = "projects";

    // The time tells a second round apart: added again after a removal must notify again.
    internal static string MemberKey(Guid projectId, Guid userId, DateTime joinedAt) => $"member-{projectId:N}-{userId:N}-{joinedAt.Ticks:x}";
    internal static string AssignKey(Guid taskId, Guid userId, DateTime assignedAt) => $"assign-{taskId:N}-{userId:N}-{assignedAt.Ticks:x}";
    internal static string CommentKey(Guid commentId) => $"comment-{commentId:N}";

    public static Task StageCommentDeletedAsync(IPopDbContext db, Guid commentId, CancellationToken ct) =>
        NotificationCleanup.StageMessageDeletedAsync(db, Client, CommentKey(commentId), ct);

    internal static Task StageMemberRemovedAsync(IPopDbContext db, Guid projectId, Guid userId, CancellationToken ct) =>
        TargetNotifications.StageRemoveForUserAsync(db, userId, "project.", $"/projects/{projectId}", ct);

    /// For a notification written at the same moment: the person was removed, or the comment deleted, while it was being made.
    internal static async Task RecheckAsync(IPopDbContext db, Guid projectId, Guid userId, CancellationToken ct, Guid? commentId = null)
    {
        try
        {
            var removed = !await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId, ct);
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
