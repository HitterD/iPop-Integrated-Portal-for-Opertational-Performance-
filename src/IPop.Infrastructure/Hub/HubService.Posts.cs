using IPop.Application;
using IPop.Application.Hub;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// Posts: reply (one level, "Replying to"), edit, delete, Noted, emoji reactions, pin as answer, asks and reminders.
public sealed partial class HubService
{
    public async Task<HubResult<HubTopicDto>> PostAsync(Guid me, Guid topicId, CreateHubPostRequest req, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not null) return HubCore.Fail<HubTopicDto>("solved", "This topic is solved. Reopen it to reply.");
        var body = (await core.CanonicalMentionsAsync((req.Body ?? "").Trim(), ct)).Trim();
        var files = (req.AttachmentIds ?? []).Distinct().ToList();
        if (body.Length == 0 && files.Count == 0) return HubCore.Fail<HubTopicDto>("invalid", "Write something first.");
        if (body.Length > HubEvents.BodyMax) body = body[..HubEvents.BodyMax];
        if (body.Length == 0) body = files.Count == 1 ? "Shared a file." : $"Shared {files.Count} files.";

        // One level: a reply to the opening post is a top post; a reply to a reply hangs under the same top post
        // and remembers exactly whom it answers ("Replying to @name" + a short quote).
        Guid? parent = null, replyTo = null;
        if (req.ParentId is { } pid)
        {
            var p = await db.HubPosts.AsNoTracking().Where(x => x.Id == pid && x.TopicId == topicId)
                .Select(x => new { x.Id, x.ParentId, x.Kind, x.DeletedAt }).FirstOrDefaultAsync(ct);
            if (p is null || p.Kind == "system") return HubCore.Fail<HubTopicDto>("invalid", "That post isn't there any more.");
            if (p.DeletedAt is not null) return HubCore.Fail<HubTopicDto>("invalid", "That reply was deleted, so you can't answer it. Reply to the topic instead.");
            if (p.Kind != "op") { parent = p.ParentId ?? p.Id; replyTo = p.Id; }
        }

        // A quote points at a live post of this topic; anything else gets the same answer, so it says nothing about other topics.
        Guid? quotedAuthor = null;
        if (req.QuotedPostId is { } qid)
        {
            var q = await db.HubPosts.AsNoTracking().Where(x => x.Id == qid && x.TopicId == topicId && x.DeletedAt == null && (x.Kind == "op" || x.Kind == "reply"))
                .Select(x => new { x.AuthorId }).FirstOrDefaultAsync(ct);
            if (q is null) return HubCore.Fail<HubTopicDto>("invalid", "The quoted post isn't there any more. Remove the quote and try again.");
            quotedAuthor = q.AuthorId;
        }

        var now = DateTime.UtcNow;
        var post = new HubPost
        {
            Id = Guid.NewGuid(), TopicId = topicId, AuthorId = me, ParentId = parent, ReplyToId = replyTo, Body = body, Kind = "reply",
            CreatedAt = now, Holding = req.Holding, QuotedPostId = req.QuotedPostId,
        };
        db.HubPosts.Add(post);

        // Files uploaded for this topic and not yet tied to a post.
        if (files.Count > 0)
            await db.HubAttachments.Where(a => a.TopicId == topicId && files.Contains(a.AttachmentId) && a.UploaderId == me && a.PostId == null)
                .ForEachAsync(a => a.PostId = post.Id, ct);

        // My reply answers the questions waiting for me, unless it only says I need more time.
        var answered = req.Holding ? [] : await db.HubAsks.Where(a => a.TopicId == topicId && a.ToUserId == me && a.AnsweredAt == null).ToListAsync(ct);
        foreach (var a in answered) { a.AnsweredAt = now; a.AnsweredPostId = post.Id; }

