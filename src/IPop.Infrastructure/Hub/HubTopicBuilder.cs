using IPop.Application;
using IPop.Application.Hub;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// Reads one topic into the DTO the Web shows. Callers have already checked that `me` is a member.
public sealed class HubTopicBuilder(HubCore core)
{
    public async Task<HubTopicDto> BuildAsync(Guid me, Guid topicId, DateTime? readUpTo, CancellationToken ct)
    {
        var db = core.Db;
        var now = DateTime.UtcNow;
        var t = await db.HubTopics.AsNoTracking().FirstAsync(x => x.Id == topicId, ct);
        var members = await db.HubMembers.AsNoTracking().Where(m => m.TopicId == topicId).OrderBy(m => m.AddedAt)
            .Select(m => new { m.UserId, m.LastReadAt }).ToListAsync(ct);
        var memberIds = members.Select(m => m.UserId).ToList();
        var posts = await db.HubPosts.AsNoTracking().Where(p => p.TopicId == topicId).OrderBy(p => p.CreatedAt).ToListAsync(ct);
        var asks = await db.HubAsks.AsNoTracking().Where(a => a.TopicId == topicId).OrderBy(a => a.CreatedAt).ToListAsync(ct);
        var postIds = posts.Select(p => p.Id).ToList();
        var notes = await db.HubNotes.AsNoTracking().Where(n => postIds.Contains(n.PostId)).OrderBy(n => n.CreatedAt).ToListAsync(ct);
        var reactions = await db.HubReactions.AsNoTracking().Where(r => postIds.Contains(r.PostId)).OrderBy(r => r.CreatedAt).ToListAsync(ct);
        var points = await db.HubResolutionPoints.AsNoTracking().Where(p => p.TopicId == topicId && p.DeletedAt == null)
            .OrderBy(p => p.Position).ThenBy(p => p.CreatedAt).ToListAsync(ct);
        var changes = await db.HubResolutionChanges.AsNoTracking().Where(c => c.TopicId == topicId).OrderByDescending(c => c.At).Take(40).ToListAsync(ct);
        var agreed = await db.HubAgreements.AsNoTracking().Where(a => a.TopicId == topicId).OrderBy(a => a.At).Select(a => a.UserId).ToListAsync(ct);
        var requests = await db.HubAccessRequests.AsNoTracking().Where(r => r.TopicId == topicId && r.Decision == null)
            .OrderBy(r => r.CreatedAt).ToListAsync(ct);

        // Files show only once they belong to a post that is still there: a pending upload stays its uploader's.
        var live = posts.Where(p => p.DeletedAt == null).Select(p => p.Id).ToHashSet();
        var links = await db.HubAttachments.AsNoTracking().Where(a => a.TopicId == topicId && a.PostId != null).ToListAsync(ct);
        links = links.Where(l => live.Contains(l.PostId!.Value)).ToList();
        var attIds = links.Select(l => l.AttachmentId).ToList();
        var atts = await db.Attachments.AsNoTracking().Where(a => attIds.Contains(a.Id) && a.DeletedAt == null)
            .Select(a => new { a.Id, a.FileName, a.ContentType, a.Size }).ToListAsync(ct);

        var people = await core.PeopleAsync(memberIds.Concat(posts.Where(p => p.AuthorId != null).Select(p => p.AuthorId!.Value))
            .Concat(asks.Select(a => a.AskedById)).Concat(asks.Select(a => a.ToUserId)).Append(t.CreatedById)
            .Concat(links.Select(l => l.UploaderId)).Concat(t.SolvedById is { } s ? [s] : [])
            .Concat(notes.Select(n => n.UserId)).Concat(reactions.Select(r => r.UserId))
            .Concat(points.Select(p => p.CreatedById)).Concat(points.Where(p => p.PicUserId != null).Select(p => p.PicUserId!.Value))
            .Concat(points.Select(p => p.UpdatedById)).Concat(changes.Select(c => c.UserId)).Concat(agreed)
            .Concat(requests.Select(r => r.UserId)), ct);
        string Short(Guid id) => PersonName.Short(people[id].Name);

        var files = (from l in links
                     join a in atts on l.AttachmentId equals a.Id
                     orderby l.CreatedAt
                     select new HubFileDto(a.Id, a.FileName, a.ContentType, a.Size, $"/api/attachments/{a.Id}", l.PostId,
                         people.TryGetValue(l.UploaderId, out var up) ? PersonName.Short(up.Name) : "")).ToList();
        var askByPost = asks.GroupBy(a => a.PostId).ToDictionary(g => g.Key, g => g.First());
        var notesByPost = notes.GroupBy(n => n.PostId).ToDictionary(g => g.Key, g => g.Select(n => n.UserId).ToList());
        var reactsByPost = reactions.GroupBy(r => r.PostId).ToDictionary(g => g.Key, g => g.ToList());
        var byId = posts.ToDictionary(p => p.Id);

        var postDtos = posts.Select(p =>
        {
            askByPost.TryGetValue(p.Id, out var ask);
            var gone = p.DeletedAt is not null;
            notesByPost.TryGetValue(p.Id, out var pn);
            reactsByPost.TryGetValue(p.Id, out var pr);
            var replyTo = p.ReplyToId is { } rid && byId.TryGetValue(rid, out var rp) ? rp : null;
            var reacts = pr is null || gone ? [] : HubEmojiOrder(pr).Select(g => new HubReactionDto(g.Key, g.Count(),
                g.Select(x => Short(x.UserId)).ToList(), g.Any(x => x.UserId == me))).ToList();
            return new HubPostDto(p.Id, p.ParentId, p.AuthorId is { } a && people.TryGetValue(a, out var ap) ? ap : null, gone ? "" : p.Body,
                p.Kind, p.CreatedAt, !gone && p.AuthorId != me && readUpTo is { } r && p.CreatedAt > r,
                gone ? [] : files.Where(f => f.PostId == p.Id).ToList(),
                gone ? null : ask?.ToUserId, gone || ask is null ? null : PersonName.Display(people[ask.ToUserId].Name), ask?.AnsweredAt is not null,
                gone ? null : p.EditedAt, gone, gone || pn is null ? [] : pn.Select(Short).ToList(), pn?.Contains(me) == true,
                t.BestPostId == p.Id, p.ReplyToId,
                replyTo?.AuthorId is { } ra && people.TryGetValue(ra, out var rap) ? rap.Name : null,
                replyTo is null ? null : replyTo.DeletedAt is null ? HubCore.Preview(replyTo.Body) : "This reply was deleted.",
                reacts, p.Event, p.EventNote, p.Holding, gone ? null : p.QuotedPostId);
        }).ToList();

        var askDtos = asks.Select(a => new HubAskDto(a.Id, a.PostId, people[a.ToUserId], people[a.AskedById], a.Question, a.CreatedAt,
            a.AnsweredAt, a.AnsweredAt is null && HubService.IsLate(a.CreatedAt, now), a.LastRemindedAt)).ToList();
        var memberDtos = memberIds.Select(id => people[id]).ToList();

        // Seen: members who have read up to the latest post (the opening post when nobody replied).
        var latest = posts.Where(p => p.Kind is "reply" or "op" && p.DeletedAt == null).Select(p => (DateTime?)p.CreatedAt).Max() ?? t.CreatedAt;
        var seenIds = members.Where(m => m.LastReadAt is { } lr && lr >= latest).Select(m => m.UserId).ToList();
        var seen = new HubSeenDto(seenIds.Count, members.Count,
            memberIds.Where(id => !seenIds.Contains(id)).Select(Short).ToList(), seenIds);

        var resolution = await ResolutionAsync(points, changes, agreed, people, posts, t, ct);
        var reqDtos = requests.Select(r => new HubAccessRequestDto(r.Id, people[r.UserId], r.Reason, r.CreatedAt)).ToList();
        var canSolve = t.CreatedById == me || asks.Any(a => a.ToUserId == me);

        return new HubTopicDto(t.Id, t.Kind, t.Title, t.Need, HubService.StatusOf(t), t.CreatedAt, t.DueDate, people[t.CreatedById], memberDtos,
            memberDtos.Select(m => m.Department ?? "No department").Distinct().ToList(), postDtos, askDtos, files,
            t.SolvedAt, t.SolvedById is { } sb ? people[sb] : null, readUpTo, t.BestPostId, seen, resolution, reqDtos, canSolve,
            await MentionNamesAsync(posts.Where(p => p.DeletedAt == null).Select(p => p.Body).Concat(points.Select(p => p.Text)), ct));
    }

