using IPop.Application;
using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Hub;

/// What the Hub services share: membership checks, names, system lines, notifications and realtime pushes.
/// Notifications and pushes are best effort: a failed push never fails the request.
public sealed partial class HubCore(IPopDbContext db, INotificationGatewayService gateway, IRealtime realtime, ILogger<HubCore> log,
    INotificationNeeds? needs = null)
{
    public IPopDbContext Db => db;
    public IRealtime Realtime => realtime;

    /// The topic, when I'm a member of it (and it isn't deleted); otherwise null. Every read and write goes through here.
    public async Task<HubTopic?> MemberTopicAsync(Guid me, Guid topicId, CancellationToken ct) =>
        await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == me, ct)
            ? await db.HubTopics.FirstOrDefaultAsync(t => t.Id == topicId && t.DeletedAt == null, ct)
            : null;

    public Task<List<Guid>> MemberIdsAsync(Guid topicId, CancellationToken ct) =>
        db.HubMembers.AsNoTracking().Where(m => m.TopicId == topicId).Select(m => m.UserId).ToListAsync(ct);

    /// The starter, or someone who was asked a question in the topic.
    public async Task<bool> CanSolveAsync(Guid me, HubTopic topic, CancellationToken ct) =>
        topic.CreatedById == me || await db.HubAsks.AnyAsync(a => a.TopicId == topic.Id && a.ToUserId == me, ct);

    public async Task<string> NameAsync(Guid id, CancellationToken ct) =>
        PersonName.Display(await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Name).FirstOrDefaultAsync(ct));

    public async Task<Dictionary<Guid, HubPersonDto>> PeopleAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        var rows = await db.Users.AsNoTracking().Where(u => list.Contains(u.Id))
            .Select(u => new { u.Id, u.Name, Dept = u.Department != null ? u.Department.Name : null, u.PhotoPath }).ToListAsync(ct);
        var map = rows.ToDictionary(r => r.Id, r => Person(r.Id, r.Name, r.Dept, r.PhotoPath));
        foreach (var id in list.Where(id => !map.ContainsKey(id))) map[id] = new HubPersonDto(id, "Former employee", null, null);
        return map;
    }

    public static HubPersonDto Person(Guid id, string? name, string? dept, string? photoPath) =>
        new(id, PersonName.Display(name), dept, photoPath is { Length: > 0 } p ? $"/api/photos/{p}" : null);

    /// A quiet timeline line ("Rina added Lina Hartono"). Names are full display names, like the reply authors.
    public HubPost AddSystem(Guid topicId, string evt, string body, DateTime now, string? note = null)
    {
        var post = new HubPost { Id = Guid.NewGuid(), TopicId = topicId, Kind = "system", Event = evt, EventNote = note, Body = body, CreatedAt = now };
        db.HubPosts.Add(post);
        return post;
    }

    public async Task NotifyAsync(List<Guid> to, string type, string title, string message, Guid? topicId, string priority, CancellationToken ct,
        string? idempotencyKey = null, Guid? postId = null)
    {
        try
        {
            // A topic is private: whoever was removed or left while this was being written gets nothing from it.
            if (topicId is { } t) to = await StillMembersAsync(t, to, ct);
            if (to.Count == 0) return;
            // ?p= only says where to scroll; reading the topic still needs membership.
            var url = topicId is not { } id ? "/hub" : postId is { } p ? $"/hub/{id}?p={p}" : $"/hub/{id}";
            var target = new NotificationTarget(UserIds: to);
            if (idempotencyKey is null) await gateway.PublishInternalAsync("hub", type, title, message, target, priority, url, ct);
            else await gateway.PublishInternalAsync("hub", type, title, message, target, idempotencyKey, priority, url, ct);
            // Removed between the check above and the save: their copy goes again.
            if (topicId is { } saved) await ClearNotificationsAsync(saved, to.Except(await StillMembersAsync(saved, to, ct)).ToList(), ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Hub notification {Type} failed", type);
            TargetNotifications.ForgetUnsaved(db);
        }
        await PushBadgeAsync(to, ct);
    }

    private async Task<List<Guid>> StillMembersAsync(Guid topicId, List<Guid> people, CancellationToken ct)
    {
        var members = await MemberIdsAsync(topicId, ct);
        return people.Where(members.Contains).ToList();
    }

    /// Stages the removal of everything this topic put in the person's inbox; the caller saves it with the lost membership.
    public Task<int> StageClearNotificationsAsync(Guid topicId, Guid userId, CancellationToken ct) =>
        TargetNotifications.StageRemoveForUserAsync(db, userId, "hub.", $"/hub/{topicId}", ct);

    /// Clears what a notification sent at the same moment as the removal (or leaving) still left behind, and refreshes those inboxes.
    /// <paramref name="refresh"/>: they already lost rows in the removal itself, so refresh even when nothing is left.
    public async Task ClearNotificationsAsync(Guid topicId, List<Guid> people, CancellationToken ct, bool refresh = false)
    {
        try
        {
            foreach (var id in people)
            {
                var left = await StageClearNotificationsAsync(topicId, id, ct);
                if (left > 0) await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
                if (left == 0 && !refresh) continue;
                var nik = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Nik).FirstAsync(ct);
                await realtime.ToUserAsync(nik, RealtimeEvents.NotificationsChanged, ct: ct);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Hub notification cleanup failed");
            TargetNotifications.ForgetUnsaved(db);
        }
    }

    /// "hubChanged" to the members, plus anyone who just lost access (removed, left) so their screen lets go.
    public async Task PushChangedAsync(Guid topicId, CancellationToken ct, params Guid[] alsoTo)
    {
        try
        {
            var ids = await MemberIdsAsync(topicId, ct);
            ids.AddRange(alsoTo);
            var niks = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
            await realtime.ToUsersAsync(niks, HubEvents.Changed, topicId, ct);
        }
        catch (Exception ex) { log.LogDebug(ex, "Hub realtime push failed"); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> SeenPushed = new();
    public static readonly TimeSpan SeenPushEvery = TimeSpan.FromSeconds(5);

    /// "Seen by" moved: every member's screen re-reads the topic, so a burst of people opening it at once sends one
    /// push per topic every few seconds instead of one each (the next real change carries the rest).
    public Task PushSeenAsync(Guid topicId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (SeenPushed.TryGetValue(topicId, out var last) && now - last < SeenPushEvery) return Task.CompletedTask;
        SeenPushed[topicId] = now;
        if (SeenPushed.Count > 5000) foreach (var k in SeenPushed.Where(p => now - p.Value > SeenPushEvery).Select(p => p.Key).ToList()) SeenPushed.TryRemove(k, out _);
        return PushChangedAsync(topicId, ct);
    }

    public async Task PushToMembersAsync(Guid topicId, string evt, object payload, CancellationToken ct)
    {
        try
        {
            var ids = await MemberIdsAsync(topicId, ct);
            var niks = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => u.Nik).ToListAsync(ct);
            await realtime.ToUsersAsync(niks, evt, payload, ct);
        }
        catch (Exception ex) { log.LogDebug(ex, "Hub realtime push failed"); }
    }

    public async Task PushBadgeAsync(IEnumerable<Guid> users, CancellationToken ct)
    {
        try
        {
            foreach (var id in users.Distinct())
            {
                var nik = await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Nik).FirstOrDefaultAsync(ct);
                if (nik is null) continue;
                await realtime.ToUserAsync(nik, RealtimeEvents.BadgeChanged, new RealtimeArgs(HubEvents.BadgeKey, await WaitingCountAsync(id, ct)), ct);
            }
        }
        catch (Exception ex) { log.LogDebug(ex, "Hub badge push failed"); }
    }

    /// Nav badge: topics where someone is waiting for my answer.
    public Task<int> WaitingCountAsync(Guid me, CancellationToken ct) =>
        (from a in db.HubAsks.AsNoTracking()
         join t in db.HubTopics.AsNoTracking() on a.TopicId equals t.Id
         where a.ToUserId == me && a.AnsweredAt == null && t.SolvedAt == null && t.DeletedAt == null
         select a.TopicId).Distinct().CountAsync(ct);

    /// The doer has seen everything up to now (their own action is never "new" to them).
    public async Task TouchReadAsync(Guid me, Guid topicId, DateTime now, CancellationToken ct)
    {
        var m = await db.HubMembers.FirstOrDefaultAsync(x => x.TopicId == topicId && x.UserId == me, ct);
        if (m is not null && (m.LastReadAt is null || m.LastReadAt < now)) m.LastReadAt = now;
    }

    /// Rewrites every @mention token with the name the directory has for that id (unknown ids become plain text),
    /// so what is stored, previewed and notified never trusts the "[Name]" a client typed into a token.
    public async Task<string> CanonicalMentionsAsync(string text, CancellationToken ct)
    {
        var segs = HubMentions.Parse(text);
        if (!segs.Any(s => s is not HubSegment.Text)) return text;
        var userIds = segs.OfType<HubSegment.Person>().Select(p => p.Id).Distinct().ToList();
        var deptIds = segs.OfType<HubSegment.Department>().Select(d => d.Id).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => new { u.Id, u.Name }).ToDictionaryAsync(u => u.Id, u => PersonName.Display(u.Name), ct);
        var depts = await db.Departments.AsNoTracking().Where(d => deptIds.Contains(d.Id)).Select(d => new { d.Id, d.Name }).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
        return string.Concat(segs.Select(s => s switch
        {
            HubSegment.Person p => users.TryGetValue(p.Id, out var n) ? HubMentions.Token(new HubSegment.Person(p.Id, n)) : "@" + p.Name,
            HubSegment.Department d => depts.TryGetValue(d.Id, out var n) ? HubMentions.Token(new HubSegment.Department(d.Id, n)) : "@" + d.Name,
            HubSegment.Text t => t.Value,
            _ => "",
        }));
    }

    /// Members named in @mentions: people directly, and everyone in the topic from a mentioned department.
    /// A mention never gives access: people outside the topic are left out (the composer offers to invite them).
    public async Task<HashSet<Guid>> MentionedAsync(string body, List<Guid> members, CancellationToken ct)
    {
        var set = HubMentions.People(body).Where(members.Contains).ToHashSet();
        var depts = HubMentions.Departments(body).ToList();
        if (depts.Count > 0)
            set.UnionWith(await db.Users.AsNoTracking().Where(u => members.Contains(u.Id) && u.DepartmentId != null && depts.Contains(u.DepartmentId.Value))
                .Select(u => u.Id).ToListAsync(ct));
        return set;
    }

    public static string Preview(string body)
    {
        var one = string.Join(' ', HubMentions.Plain(body).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= 120 ? one : one[..117] + "…";
    }

    public static HubResult<T> NotFound<T>() => HubResult<T>.Fail("not_found", "This topic isn't shared with you.");
    public static HubResult<T> Fail<T>(string code, string message) => HubResult<T>.Fail(code, message);
}
