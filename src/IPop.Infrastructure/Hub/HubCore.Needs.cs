using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

// "Needs action" of a topic (notification contract section 4). A mention ends once the topic is read past its post; a question
// ends once it no longer waits for the person (answered, deleted, or the topic solved), as in the Hub badge. Both share one
// row per topic (hub:{topicId}), so the row waits as long as either does. What the post that starts a topic mentions or asks
// arrives as "hub.topic_new", which waits for nothing by itself (RequireOpeningAsync).
public sealed partial class HubCore
{
    /// Call after the change is committed; <paramref name="people"/> null = everyone the topic still waits for.
    /// Never throws and takes no request token: what the person did is already saved.
    public Task CloseNeedsAsync(Guid topicId, IReadOnlyCollection<Guid>? people = null) =>
        needs is null || people is { Count: 0 } ? Task.CompletedTask : NeedsHelper.QuietlyAsync(log, "Hub topic", async () =>
        {
            var key = NotificationTargetKey.For("hub", topicId);
            var open = db.NotificationDeliveries.AsNoTracking()
                .Where(d => d.TargetKey == key && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null);
            if (people is not null) open = open.Where(d => people.Contains(d.UserId));
            var rows = await open.Select(d => new { d.UserId, d.Request.EventType, d.Request.TargetUrl }).ToListAsync();
            if (rows.Count == 0) return;

            var asked = await (from a in db.HubAsks.AsNoTracking()
                               join t in db.HubTopics.AsNoTracking() on a.TopicId equals t.Id
                               where a.TopicId == topicId && a.AnsweredAt == null && t.SolvedAt == null
                               select a.ToUserId).ToListAsync();
            var read = await db.HubMembers.AsNoTracking().Where(m => m.TopicId == topicId)
                .ToDictionaryAsync(m => m.UserId, m => m.LastReadAt);
            var linked = rows.Select(r => PostOf(r.TargetUrl)).OfType<Guid>().Distinct().ToList();
            var posts = await db.HubPosts.AsNoTracking().Where(p => linked.Contains(p.Id) && p.TopicId == topicId && p.DeletedAt == null)
                .ToDictionaryAsync(p => p.Id, p => p.CreatedAt);

            // "hub.topic_new" links to no post: it is a mention when the opening post names the person and doesn't ask them.
            var op = rows.All(r => r.EventType != "hub.topic_new") ? null : await db.HubPosts.AsNoTracking()
                .Where(p => p.TopicId == topicId && p.Kind == "op").Select(p => new { p.Id, p.Body, p.CreatedAt }).FirstOrDefaultAsync();
            var named = op is null ? [] : await MentionedAsync(op.Body, [.. rows.Select(r => r.UserId).Distinct()], CancellationToken.None);
            if (named.Count > 0)
                named.ExceptWith(await db.HubAsks.AsNoTracking().Where(a => a.PostId == op!.Id).Select(a => a.ToUserId).ToListAsync());

            // Only a mention waits to be read, and a deleted post has nothing left to read. Questions are decided by "asked" alone.
            DateTime? MentionedAt(Guid user, string type, string? url) => type switch
            {
                "hub.mention" when PostOf(url) is { } id && posts.TryGetValue(id, out var at) => at,
                "hub.topic_new" when named.Contains(user) => op!.CreatedAt,
                _ => null,
            };
            bool Unread(Guid user, string type, string? url) => MentionedAt(user, type, url) is { } at
                && !(read.GetValueOrDefault(user) is { } upTo && upTo >= at);
            var done = rows.GroupBy(r => r.UserId)
                .Where(g => !asked.Contains(g.Key) && !g.Any(r => Unread(g.Key, r.EventType, r.TargetUrl))).Select(g => g.Key).ToList();
            await needs.ResolveAsync(done, key, NotificationNeed.Reply, CancellationToken.None);
        });

    /// Call after "hub.topic_new" is written. The question waits until answered, a mention as long as any other mention.
    public async Task RequireOpeningAsync(Guid topicId, Guid? askedId, IEnumerable<Guid> mentioned)
    {
        if (needs is null) return;
        var key = NotificationTargetKey.For("hub", topicId);
        Guid[] asked = askedId is { } a ? [a] : [];
        var named = mentioned.Except(asked).ToList();
        await needs.RequireAsync(asked, key, NotificationNeed.Reply, null, CancellationToken.None);
        await needs.RequireAsync(named, key, NotificationNeed.Reply, DateTime.UtcNow + NotificationRules.MentionFor, CancellationToken.None);
        await CloseNeedsAsync(topicId, [.. asked, .. named]);   // read or answered in the meantime
    }

    private static Guid? PostOf(string? url) =>
        url?.Split("?p=", 2) is [_, var id] && Guid.TryParse(id, out var post) ? post : null;
}
