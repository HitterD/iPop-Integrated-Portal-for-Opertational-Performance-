using IPop.Application;
using IPop.Application.Hub;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// The Hub topics and posts (docs/superpowers/specs/2026-11-21-the-hub-design.md, BIGIS 68). Private: every read and
/// write checks membership through <see cref="HubCore.MemberTopicAsync"/>; nobody outside a topic (not admins, not
/// heads) can open it. The resolution lives in <see cref="HubResolutionService"/>, people in <see cref="HubPeopleService"/>.
public sealed partial class HubService(IPopDbContext db, HubCore core, HubTopicBuilder builder) : IHubService
{
    public const int LateAfterWorkingDays = 3;
    public const int RemindAfterWorkingDays = 2;
    private static readonly TimeSpan RemindCooldown = TimeSpan.FromHours(1);

    // ── Reads ─────────────────────────────────────────────────────────────

    public async Task<HubListDto> ListAsync(Guid me, string? filter, string? q, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var mine = await (from m in db.HubMembers.AsNoTracking()
                          join t in db.HubTopics.AsNoTracking() on m.TopicId equals t.Id
                          where m.UserId == me && t.DeletedAt == null
                          select new { Topic = t, m.LastReadAt }).ToListAsync(ct);
        var ids = mine.Select(x => x.Topic.Id).ToList();

        var members = await db.HubMembers.AsNoTracking().Where(m => ids.Contains(m.TopicId))
            .Select(m => new { m.TopicId, m.UserId, m.AddedAt }).ToListAsync(ct);
        var asks = await db.HubAsks.AsNoTracking().Where(a => ids.Contains(a.TopicId) && a.AnsweredAt == null)
            .Select(a => new { a.TopicId, a.ToUserId, a.CreatedAt }).ToListAsync(ct);
        var posts = await db.HubPosts.AsNoTracking().Where(p => ids.Contains(p.TopicId) && p.DeletedAt == null)
            .Select(p => new { p.TopicId, p.AuthorId, p.Kind, p.Body, p.CreatedAt }).ToListAsync(ct);
        var requests = await db.HubAccessRequests.AsNoTracking().Where(r => ids.Contains(r.TopicId) && r.Decision == null)
            .GroupBy(r => r.TopicId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var people = await core.PeopleAsync(members.Select(m => m.UserId), ct);
        // File names, so "Search topics, people or files" finds them (posted files only).
        var fileNames = await (from l in db.HubAttachments.AsNoTracking()
                               join p in db.HubPosts.AsNoTracking() on l.PostId equals p.Id
                               join a in db.Attachments.AsNoTracking() on l.AttachmentId equals a.Id
                               where ids.Contains(l.TopicId) && p.DeletedAt == null && a.DeletedAt == null
                               select new { l.TopicId, a.FileName }).ToListAsync(ct);
        var today = DateTime.UtcNow.Date;

        var rows = new List<HubTopicListItemDto>();
        foreach (var x in mine)
        {
            var t = x.Topic;
            var tp = members.Where(m => m.TopicId == t.Id).OrderBy(m => m.AddedAt).Select(m => people[m.UserId]).ToList();
            var open = asks.Where(a => a.TopicId == t.Id).ToList();
            var replies = posts.Where(p => p.TopicId == t.Id && p.Kind == "reply").ToList();
            var last = posts.Where(p => p.TopicId == t.Id && p.Kind is "reply" or "op").OrderByDescending(p => p.CreatedAt).FirstOrDefault();
            var unread = posts.Any(p => p.TopicId == t.Id && p.AuthorId != me && (x.LastReadAt == null || p.CreatedAt > x.LastReadAt));
            var waiting = open.Where(a => a.ToUserId == me).ToList();
            var creator = people.TryGetValue(t.CreatedById, out var cp) ? cp : (await core.PeopleAsync([t.CreatedById], ct))[t.CreatedById];
            rows.Add(new HubTopicListItemDto(
                t.Id, t.Kind, t.Title, StatusOf(t), t.CreatedAt, t.LastActivityAt, t.DueDate, t.SolvedAt,
                creator, tp, tp.Select(p => p.Department ?? p.Id.ToString()).Distinct().Count(),
                replies.Count, unread, t.SolvedAt == null && waiting.Count > 0,
                t.SolvedAt == null && waiting.Any(a => IsLate(a.CreatedAt, now)),
                t.SolvedAt == null ? open.Select(a => people.TryGetValue(a.ToUserId, out var p) ? PersonName.Short(p.Name) : "").Distinct().ToList() : [],
                t.SolvedAt == null ? open.Where(a => IsLate(a.CreatedAt, now)).Select(a => people.TryGetValue(a.ToUserId, out var p) ? PersonName.Short(p.Name) : "").Distinct().ToList() : [],
                last?.AuthorId is { } la && people.TryGetValue(la, out var lp) ? PersonName.Short(lp.Name) : null,
                last is null ? null : HubCore.Preview(last.Body),
                t.SolvedAt == null && t.DueDate is { } due && due.Date < today,
                requests.FirstOrDefault(r => r.Key == t.Id)?.N ?? 0,
                fileNames.Where(f => f.TopicId == t.Id).Select(f => f.FileName).ToList()));
        }

        bool ForMe(HubTopicListItemDto r) => r.Status != HubStatus.Solved && (r.WaitingForMe || r.Unread || r.CreatedBy.Id == me || r.Requests > 0);
        var counts = new HubCountsDto(rows.Count(ForMe), rows.Count(r => r.Status == HubStatus.New),
            rows.Count(r => r.Status == HubStatus.Ongoing), rows.Count(r => r.Status == HubStatus.Solved));

        IEnumerable<HubTopicListItemDto> list = (filter ?? "mine") switch
        {
            "new" => rows.Where(r => r.Status == HubStatus.New),
            "ongoing" => rows.Where(r => r.Status == HubStatus.Ongoing),
            "solved" => rows.Where(r => r.Status == HubStatus.Solved),
            "all" => rows,
            _ => rows.Where(ForMe),
        };
        if (!string.IsNullOrWhiteSpace(q))
        {
            var w = q.Trim();
            list = list.Where(r => r.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
                || r.People.Any(p => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase))
                || HubKinds.Label(r.Kind).Contains(w, StringComparison.OrdinalIgnoreCase));
        }
        // Waiting for me first, then late, then most recent activity.
        var ordered = list.OrderByDescending(r => r.WaitingForMe).ThenByDescending(r => r.LateFor.Count > 0)
            .ThenByDescending(r => r.LastActivityAt).ToList();
        return new HubListDto(ordered, counts);
    }

