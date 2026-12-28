using IPop.Application.Hub;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// Mark as solved (the starter or someone who was asked; at least one resolution point), its Undo, and Reopen
/// (any member, reason required and shown in the timeline). The resolution is never cleared.
public sealed partial class HubResolutionService
{
    private static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(2);

    public async Task<HubResult<HubTopicDto>> SolveAsync(Guid me, Guid topicId, HubSolveRequest req, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not null) return HubCore.Fail<HubTopicDto>("solved", "This topic is already solved.");
        if (!await core.CanSolveAsync(me, topic, ct))
            return HubCore.Fail<HubTopicDto>("forbidden", "Only the person who started the topic, or someone who was asked, can mark it as solved.");
        var points = await db.HubResolutionPoints.Where(p => p.TopicId == topicId && p.DeletedAt == null).ToListAsync(ct);
        if (points.Count == 0) return HubCore.Fail<HubTopicDto>("rule", "Add one resolution point first.");

        // Optional: tasks for action items without one. If Projects refuses one, nothing is marked solved.
        var now = DateTime.UtcNow;
        var made = 0;
        if (req.TaskProjectId is { } projectId)
            foreach (var point in points.Where(p => p.Kind == HubPointKinds.Action && (p.TaskId == null || p.TaskId == Creating)).OrderBy(p => p.Position).ToList())
            {
                var (ok, message) = await MakeTaskAsync(me, topic, point, projectId, ct);
                if (!ok && message == "A task is already being created for this action item.") continue;   // someone else is on it
                if (!ok) return HubCore.Fail<HubTopicDto>("invalid", message!);
                Log(topicId, point.Id, me, now, "task", $"created a task in Projects for “{Quote(point.Text)}”", null);
                made++;
            }
        if (req.Agree && !await db.HubAgreements.AnyAsync(a => a.TopicId == topicId && a.UserId == me, ct))
            db.HubAgreements.Add(new Core.Entities.HubAgreement { TopicId = topicId, UserId = me, At = now });

        topic.SolvedAt = now;
        topic.SolvedById = me;
        topic.LastActivityAt = now;
        topic.UpdatedAt = now;
        var name = await core.NameAsync(me, ct);
        core.AddSystem(topicId, "solved", $"{name} marked the topic as solved" + (made > 0 ? $" · {made} task{(made > 1 ? "s" : "")} added to Projects" : ""), now);
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        await core.CloseNeedsAsync(topicId);

        var others = (await core.MemberIdsAsync(topicId, ct)).Where(id => id != me).ToList();
        var first = points.OrderBy(p => p.Position).First();
        await core.NotifyAsync(others, "hub.solved", $"Solved: {topic.Title}", HubCore.Preview(first.Text), topicId, "normal", ct);
        await core.PushChangedAsync(topicId, ct);
        await core.PushBadgeAsync(others.Append(me), ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }

    public async Task<HubResult<HubTopicDto>> UndoSolveAsync(Guid me, Guid topicId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not { } at || topic.SolvedById != me || DateTime.UtcNow - at > UndoWindow)
            return HubCore.Fail<HubTopicDto>("invalid", "It's too late to undo. Reopen the topic with a reason instead.");
        var line = await db.HubPosts.Where(p => p.TopicId == topicId && p.Kind == "system" && p.Event == "solved")
            .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync(ct);
        if (line is not null) db.HubPosts.Remove(line);
        topic.SolvedAt = null;
        topic.SolvedById = null;
        topic.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        await core.PushBadgeAsync(await core.MemberIdsAsync(topicId, ct), ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
    }

    public async Task<HubResult<HubTopicDto>> ReopenAsync(Guid me, Guid topicId, HubReopenRequest req, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is null) return HubCore.Fail<HubTopicDto>("invalid", "This topic is still open.");
        var reason = (req.Reason ?? "").Trim();
        if (reason.Length < 3) return HubCore.Fail<HubTopicDto>("invalid", "Say briefly what changed.");
        if (reason.Length > HubEvents.ReasonMax) reason = reason[..HubEvents.ReasonMax];
        var now = DateTime.UtcNow;
        topic.SolvedAt = null;
        topic.SolvedById = null;
        topic.LastActivityAt = now;
        topic.UpdatedAt = now;
        var name = await core.NameAsync(me, ct);
        core.AddSystem(topicId, "reopened", $"{name} reopened the topic", now, reason);
        await core.TouchReadAsync(me, topicId, now, ct);
        await db.SaveChangesAsync(ct);
        var others = (await core.MemberIdsAsync(topicId, ct)).Where(id => id != me).ToList();
        await core.NotifyAsync(others, "hub.reopened", $"Reopened: {topic.Title}", $"{name}: {HubCore.Preview(reason)}", topicId, "normal", ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, now, ct));
    }
}
