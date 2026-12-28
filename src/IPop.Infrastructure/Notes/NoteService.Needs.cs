using IPop.Application.Notifications;
using IPop.Infrastructure.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Notes;

/// Needs action of a mention: closed once the person opens the note or replies, and when the note goes to Trash
/// or is deleted for good (notification contract section 4). A restore does not reopen it. Losing access removes the notifications themselves (NoteService.Notifications.cs).
public sealed partial class NoteService
{
    /// Call after the change is committed. Never throws and ignores the request's token: what the person did is already saved.
    private async Task ResolveMentionsAsync(Guid userId, Guid pageId)
    {
        if (needs is null) return;
        try { await needs.ResolveAsync([userId], NotificationTargetKey.For("note", pageId), NotificationNeed.Reply, CancellationToken.None); }
        catch (Exception ex) { LogNeedsFailure(pageId, ex); }
    }

    /// Nobody can open or answer these pages now: they are in Trash or gone. Same rules as ResolveMentionsAsync.
    private async Task ResolveClosedAsync(Guid topId, IReadOnlyCollection<Guid> pageIds)
    {
        if (needs is null) return;
        try
        {
            var keys = pageIds.Select(id => NotificationTargetKey.For("note", id)).ToList();
            var open = await db.NotificationDeliveries.AsNoTracking()
                .Where(d => d.TargetKey != null && keys.Contains(d.TargetKey) && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null)
                .Select(d => new { Key = d.TargetKey!, d.UserId }).Distinct().ToListAsync(CancellationToken.None);
            foreach (var page in open.GroupBy(d => d.Key))
                await needs.ResolveAsync(page.Select(d => d.UserId).ToList(), page.Key, NotificationNeed.Reply, CancellationToken.None);
        }
        catch (Exception ex) { LogNeedsFailure(topId, ex); }
    }

    private void LogNeedsFailure(Guid pageId, Exception ex) =>
        log?.LogWarning("Notes: Needs action of page {Page} not updated; the change itself was saved: {Error}", pageId, ChatLogText.Failure(ex));
}