    public async Task<HubResult<HubTopicDto>> GetAsync(Guid me, Guid topicId, bool markRead, CancellationToken ct)
    {
        var member = await db.HubMembers.FirstOrDefaultAsync(m => m.TopicId == topicId && m.UserId == me, ct);
        if (member is null || !await db.HubTopics.AnyAsync(t => t.Id == topicId && t.DeletedAt == null, ct)) return HubCore.NotFound<HubTopicDto>();
        var readUpTo = member.LastReadAt;
        if (markRead) await MarkReadAsync(me, topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, readUpTo, ct));
    }

    /// Only while the person is looking (the Web calls this when the tab is visible and focused, like Chat).
    public async Task<HubResult<bool>> MarkReadAsync(Guid me, Guid topicId, CancellationToken ct)
    {
        var member = await db.HubMembers.FirstOrDefaultAsync(m => m.TopicId == topicId && m.UserId == me, ct);
        if (member is null) return HubCore.NotFound<bool>();
        var latest = await db.HubPosts.AsNoTracking().Where(p => p.TopicId == topicId && p.DeletedAt == null)
            .MaxAsync(p => (DateTime?)p.CreatedAt, ct);
        if (member.LastReadAt is { } was && (latest is null || was >= latest))
        {
            // The post may have been read before its notification was there.
            await core.CloseNeedsAsync(topicId, [me]);
            return HubResult<bool>.Ok(false);
        }
        member.LastReadAt = latest ?? DateTime.UtcNow;   // not "now": a post being saved at this moment has not been seen
        await db.SaveChangesAsync(ct);
        await core.CloseNeedsAsync(topicId, [me]);
        await core.PushBadgeAsync([me], ct);
        await core.PushSeenAsync(topicId, ct);   // "Seen by" changed for everyone else (at most every few seconds)
        return HubResult<bool>.Ok(true);
    }

    public Task<bool> IsMemberAsync(Guid me, Guid topicId, CancellationToken ct) =>
        db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == me, ct);

    public Task<int> WaitingCountAsync(Guid me, CancellationToken ct) => core.WaitingCountAsync(me, ct);

    // ── Topic ─────────────────────────────────────────────────────────────

    public async Task<HubResult<HubTopicDto>> CreateAsync(Guid me, CreateHubTopicRequest req, CancellationToken ct)
    {
        var kind = HubKinds.All.Contains(req.Kind ?? "") ? req.Kind! : HubKinds.Other;
        var title = (req.Title ?? "").Trim();
        var need = (await core.CanonicalMentionsAsync((req.Need ?? "").Trim(), ct)).Trim();
        if (title.Length < 3) return HubCore.Fail<HubTopicDto>("invalid", "Write a title people understand without opening the topic.");
        if (need.Length < 3) return HubCore.Fail<HubTopicDto>("invalid", "Write what you need from them.");
        if (title.Length > HubEvents.TitleMax) title = title[..HubEvents.TitleMax];
        if (need.Length > HubEvents.NeedMax) need = need[..HubEvents.NeedMax];

        var wanted = (req.People ?? []).Where(id => id != me).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => u.IsActive && (u.Id == me || wanted.Contains(u.Id)))
            .Select(u => new { u.Id, u.DepartmentId }).ToListAsync(ct);
        var self = users.FirstOrDefault(u => u.Id == me);
        if (self is null) return HubCore.Fail<HubTopicDto>("forbidden", "Your account can't start topics.");
        var others = users.Where(u => u.Id != me).ToList();
        if (others.Count == 0) return HubCore.Fail<HubTopicDto>("rule", "Add at least one person from another department.");
        if (!others.Any(o => o.DepartmentId is null || self.DepartmentId is null || o.DepartmentId != self.DepartmentId))
            return HubCore.Fail<HubTopicDto>("rule", "Add someone from another department. The Hub is for work across departments.");
        if (req.AskUserId is { } ask0 && others.All(o => o.Id != ask0))
            return HubCore.Fail<HubTopicDto>("invalid", "The person you ask must be in the topic.");

        var now = DateTime.UtcNow;
        var topic = new HubTopic
        {
            Id = Guid.NewGuid(), Kind = kind, Title = title, Need = need, DueDate = req.DueDate?.Date,
            CreatedById = me, CreatedAt = now, UpdatedAt = now, LastActivityAt = now,
        };
        db.HubTopics.Add(topic);
        db.HubMembers.Add(new HubMember { TopicId = topic.Id, UserId = me, AddedById = me, AddedAt = now, LastReadAt = now });
        foreach (var o in others)
            db.HubMembers.Add(new HubMember { TopicId = topic.Id, UserId = o.Id, AddedById = me, AddedAt = now });
        var op = new HubPost { Id = Guid.NewGuid(), TopicId = topic.Id, AuthorId = me, Body = need, Kind = "op", CreatedAt = now };
        db.HubPosts.Add(op);
        if (req.AskUserId is { } askTo)
            db.HubAsks.Add(new HubAsk { Id = Guid.NewGuid(), TopicId = topic.Id, PostId = op.Id, ToUserId = askTo, AskedById = me, Question = Clip(HubMentions.Plain(need), 500), CreatedAt = now });
        await AdoptPendingUploadsAsync(me, topic.Id, op.Id, req.AttachmentIds, now, ct);
        await db.SaveChangesAsync(ct);

        var name = await core.NameAsync(me, ct);
        var invited = others.Select(o => o.Id).ToList();
        // A mention and a question get through "Important only", so those named hear it as a mention, the person asked
        // (if not named) as a question, and the rest as a new topic: one each.
        // No request token: a browser closing in between must not leave a later group without it.
        var named = await core.MentionedAsync(need, invited, CancellationToken.None);
        var (heading, line) = ($"{name} needs you in The Hub", $"{title}{Due(topic.DueDate)}");
        await core.NotifyAsync(named.ToList(), "hub.mention", heading, line, topic.Id, "high", CancellationToken.None, postId: op.Id);
        var asked = invited.Where(id => id == req.AskUserId && !named.Contains(id)).ToList();
        await core.NotifyAsync(asked, "hub.ask", heading, line, topic.Id, "high", CancellationToken.None, postId: op.Id);
        await core.NotifyAsync(invited.Where(id => !named.Contains(id) && !asked.Contains(id)).ToList(), "hub.topic_new", heading, line, topic.Id, "high", CancellationToken.None);
        await core.RequireOpeningAsync(topic.Id, req.AskUserId, named);
        await core.PushChangedAsync(topic.Id, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topic.Id, now, ct));
    }

    /// Uploads made in the New topic modal (no topic yet) are mine alone until the topic exists.
    private async Task AdoptPendingUploadsAsync(Guid me, Guid topicId, Guid postId, IReadOnlyList<Guid>? ids, DateTime now, CancellationToken ct)
    {
        var wanted = (ids ?? []).Distinct().ToList();
        if (wanted.Count == 0) return;
        var taken = await db.HubAttachments.AsNoTracking().Where(a => wanted.Contains(a.AttachmentId)).Select(a => a.AttachmentId).ToListAsync(ct);
        var mine = await db.Attachments.AsNoTracking()
            .Where(a => wanted.Contains(a.Id) && a.UploaderId == me && a.Area == IPop.Application.Attachments.AttachmentAreas.Hub && a.DeletedAt == null)
            .Select(a => a.Id).ToListAsync(ct);
        foreach (var id in mine.Except(taken))
            db.HubAttachments.Add(new HubAttachment { TopicId = topicId, AttachmentId = id, PostId = postId, UploaderId = me, CreatedAt = now });
    }

    public async Task<HubResult<bool>> LinkUploadAsync(Guid me, Guid topicId, Guid attachmentId, CancellationToken ct)
    {
        if (await core.MemberTopicAsync(me, topicId, ct) is null) return HubCore.NotFound<bool>();
        db.HubAttachments.Add(new HubAttachment { TopicId = topicId, AttachmentId = attachmentId, UploaderId = me, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);
        return HubResult<bool>.Ok(true);
    }

    public static string StatusOf(HubTopic t) => t.SolvedAt is not null ? HubStatus.Solved : t.HasReply ? HubStatus.Ongoing : HubStatus.New;

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    private static string Due(DateTime? due) => due is { } d ? $" · answer by {d:d MMM}" : "";
}
