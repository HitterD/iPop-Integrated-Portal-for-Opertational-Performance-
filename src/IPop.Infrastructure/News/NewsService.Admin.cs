using IPop.Application.Notifications;
using IPop.Application.News;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.News;

// Delete, acknowledgement report/reminders and the audit trail (split out of NewsService.cs).
public sealed partial class NewsService
{
    // ──────────────────────────────────────────────────────────────────────
    // Delete (author of the post, or HR/Admin; audited in the global trail since the rows go away)
    // ──────────────────────────────────────────────────────────────────────

    public async Task<NewsResultDto> DeleteAsync(Guid actorId, Guid newsId, CancellationToken ct)
    {
        var post = await db.NewsPosts.FirstOrDefaultAsync(x => x.Id == newsId, ct);
        if (post is null) return new NewsResultDto(false, null, "not_found");
        if (post.AuthorId != actorId && !await CanManageAsync(actorId, ct)) return new NewsResultDto(false, null, "forbidden");
        var now = DateTime.UtcNow;
        var attachmentIds = await db.NewsAttachments.Where(a => a.NewsPostId == newsId).Select(a => a.AttachmentId).ToListAsync(ct);
        await db.Attachments.Where(a => attachmentIds.Contains(a.Id) && a.DeletedAt == null
                && !db.NewsComposerDraftAttachments.Any(r => r.AttachmentId == a.Id && r.Draft.State != "discarded" && r.Draft.State != "promoted")
                && !db.NewsComposerMedia.Any(m => m.AttachmentId == a.Id && m.DeletedAt == null))
            .ForEachAsync(a => a.DeletedAt = now, ct);
        // Acknowledgements cascade away with the post: keep who confirmed a memo, and when, in the audit entry.
        var acks = await db.NewsAcknowledgements.AsNoTracking().Where(a => a.NewsPostId == newsId)
            .Select(a => new { nik = a.User.Nik, name = a.User.Name, at = a.AcknowledgedAt }).ToListAsync(ct);
        db.NewsPosts.Remove(post);
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(), Action = "news.delete", Entity = "NewsPost", EntityId = newsId.ToString(),
            DetailJson = System.Text.Json.JsonSerializer.Serialize(new { actor = actorId, title = post.Title, type = post.Type, status = post.Status,
                publishedAt = post.PublishedAt, acknowledgements = acks }),
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        await ResolveAckAsync(newsId, StillAsked(newsId));
        await BroadcastChangedAsync(ct);
        return new NewsResultDto(true, null, null);
    }

    // ──────────────────────────────────────────────────────────────────────
    // Acknowledgement report (HR/Admin)
    // ──────────────────────────────────────────────────────────────────────

    public async Task<NewsAckReportDto?> GetAckReportAsync(Guid actorId, Guid newsId, CancellationToken ct)
    {
        if (!await CanManageAsync(actorId, ct)) return null;
        var post = await db.NewsPosts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == newsId, ct);
        if (post is null || !post.RequiresAcknowledgement) return null;

        var targeted = await GetTargetedUserIdsAsync(newsId, ct);
        var acks = await db.NewsAcknowledgements.AsNoTracking().Where(a => a.NewsPostId == newsId)
            .ToDictionaryAsync(a => a.UserId, a => a.AcknowledgedAt, ct);
        // Readers who acknowledged but later left the audience still count toward the record.
        var ids = targeted.Union(acks.Keys).ToList();
        var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Nik, u.Name, Dept = u.Department != null ? u.Department.Name : null })
            .ToListAsync(ct);
        // HR managers run this report too; NIKs go to the Admin role only (office rule), position to nobody.
        var showNik = await Search.PeopleViewer.CanSeeNikAsync(db, actorId, ct);
        var entries = users
            .Select(u => new NewsAckEntryDto(u.Id, Search.PeopleViewer.Nik(showNik, u.Nik), u.Name, u.Dept, null, acks.TryGetValue(u.Id, out var at) ? at : null))
            .OrderBy(e => e.AcknowledgedAt is null ? 0 : 1).ThenBy(e => e.Name)
            .ToList();
        return new NewsAckReportDto(targeted.Count, targeted.Count(acks.ContainsKey), entries);
    }

    public async Task<NewsResultDto> RemindAckAsync(Guid actorId, Guid newsId, CancellationToken ct)
    {
        if (!await CanManageAsync(actorId, ct))
            return new NewsResultDto(false, null, "forbidden");

        var post = await db.NewsPosts.FirstOrDefaultAsync(x => x.Id == newsId, ct);
        if (post is null) return new NewsResultDto(false, null, "not_found");
        if (post.Status != "published" || !post.RequiresAcknowledgement)
            return new NewsResultDto(false, null, "invalid_state");

        if (notificationGateway is not null)
        {
            try
            {
                // Only readers who have not acknowledged yet get the reminder.
                var acked = await db.NewsAcknowledgements.AsNoTracking()
                    .Where(a => a.NewsPostId == post.Id).Select(a => a.UserId).ToListAsync(ct);
                var pending = (await GetTargetedUserIdsAsync(post.Id, ct)).Except(acked).ToList();
                if (pending.Count > 0)
                await notificationGateway.PublishInternalAsync(
                    clientSlug: "news",
                    eventType: "memo.reminder",
                    title: $"[Required Reading Reminder] {post.Title}",
                    message: post.AckDueAt is { } due
                        ? $"Please read and acknowledge this memo by {due:dd MMM yyyy}."
                        : "Please read this memo and acknowledge it as soon as possible.",
                    target: new NotificationTarget(UserIds: pending),
                    priority: "high",
                    targetUrl: $"/news?post={post.Id}",
                    ct: ct);
            }
            catch
            {
                // Non-blocking notification delivery
            }
        }

        db.NewsAudits.Add(new NewsAudit { Id = Guid.NewGuid(), NewsPostId = post.Id, ActorId = actorId, Action = "reminded_ack", CreatedAt = DateTime.UtcNow });
        AuditLog(post.Id, "news.remind_ack", actorId, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);

        return new NewsResultDto(true, await MapDetailAsync(post.Id, actorId, ct), null);
    }

    public async Task<IReadOnlyList<NewsAuditDto>> GetAuditsAsync(Guid newsId, Guid viewerId, CancellationToken ct)
    {
        // Only HR/Admin may view audits. Reader-only access is not granted.
        if (!await CanManageAsync(viewerId, ct)) return [];
        return await db.NewsAudits.AsNoTracking().Where(a => a.NewsPostId == newsId)
            .OrderBy(a => a.CreatedAt)
            .Include(a => a.Actor)
            .Select(a => new NewsAuditDto(a.Id, a.ActorId, a.Actor.Name, a.Action, a.Detail, a.CreatedAt))
            .ToListAsync(ct);
    }
}
