using IPop.Application.Notifications;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

// "Needs action" of a topic (notification contract section 4). A mention ends once the topic is read past its post; a question
// ends once it no longer waits for the person (answered, deleted, or the topic solved), as in the Hub badge. Both share one
// row per topic (hub:{topicId}), so the row waits as long as either does. A person both named and asked in the post that
// starts a topic gets "hub.mention", which alone would end by reading: RequireOpeningAsync makes it wait for the answer.
public sealed partial class HubCore
{
    /// Call after the change is committed; <paramref name="people"/> null = everyone the topic still waits for.
    /// Never throws and takes no request token: what the person did is already saved.
    public Task CloseNeedsAsync(Guid topicId, IReadOnlyCollection<Guid>? people = null) =>
        needs is null || people is { Count: 0 } ? Task.CompletedTask : NeedsHelper.QuietlyAsync(log, "Hub topic", async () =>
        {
            var looked = DateTime.UtcNow;   // before looking: what is written from here on was not judged, so it stays
            var key = NotificationTargetKey.For("hub", topicId);
            var open = db.NotificationDeliveries.AsNoTracking()
                .Where(d => d.TargetKey == key && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null);
            if (people is not null) open = open.Where(d => people.Contains(d.UserId));
            var rows = await open.Select(d => new { d.UserId, d.NeedsUntil, d.Request.EventType, d.Request.TargetUrl }).ToListAsync();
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

            // "hub.topic_new" links to no post. Without a time limit it is a question; with one it is an opening mention
            // written before those arrived as "hub.mention" (they live 7 days).
            DateTime? opened = !rows.Any(r => r.EventType == "hub.topic_new" && r.NeedsUntil != null) ? null
                : await db.HubPosts.AsNoTracking().Where(p => p.TopicId == topicId && p.Kind == "op").Select(p => (DateTime?)p.CreatedAt).FirstOrDefaultAsync();

            // Only a mention waits to be read, and a deleted post has nothing left to read. Questions are decided by "asked" alone.
            DateTime? MentionedAt(string type, DateTime? until, string? url) => type switch
            {
                "hub.mention" when PostOf(url) is { } id && posts.TryGetValue(id, out var at) => at,
                "hub.topic_new" when until != null => opened,
                _ => null,
            };
            bool Unread(Guid user, DateTime? at) => at is not null && !(read.GetValueOrDefault(user) is { } upTo && upTo >= at);
            var done = rows.GroupBy(r => r.UserId)
                .Where(g => !asked.Contains(g.Key) && !g.Any(r => Unread(g.Key, MentionedAt(r.EventType, r.NeedsUntil, r.TargetUrl)))).Select(g => g.Key).ToList();
            await needs.ResolveAsync(done, key, NotificationNeed.Reply, looked, CancellationToken.None);
        });

    /// Call after the opening post is notified; takes no request token and a failure is only logged. A mention and a
    /// question ("hub.ask") wait by themselves; a question also waits with no time limit when the person was named too.
    public async Task RequireOpeningAsync(Guid topicId, Guid? askedId, IReadOnlyCollection<Guid> named)
    {
        if (needs is null) return;
        List<Guid> asked = askedId is { } a ? [a] : [];
        await needs.RequireAsync(asked, NotificationTargetKey.For("hub", topicId), NotificationNeed.Reply, null, CancellationToken.None);
        await CloseNeedsAsync(topicId, [.. named.Union(asked)]);   // read or answered in the meantime
    }

    private static Guid? PostOf(string? url) =>
        url?.Split("?p=", 2) is [_, var id] && Guid.TryParse(id, out var post) ? post : null;
}
