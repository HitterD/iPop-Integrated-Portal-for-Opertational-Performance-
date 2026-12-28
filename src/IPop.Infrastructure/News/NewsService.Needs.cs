using IPop.Application.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.News;

// Needs action of a required-reading memo: closed once it is confirmed or withdrawn (notification contract section 4).
// Reading it does not close it.
public sealed partial class NewsService
{
    private IQueryable<Guid> Confirmed(Guid newsId) =>
        db.NewsAcknowledgements.Where(a => a.NewsPostId == newsId).Select(a => a.UserId);

    /// Everyone a notification about this post still asks, also people who have since left the audience.
    private IQueryable<Guid> StillAsked(Guid newsId)
    {
        var key = NotificationTargetKey.For("news", newsId);
        return db.NotificationDeliveries.Where(d => d.TargetKey == key && d.Needs == NotificationNeed.Ack && d.NeedsResolvedAt == null)
            .Select(d => d.UserId);
    }

    /// Call after the change is committed. Never throws and ignores the request's token: what the person did is already saved.
    private async Task ResolveAckAsync(Guid newsId, IQueryable<Guid> people)
    {
        if (needs is null) return;
        try
        {
            var ids = await people.Distinct().ToListAsync(CancellationToken.None);
            await needs.ResolveAsync(ids, NotificationTargetKey.For("news", newsId), NotificationNeed.Ack, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "News {NewsId}: closing its Needs action failed.", newsId);
        }
    }
}