        HubAsk? ask = null;
        if (req.AskUserId is { } to && to != me)
        {
            if (!await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == to, ct))
                return HubCore.Fail<HubTopicDto>("invalid", "That person isn't in this topic. Invite them first.");
            ask = new HubAsk { Id = Guid.NewGuid(), TopicId = topicId, PostId = post.Id, ToUserId = to, AskedById = me, Question = Clip(HubMentions.Plain(body), 500), CreatedAt = now };
            db.HubAsks.Add(ask);
        }

        if (me != topic.CreatedById) topic.HasReply = true;
        topic.LastActivityAt = now;
        topic.UpdatedAt = now;
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        await core.CloseNeedsAsync(topicId, [me]);

        var name = await core.NameAsync(me, ct);
        var everyone = await core.MemberIdsAsync(topicId, ct);
        var mentioned = await MentionedMembersAsync(body, everyone, ct);
        mentioned.Remove(me);
        if (ask is not null) mentioned.Remove(ask.ToUserId);
        // The person quoted hears it like a mention, unless they already get the question or a mention.
        var quoted = quotedAuthor is { } qa && qa != me && qa != ask?.ToUserId && !mentioned.Contains(qa) && everyone.Contains(qa) ? (Guid?)qa : null;
        var others = everyone.Where(id => id != me && id != ask?.ToUserId && id != quoted && !mentioned.Contains(id)).ToList();
        var line = $"{HubCore.Preview(body)} · {topic.Title}";
        if (ask is not null) await core.NotifyAsync([ask.ToUserId], "hub.ask", $"{name} needs your answer", line, topicId, "high", ct, postId: post.Id);
        await core.NotifyAsync(mentioned.ToList(), "hub.mention", $"{name} mentioned you in The Hub", line, topicId, "high", ct, postId: post.Id);
        if (quoted is { } to2) await core.NotifyAsync([to2], "hub.mention", $"{name} quoted you in The Hub", line, topicId, "high", ct, postId: post.Id);
        // Someone with the topic open may have read or answered the post before their notification was written.
        await core.CloseNeedsAsync(topicId, [.. mentioned, .. new[] { quoted, ask?.ToUserId }.OfType<Guid>()]);
        await core.NotifyAsync(others, "hub.reply", $"{name} replied in The Hub", line, topicId, "normal", ct, postId: post.Id);
        await core.PushChangedAsync(topicId, ct);
        if (answered.Count > 0) await core.PushBadgeAsync([me], ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    /// Members named in @mentions: people directly, and everyone in the topic from a mentioned department.
    /// A mention never gives access: people outside the topic are left out (the composer offers to invite them).
    private async Task<HashSet<Guid>> MentionedMembersAsync(string body, List<Guid> members, CancellationToken ct)
    {
        var set = HubMentions.People(body).Where(members.Contains).ToHashSet();
        var depts = HubMentions.Departments(body).ToList();
        if (depts.Count > 0)
            set.UnionWith(await db.Users.AsNoTracking().Where(u => members.Contains(u.Id) && u.DepartmentId != null && depts.Contains(u.DepartmentId.Value))
                .Select(u => u.Id).ToListAsync(ct));
        return set;
    }

    public async Task<HubResult<HubTopicDto>> EditPostAsync(Guid me, Guid topicId, Guid postId, EditHubPostRequest req, CancellationToken ct)
    {
        var (post, err) = await OwnPostAsync(me, topicId, postId, ct);
        if (post is null) return HubCore.Fail<HubTopicDto>(err!.Value.Code, err.Value.Message);
        var body = (await core.CanonicalMentionsAsync((req.Body ?? "").Trim(), ct)).Trim();
        if (body.Length < (post.Kind == "op" ? 3 : 1)) return HubCore.Fail<HubTopicDto>("invalid", post.Kind == "op" ? "Write what you need from them." : "Write something, or delete the reply instead.");
        if (body.Length > (post.Kind == "op" ? HubEvents.NeedMax : HubEvents.BodyMax)) body = body[..(post.Kind == "op" ? HubEvents.NeedMax : HubEvents.BodyMax)];
        if (body == post.Body) return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
        post.Body = body;
        post.EditedAt = DateTime.UtcNow;
        if (post.Kind == "op") (await db.HubTopics.FirstAsync(t => t.Id == topicId, ct)).Need = body;
        // A question asked in this post follows the new wording.
        await db.HubAsks.Where(a => a.PostId == postId).ForEachAsync(a => a.Question = Clip(HubMentions.Plain(body), 500), ct);
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
    }

    public async Task<HubResult<HubTopicDto>> DeletePostAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct)
    {
        var (post, err) = await OwnPostAsync(me, topicId, postId, ct);
        if (post is null) return HubCore.Fail<HubTopicDto>(err!.Value.Code, err.Value.Message);
        if (post.Kind == "op") return HubCore.Fail<HubTopicDto>("invalid", "The opening post can't be deleted. Edit it instead.");
        var now = DateTime.UtcNow;
        post.DeletedAt = now;
        // An open question in a deleted reply no longer waits for anyone.
        var open = await db.HubAsks.Where(a => a.PostId == postId && a.AnsweredAt == null).ToListAsync(ct);
        db.HubAsks.RemoveRange(open);
        db.HubNotes.RemoveRange(await db.HubNotes.Where(n => n.PostId == postId).ToListAsync(ct));
        db.HubReactions.RemoveRange(await db.HubReactions.Where(n => n.PostId == postId).ToListAsync(ct));
        var topic = await db.HubTopics.FirstAsync(t => t.Id == topicId, ct);
        if (topic.BestPostId == postId) topic.BestPostId = null;
        await db.SaveChangesAsync(ct);
        await core.CloseNeedsAsync(topicId);
        await core.PushChangedAsync(topicId, ct);
        if (open.Count > 0) await core.PushBadgeAsync(open.Select(a => a.ToUserId), ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    /// My own, not deleted post in an open topic I'm a member of.
    private async Task<(HubPost? Post, (string Code, string Message)? Error)> OwnPostAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return (null, ("not_found", "This topic isn't shared with you."));
        if (topic.SolvedAt is not null) return (null, ("solved", "This topic is solved. Reopen it to change posts."));
        var post = await db.HubPosts.FirstOrDefaultAsync(p => p.Id == postId && p.TopicId == topicId, ct);
        if (post is null || post.Kind is not ("reply" or "op") || post.DeletedAt is not null) return (null, ("invalid", "That post isn't there any more."));
        if (post.AuthorId != me) return (null, ("forbidden", "You can only change your own posts."));
        return (post, null);
    }

    /// A post in a topic I'm in that people can react to (the opening post or a reply, not deleted).
    private async Task<(HubPost? Post, string? Code, string? Message)> ReactablePostAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct)
    {
        if (await core.MemberTopicAsync(me, topicId, ct) is null) return (null, "not_found", "This topic isn't shared with you.");
        var post = await db.HubPosts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == postId && p.TopicId == topicId, ct);
        if (post is null || post.Kind is not ("reply" or "op") || post.DeletedAt is not null) return (null, "invalid", "That post isn't there any more.");
        return (post, null, null);
    }

    public async Task<HubResult<HubTopicDto>> NoteAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct)
    {
        var (post, code, msg) = await ReactablePostAsync(me, topicId, postId, ct);
        if (post is null) return HubCore.Fail<HubTopicDto>(code!, msg!);
        if (post.AuthorId == me) return HubCore.Fail<HubTopicDto>("invalid", "You can't note your own post.");
        var mine = await db.HubNotes.FirstOrDefaultAsync(n => n.PostId == postId && n.UserId == me, ct);
        if (mine is null) db.HubNotes.Add(new HubNote { PostId = postId, UserId = me, CreatedAt = DateTime.UtcNow });
        else db.HubNotes.Remove(mine);
        var now = DateTime.UtcNow;
        await core.TouchReadAsync(me, topicId, now, ct);   // noting a post means I've read the topic up to here
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    public async Task<HubResult<HubTopicDto>> ReactAsync(Guid me, Guid topicId, Guid postId, string? emoji, CancellationToken ct)
    {
        if (emoji is null || !HubEvents.Emojis.Contains(emoji)) return HubCore.Fail<HubTopicDto>("invalid", "Pick 👍 ✅ 👀 or ❓.");
        var (post, code, msg) = await ReactablePostAsync(me, topicId, postId, ct);
        if (post is null) return HubCore.Fail<HubTopicDto>(code!, msg!);
        var mine = await db.HubReactions.FirstOrDefaultAsync(r => r.PostId == postId && r.UserId == me && r.Emoji == emoji, ct);
        if (mine is null) db.HubReactions.Add(new HubReaction { PostId = postId, UserId = me, Emoji = emoji, CreatedAt = DateTime.UtcNow });
        else db.HubReactions.Remove(mine);
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
    }

    public async Task<HubResult<HubTopicDto>> PinAsync(Guid me, Guid topicId, Guid? postId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not null) return HubCore.Fail<HubTopicDto>("solved", "This topic is solved. Reopen it to change the pinned answer.");
        var now = DateTime.UtcNow;
        var name = await core.NameAsync(me, ct);
        if (postId is null || topic.BestPostId == postId)
        {
            if (topic.BestPostId is null) return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
            topic.BestPostId = null;
            core.AddSystem(topicId, "unpinned", $"{name} unpinned the answer", now);
        }
        else
        {
            var post = await db.HubPosts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == postId && p.TopicId == topicId, ct);
            if (post is null || post.Kind != "reply" || post.DeletedAt is not null) return HubCore.Fail<HubTopicDto>("invalid", "That reply isn't there any more.");
            topic.BestPostId = post.Id;
            var author = post.AuthorId is { } a ? await core.NameAsync(a, ct) : "a former employee";
            core.AddSystem(topicId, "pinned", post.AuthorId == me ? $"{name} pinned their own reply as the answer" : $"{name} pinned {author}’s reply as the answer", now);
        }
        topic.LastActivityAt = now;
        topic.UpdatedAt = now;
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    public async Task<HubResult<bool>> RemindAsync(Guid me, Guid topicId, Guid askId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<bool>();
        var ask = await db.HubAsks.FirstOrDefaultAsync(a => a.Id == askId && a.TopicId == topicId, ct);
        if (ask is null || ask.AnsweredAt is not null || topic.SolvedAt is not null) return HubCore.Fail<bool>("invalid", "Nothing to remind about.");
        var now = DateTime.UtcNow;
        if (ask.LastRemindedAt is { } last && now - last < RemindCooldown)
            return HubCore.Fail<bool>("rate_limited", "Already reminded in the last hour.");
        ask.LastRemindedAt = now;
        await db.SaveChangesAsync(ct);
        var name = await core.NameAsync(me, ct);
        await core.NotifyAsync([ask.ToUserId], "hub.remind", $"{name} is waiting for your answer", $"{HubCore.Preview(ask.Question)} · {topic.Title}", topicId, "high", ct, postId: ask.PostId);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<bool>.Ok(true);
    }

    // ── Reminder worker step (public for tests) ──────────────────────────

    /// Day 2: a reminder to the person. Day 3: their department head gets a reminder without the topic text.
    public async Task<int> RunRemindersAsync(DateTime now, CancellationToken ct)
    {
        var open = await (from a in db.HubAsks
                          join t in db.HubTopics on a.TopicId equals t.Id
                          where a.AnsweredAt == null && t.SolvedAt == null && t.DeletedAt == null
                          select new { Ask = a, t.Title }).ToListAsync(ct);
        var sent = 0;
        foreach (var x in open)
        {
            var a = x.Ask;
            var days = WorkingDaysBetween(a.CreatedAt, now);
            if (days >= LateAfterWorkingDays && a.HeadToldAt is null)
            {
                a.HeadToldAt = now;
                var who = await db.Users.AsNoTracking().Where(u => u.Id == a.ToUserId)
                    .Select(u => new { u.Name, HeadId = u.Department != null ? u.Department.HeadUserId : null }).FirstOrDefaultAsync(ct);
                if (who?.HeadId is { } head && head != a.ToUserId)
                {
                    await core.NotifyAsync([head], "hub.head_reminder", $"{PersonName.Display(who.Name)} has a late answer in The Hub",
                        "Someone has been waiting 3 working days. The topic is private, so only the people in it can open it.", null, "normal", ct,
                        $"hub-head-{a.Id}");
                    sent++;
                }
            }
            else if (days >= RemindAfterWorkingDays && a.LastRemindedAt is null)
            {
                a.LastRemindedAt = now;
                await core.NotifyAsync([a.ToUserId], "hub.remind", "Someone is waiting for your answer", $"{HubCore.Preview(a.Question)} · {x.Title}", a.TopicId, "high", ct,
                    $"hub-remind-{a.Id}", a.PostId);
                sent++;
            }
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }

    public static int WorkingDaysBetween(DateTime from, DateTime to)
    {
        var d = from.Date; var end = to.Date; var n = 0;
        while (d < end)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) n++;
        }
        return n;
    }

    public static bool IsLate(DateTime askedAt, DateTime now) => WorkingDaysBetween(askedAt, now) >= LateAfterWorkingDays;
}