    /// Names for every @mention in the topic, looked up by id: a token's own "[Name]" text is never shown, so a
    /// hand-made @[CEO](u:…) can't pass itself off as someone else.
    private async Task<Dictionary<string, string>> MentionNamesAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var segs = texts.SelectMany(HubMentions.Parse).ToList();
        var userIds = segs.OfType<HubSegment.Person>().Select(p => p.Id).Distinct().ToList();
        var deptIds = segs.OfType<HubSegment.Department>().Select(d => d.Id).Distinct().ToList();
        var map = new Dictionary<string, string>();
        if (userIds.Count > 0)
            foreach (var (id, p) in await core.PeopleAsync(userIds, ct)) map[$"u:{id:D}"] = p.Name;
        if (deptIds.Count > 0)
            foreach (var d in await core.Db.Departments.AsNoTracking().Where(d => deptIds.Contains(d.Id)).Select(d => new { d.Id, d.Name }).ToListAsync(ct))
                map[$"d:{d.Id:D}"] = d.Name;
        foreach (var d in deptIds.Where(id => !map.ContainsKey($"d:{id:D}"))) map[$"d:{d:D}"] = "a department";
        return map;
    }

    private static IEnumerable<IGrouping<string, HubReaction>> HubEmojiOrder(List<HubReaction> list) =>
        list.GroupBy(r => r.Emoji).OrderBy(g => HubEvents.Emojis.ToList().IndexOf(g.Key) is var i && i < 0 ? 99 : i);

    private async Task<HubResolutionDto> ResolutionAsync(List<HubResolutionPoint> points, List<HubResolutionChange> changes, List<Guid> agreed,
        Dictionary<Guid, HubPersonDto> people, List<HubPost> posts, HubTopic t, CancellationToken ct)
    {
        var db = core.Db;
        var taskIds = points.Where(p => p.TaskId != null && p.TaskId != Guid.Empty).Select(p => p.TaskId!.Value).ToList();
        var taskRows = taskIds.Count == 0 ? [] : await (from k in db.ProjectTasks.IgnoreQueryFilters().AsNoTracking()
                                                         join pr in db.Projects.AsNoTracking() on k.ProjectId equals pr.Id
                                                         where taskIds.Contains(k.Id)
                                                         select new { k.Id, Project = pr.Name }).ToListAsync(ct);
        var byId = posts.ToDictionary(p => p.Id);
        var pointDtos = points.Select(p =>
        {
            string? source = null;
            if (p.SourcePostId is { } sp && byId.TryGetValue(sp, out var post))
                source = t.BestPostId == sp ? "Pinned answer"
                    : post.AuthorId is { } a && people.TryGetValue(a, out var ap) ? $"From {PersonName.Short(ap.Name)}’s reply" : "From a reply";
            var taskId = p.TaskId == Guid.Empty ? null : p.TaskId;   // Guid.Empty = being created right now
            var task = taskId is { } tk ? taskRows.FirstOrDefault(r => r.Id == tk) : null;
            return new HubPointDto(p.Id, p.Kind, p.Text, p.PicUserId is { } pic ? people[pic] : null, p.DueDate, taskId, p.ProjectId,
                taskId is null ? null : task is null ? "Task in Projects" : $"Task in {task.Project}", p.SourcePostId, source,
                people[p.UpdatedById], p.UpdatedAt);
        }).ToList();
        var history = changes.Select(c => new HubChangeDto(c.Id, c.PointId, people[c.UserId], c.At, c.Action, c.Summary,
            c.Before is not null && t.SolvedAt is null)).ToList();
        return new HubResolutionDto(pointDtos, agreed.Select(id => people[id]).ToList(), history.FirstOrDefault(), history);
    }
}
