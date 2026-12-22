using IPop.Application;
using IPop.Application.Hub;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// Who is in a private topic (BIGIS 68): invite (any member), leave (anyone but the starter), remove (the starter
/// only), and access requests from a shared link. A non-member only ever gets <see cref="HubGateDto"/>: who started
/// the topic and how many people are in it, never its title or content.
public sealed class HubPeopleService(IPopDbContext db, HubCore core, HubTopicBuilder builder) : IHubPeopleService
{
    public static readonly TimeSpan RequestCooldown = TimeSpan.FromHours(24);
    public const int MaxDeclinesNotified = 2;

    public async Task<IReadOnlyDictionary<Guid, Guid>> DmRecipientsAsync(Guid me, IReadOnlyCollection<Guid> roomIds, CancellationToken ct)
    {
        var ids = roomIds.Distinct().Take(60).ToList();
        if (ids.Count == 0) return new Dictionary<Guid, Guid>();
        var rows = await (from m in db.ChatRoomMembers.AsNoTracking()
                          join r in db.ChatRooms.AsNoTracking() on m.RoomId equals r.Id
                          where ids.Contains(r.Id) && r.Type == "dm" && m.LeftAt == null && m.UserId != me
                                && db.ChatRoomMembers.Any(x => x.RoomId == r.Id && x.UserId == me && x.LeftAt == null)
                          select new { r.Id, m.UserId }).ToListAsync(ct);
        return rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First().UserId);
    }

    public async Task<HubDirectoryDto> DirectoryAsync(Guid me, string? q, CancellationToken ct)
    {
        var term = (q ?? "").Trim();
        if (term.Length < 2) return new HubDirectoryDto([], []);
        var pat = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var like = db.Database.ProviderName?.Contains("Npgsql") == true;
        var users = db.Users.AsNoTracking().Where(u => u.IsActive && u.Id != me);
        users = like ? users.Where(u => EF.Functions.ILike(u.Name, pat, "\\") || (u.Department != null && EF.Functions.ILike(u.Department.Name, pat, "\\")))
                     : users.Where(u => u.Name.ToLower().Contains(term.ToLower()) || (u.Department != null && u.Department.Name.ToLower().Contains(term.ToLower())));
        var rows = await users.OrderBy(u => u.Name).Take(12)
            .Select(u => new { u.Id, u.Name, Dept = u.Department != null ? u.Department.Name : null, u.PhotoPath }).ToListAsync(ct);
        var depts = db.Departments.AsNoTracking();
        depts = like ? depts.Where(d => EF.Functions.ILike(d.Name, pat, "\\")) : depts.Where(d => d.Name.ToLower().Contains(term.ToLower()));
        var deptRows = await depts.OrderBy(d => d.Name).Take(5)
            .Select(d => new { d.Id, d.Name, N = db.Users.Count(u => u.IsActive && u.DepartmentId == d.Id) }).ToListAsync(ct);
        return new HubDirectoryDto(rows.Select(r => HubCore.Person(r.Id, r.Name, r.Dept, r.PhotoPath)).ToList(),
            deptRows.Where(d => d.N > 0).Select(d => new HubDepartmentDto(d.Id, d.Name, d.N)).ToList());
    }

    public async Task<IReadOnlyList<HubPersonDto>> DepartmentPeopleAsync(Guid departmentId, CancellationToken ct)
    {
        var rows = await db.Users.AsNoTracking().Where(u => u.IsActive && u.DepartmentId == departmentId).OrderBy(u => u.Name).Take(HubEvents.MaxInvite)
            .Select(u => new { u.Id, u.Name, Dept = u.Department != null ? u.Department.Name : null, u.PhotoPath }).ToListAsync(ct);
        return rows.Select(r => HubCore.Person(r.Id, r.Name, r.Dept, r.PhotoPath)).ToList();
    }

    /// People I worked with most in my topics.
    public async Task<IReadOnlyList<HubPersonDto>> SuggestedAsync(Guid me, CancellationToken ct)
    {
        var myTopics = db.HubMembers.Where(m => m.UserId == me).Select(m => m.TopicId);
        var ids = await db.HubMembers.AsNoTracking().Where(m => myTopics.Contains(m.TopicId) && m.UserId != me)
            .GroupBy(m => m.UserId).OrderByDescending(x => x.Count()).Take(6).Select(x => x.Key).ToListAsync(ct);
        var rows = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.IsActive)
            .Select(u => new { u.Id, u.Name, Dept = u.Department != null ? u.Department.Name : null, u.PhotoPath }).ToListAsync(ct);
        return ids.Select(id => rows.FirstOrDefault(r => r.Id == id)).Where(r => r is not null)
            .Select(r => HubCore.Person(r!.Id, r.Name, r.Dept, r.PhotoPath)).ToList();
    }

    public async Task<HubResult<HubTopicDto>> AddMembersAsync(Guid me, Guid topicId, AddHubMembersRequest req, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        var wanted = (req.People ?? []).Distinct().ToList();
        if (wanted.Count > HubEvents.MaxInvite) return HubCore.Fail<HubTopicDto>("invalid", $"Invite at most {HubEvents.MaxInvite} people at once.");
        var already = await core.MemberIdsAsync(topicId, ct);
        wanted = wanted.Where(id => !already.Contains(id)).ToList();
        var users = (await db.Users.AsNoTracking().Where(u => u.IsActive && wanted.Contains(u.Id)).Select(u => new { u.Id, u.Name }).ToListAsync(ct))
            .OrderBy(u => wanted.IndexOf(u.Id)).ToList();   // the timeline names them in the order they were picked
        if (users.Count == 0) return HubCore.Fail<HubTopicDto>("invalid", "Pick someone who isn't in this topic yet.");
        var now = DateTime.UtcNow;
        foreach (var u in users) db.HubMembers.Add(new HubMember { TopicId = topicId, UserId = u.Id, AddedById = me, AddedAt = now });
        // Anyone added answers their own pending request.
        await CloseRequestsAsync(topicId, users.Select(u => u.Id).ToList(), "let_in", me, now, ct);
        var name = await core.NameAsync(me, ct);
        core.AddSystem(topicId, "added", $"{name} added {Names(users.Select(u => PersonName.Display(u.Name)).ToList())}", now);
        topic.LastActivityAt = now;
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        await core.NotifyAsync(users.Select(u => u.Id).ToList(), "hub.added", $"{name} added you to a topic", topic.Title, topicId, "normal", ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    public async Task<HubResult<bool>> LeaveAsync(Guid me, Guid topicId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<bool>();
        if (topic.CreatedById == me) return HubCore.Fail<bool>("rule", "You started this topic, so you stay in it. Mark it as solved when it's done.");
        var now = DateTime.UtcNow;
        var cleared = await DropMemberAsync(topicId, me, ct);
        core.AddSystem(topicId, "left", $"{await core.NameAsync(me, ct)} left the topic", now);
        topic.LastActivityAt = now;
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        await core.ClearNotificationsAsync(topicId, [me], ct, refresh: cleared > 0);
        await core.PushChangedAsync(topicId, ct, me);
        await core.PushBadgeAsync([me], ct);
        return HubResult<bool>.Ok(true);
    }

    public async Task<HubResult<HubTopicDto>> RemoveAsync(Guid me, Guid topicId, Guid userId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.CreatedById != me) return HubCore.Fail<HubTopicDto>("forbidden", "Only the person who started the topic can remove people.");
        if (userId == me) return HubCore.Fail<HubTopicDto>("invalid", "You started this topic, so you stay in it.");
        if (!await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == userId, ct)) return HubCore.Fail<HubTopicDto>("invalid", "That person isn't in this topic.");
        var now = DateTime.UtcNow;
        var cleared = await DropMemberAsync(topicId, userId, ct);
        core.AddSystem(topicId, "removed", $"{await core.NameAsync(me, ct)} removed {await core.NameAsync(userId, ct)}", now);
        topic.LastActivityAt = now;
        await core.TouchReadAsync(me, topicId, now, ct);
        await TargetNotifications.SaveSkippingDeletedAsync(db, ct);
        await core.ClearNotificationsAsync(topicId, [userId], ct, refresh: cleared > 0);
        await core.PushChangedAsync(topicId, ct, userId);
        await core.PushBadgeAsync([userId], ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    /// Takes away access at once (removed or left): membership, open questions to them, their agreement, and this topic's
    /// notifications in their inbox. Staged only: the caller's save commits it all together. Returns how many notifications go.
    private async Task<int> DropMemberAsync(Guid topicId, Guid userId, CancellationToken ct)
    {
        db.HubMembers.RemoveRange(await db.HubMembers.Where(m => m.TopicId == topicId && m.UserId == userId).ToListAsync(ct));
        db.HubAsks.RemoveRange(await db.HubAsks.Where(a => a.TopicId == topicId && a.ToUserId == userId && a.AnsweredAt == null).ToListAsync(ct));
        db.HubAgreements.RemoveRange(await db.HubAgreements.Where(a => a.TopicId == topicId && a.UserId == userId).ToListAsync(ct));
        return await core.StageClearNotificationsAsync(topicId, userId, ct);
    }

    // ── Shared link: gate and access requests ────────────────────────────

    public async Task<HubResult<HubGateDto>> GateAsync(Guid me, Guid topicId, CancellationToken ct)
    {
        var t = await db.HubTopics.AsNoTracking().Where(x => x.Id == topicId && x.DeletedAt == null).Select(x => new { x.CreatedById }).FirstOrDefaultAsync(ct);
        if (t is null) return HubResult<HubGateDto>.Fail("not_found", "This link doesn't lead to a topic any more.");
        var count = await db.HubMembers.CountAsync(m => m.TopicId == topicId, ct);
        var member = await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == me, ct);
        var starter = (await core.PeopleAsync([t.CreatedById], ct))[t.CreatedById];
        var last = member ? null : await db.HubAccessRequests.AsNoTracking().Where(r => r.TopicId == topicId && r.UserId == me)
            .OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
        var state = last switch { null => null, { Decision: null } => "waiting", { Decision: "declined" } => "declined", _ => null };
        DateTime? retry = last is { Decision: "declined", DecidedAt: { } d } && d + RequestCooldown > DateTime.UtcNow ? d + RequestCooldown : null;
        return HubResult<HubGateDto>.Ok(new HubGateDto(member, starter, count, state, state is null ? null : last!.CreatedAt, retry));
    }

    public async Task<HubResult<HubGateDto>> RequestAccessAsync(Guid me, Guid topicId, HubAccessRequestBody req, CancellationToken ct)
    {
        var gate = await GateAsync(me, topicId, ct);
        if (!gate.Success) return gate;
        if (gate.Value!.Member) return gate;
        if (gate.Value.MyRequest == "waiting") return gate;
        // After a decline: one new request a day. After two declines the members aren't notified again
        // (the request still shows in the topic, so anyone there can still let the person in).
        if (gate.Value.RetryAfter is { } retry)
            return HubCore.Fail<HubGateDto>("rate_limited", $"Your request was declined. You can ask again after {retry.ToLocalTime():ddd d MMM, HH:mm}.");
        var earlier = await db.HubAccessRequests.AsNoTracking().Where(r => r.TopicId == topicId && r.UserId == me)
            .Select(r => new { r.Decision, r.CreatedAt }).ToListAsync(ct);
        var quiet = earlier.Count(r => r.Decision == "declined") >= MaxDeclinesNotified
            || earlier.Any(r => r.CreatedAt > DateTime.UtcNow - RequestCooldown);   // asked, cancelled, asked again: tell them once
        var reason = (req.Reason ?? "").Trim();
        if (reason.Length > HubEvents.RequestReasonMax) reason = reason[..HubEvents.RequestReasonMax];
        var now = DateTime.UtcNow;
        db.HubAccessRequests.Add(new HubAccessRequest { Id = Guid.NewGuid(), TopicId = topicId, UserId = me, Reason = reason.Length > 0 ? reason : null, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        if (!quiet)
        {
            var name = await core.NameAsync(me, ct);
            var title = await db.HubTopics.AsNoTracking().Where(t => t.Id == topicId).Select(t => t.Title).FirstAsync(ct);
            await core.NotifyAsync(await core.MemberIdsAsync(topicId, ct), "hub.access_request", $"{name} asked to join a topic",
                reason.Length > 0 ? $"{title} · “{HubCore.Preview(reason)}”" : title, topicId, "normal", ct);
        }
        await core.PushChangedAsync(topicId, ct);
        return await GateAsync(me, topicId, ct);
    }

    public async Task<HubResult<HubGateDto>> CancelRequestAsync(Guid me, Guid topicId, CancellationToken ct)
    {
        var open = await db.HubAccessRequests.Where(r => r.TopicId == topicId && r.UserId == me && r.Decision == null).ToListAsync(ct);
        foreach (var r in open) { r.Decision = "cancelled"; r.DecidedAt = DateTime.UtcNow; r.DecidedById = me; }
        await db.SaveChangesAsync(ct);
        if (open.Count > 0) await core.PushChangedAsync(topicId, ct);
        return await GateAsync(me, topicId, ct);
    }

    public async Task<HubResult<HubTopicDto>> LetInAsync(Guid me, Guid topicId, Guid requestId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        var r = await db.HubAccessRequests.FirstOrDefaultAsync(x => x.Id == requestId && x.TopicId == topicId, ct);
        if (r is null || r.Decision is not null) return HubCore.Fail<HubTopicDto>("invalid", "Someone already answered this request.");
        var now = DateTime.UtcNow;
        r.Decision = "let_in"; r.DecidedById = me; r.DecidedAt = now;
        if (!await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == r.UserId, ct))
            db.HubMembers.Add(new HubMember { TopicId = topicId, UserId = r.UserId, AddedById = me, AddedAt = now });
        var name = await core.NameAsync(me, ct);
        core.AddSystem(topicId, "let_in", $"{name} let {await core.NameAsync(r.UserId, ct)} in", now);
        topic.LastActivityAt = now;
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        await core.NotifyAsync([r.UserId], "hub.access_granted", $"{name} let you in", topic.Title, topicId, "normal", ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    public async Task<HubResult<HubTopicDto>> DeclineAsync(Guid me, Guid topicId, Guid requestId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        var r = await db.HubAccessRequests.FirstOrDefaultAsync(x => x.Id == requestId && x.TopicId == topicId, ct);
        if (r is null || r.Decision is not null) return HubCore.Fail<HubTopicDto>("invalid", "Someone already answered this request.");
        r.Decision = "declined"; r.DecidedById = me; r.DecidedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        // The requester never saw the topic, so the message doesn't name it.
        await core.NotifyAsync([r.UserId], "hub.access_declined", "Your request to join a private topic wasn't accepted",
            "Ask the person who shared the link if you still need it.", null, "normal", ct);
        await core.PushChangedAsync(topicId, ct, r.UserId);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
    }

    private async Task CloseRequestsAsync(Guid topicId, List<Guid> users, string decision, Guid me, DateTime now, CancellationToken ct)
    {
        foreach (var r in await db.HubAccessRequests.Where(x => x.TopicId == topicId && users.Contains(x.UserId) && x.Decision == null).ToListAsync(ct))
        { r.Decision = decision; r.DecidedById = me; r.DecidedAt = now; }
    }

    private static string Names(List<string> names) => names.Count switch
    {
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        <= 4 => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}",
        _ => $"{string.Join(", ", names.Take(3))} and {names.Count - 3} others",
    };
}
