using System.Text.Json;
using IPop.Application;
using IPop.Application.Hub;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Hub;

/// The resolution pinned at the top of a topic (BIGIS 68): points any member adds and edits inline, with a history
/// that can restore an earlier version, "X is editing" presence, "Agree" (information only) and "Create task".
/// Solving and reopening live in HubResolutionService.Solve.cs.
public sealed partial class HubResolutionService(IPopDbContext db, HubCore core, HubTopicBuilder builder,
    IPop.Application.Projects.IProjectService projects) : IHubResolutionService
{
    /// The task lives in Projects, where people outside the topic can read it: never the topic's title or content.
    public const string TaskDescription = "From a private Hub topic.";
    /// While a task is being made for a point, TaskId holds this marker so a second click can't make another.
    internal static readonly Guid Creating = Guid.Empty;
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(2);

    private sealed record Snapshot(string Kind, string Text, Guid? PicUserId, DateTime? DueDate, bool Deleted);

    public async Task<HubResult<HubTopicDto>> AddPointAsync(Guid me, Guid topicId, HubPointRequest req, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not null) return HubCore.Fail<HubTopicDto>("solved", "This topic is solved. Reopen it to change the resolution.");
        var (kind, text, pic, due, error) = await ValidateAsync(topicId, req, ct);
        if (error is not null) return HubCore.Fail<HubTopicDto>("invalid", error);
        Guid? source = null;
        if (req.SourcePostId is { } sp && await db.HubPosts.AnyAsync(p => p.Id == sp && p.TopicId == topicId && p.Kind != "system" && p.DeletedAt == null, ct))
            source = sp;
        var now = DateTime.UtcNow;
        var position = (await db.HubResolutionPoints.Where(p => p.TopicId == topicId).MaxAsync(p => (int?)p.Position, ct) ?? -1) + 1;
        var point = new HubResolutionPoint
        {
            Id = Guid.NewGuid(), TopicId = topicId, Kind = kind, Text = text, PicUserId = pic, DueDate = due, SourcePostId = source,
            Position = position, CreatedById = me, CreatedAt = now, UpdatedById = me, UpdatedAt = now,
        };
        db.HubResolutionPoints.Add(point);
        var what = kind switch { HubPointKinds.Decision => "a decision", HubPointKinds.Action => "an action item", _ => "a note" };
        Log(topicId, point.Id, me, now, "added", source is null ? $"added {what}: “{Quote(text)}”" : $"added {what} from a reply: “{Quote(text)}”", null);
        return await SavedAsync(me, topic, now, ct);
    }

    public async Task<HubResult<HubTopicDto>> EditPointAsync(Guid me, Guid topicId, Guid pointId, HubPointRequest req, CancellationToken ct)
    {
        var (topic, point, fail) = await OpenPointAsync(me, topicId, pointId, ct);
        if (fail is not null) return fail;
        if (req.Expected is not { } exp)
            return HubCore.Fail<HubTopicDto>("invalid", "Reload the topic and edit the point again (the version you started from is missing).");
        if (Math.Abs((point!.UpdatedAt - exp).TotalMilliseconds) > 1)
            return HubCore.Fail<HubTopicDto>("conflict", $"{await core.NameAsync(point.UpdatedById, ct)} changed this point while you were editing. Check the latest text and try again.");
        var (kind, text, pic, due, error) = await ValidateAsync(topicId, req, ct);
        if (error is not null) return HubCore.Fail<HubTopicDto>("invalid", error);
        var before = Snap(point!);
        var changes = new List<string>();
        if (point!.Kind != kind) changes.Add($"made it {Article(kind)}");
        if (point.Text != text) changes.Add("changed the text");
        if (point.PicUserId != pic) changes.Add(pic is { } p ? $"made {await core.NameAsync(p, ct)} the PIC" : "removed the PIC");
        if (point.DueDate != due) changes.Add(due is { } d ? point.DueDate is { } was ? $"changed the due date from {was:ddd d MMM} to {d:ddd d MMM}" : $"set the due date to {d:ddd d MMM}" : "removed the due date");
        if (changes.Count == 0) return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
        var now = DateTime.UtcNow;
        point.Kind = kind; point.Text = text; point.PicUserId = pic; point.DueDate = due;
        point.UpdatedById = me; point.UpdatedAt = now;
        Log(topicId, point.Id, me, now, "edited", $"edited “{Quote(text)}”: {string.Join(", ", changes)}", before);
        return await SavedAsync(me, topic!, now, ct);
    }

    public async Task<HubResult<HubTopicDto>> RemovePointAsync(Guid me, Guid topicId, Guid pointId, CancellationToken ct)
    {
        var (topic, point, fail) = await OpenPointAsync(me, topicId, pointId, ct);
        if (fail is not null) return fail;
        var now = DateTime.UtcNow;
        var before = Snap(point!);
        point!.DeletedAt = now; point.UpdatedById = me; point.UpdatedAt = now;
        Log(topicId, point.Id, me, now, "removed", $"removed “{Quote(point.Text)}”", before);
        return await SavedAsync(me, topic!, now, ct);
    }

    public async Task<HubResult<HubTopicDto>> RestoreAsync(Guid me, Guid topicId, Guid changeId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        if (topic.SolvedAt is not null) return HubCore.Fail<HubTopicDto>("solved", "This topic is solved. Reopen it to change the resolution.");
        var change = await db.HubResolutionChanges.AsNoTracking().FirstOrDefaultAsync(c => c.Id == changeId && c.TopicId == topicId, ct);
        if (change?.Before is null) return HubCore.Fail<HubTopicDto>("invalid", "There is no earlier version to restore here.");
        var snap = JsonSerializer.Deserialize<Snapshot>(change.Before)!;
        var point = await db.HubResolutionPoints.FirstOrDefaultAsync(p => p.Id == change.PointId && p.TopicId == topicId, ct);
        if (point is null) return HubCore.Fail<HubTopicDto>("invalid", "That point isn't there any more.");
        var now = DateTime.UtcNow;
        var before = Snap(point);
        point.Kind = snap.Kind; point.Text = snap.Text; point.DueDate = snap.DueDate;
        // The PIC of the old version may have left or been removed since: then the point comes back without one.
        point.PicUserId = snap.PicUserId is { } pic && await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == pic, ct) ? pic : null;
        point.DeletedAt = snap.Deleted ? now : null;
        point.UpdatedById = me; point.UpdatedAt = now;
        Log(topicId, point.Id, me, now, "restored", $"restored an earlier version of “{Quote(point.Text)}”", before);
        return await SavedAsync(me, topic, now, ct);
    }

    public async Task<HubResult<HubTopicDto>> AgreeAsync(Guid me, Guid topicId, bool agree, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        var row = await db.HubAgreements.FirstOrDefaultAsync(a => a.TopicId == topicId && a.UserId == me, ct);
        if (agree && row is null) db.HubAgreements.Add(new HubAgreement { TopicId = topicId, UserId = me, At = DateTime.UtcNow });
        if (!agree && row is not null) db.HubAgreements.Remove(row);
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topicId, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topicId, DateTime.UtcNow, ct));
    }

    /// Not stored: a live hint to the other members, renewed by the editor while the box is open.
    public async Task<HubResult<bool>> EditingAsync(Guid me, Guid topicId, Guid pointId, bool editing, CancellationToken ct)
    {
        if (await core.MemberTopicAsync(me, topicId, ct) is null) return HubCore.NotFound<bool>();
        var name = PersonName.Short(await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.Name).FirstOrDefaultAsync(ct));
        await core.PushToMembersAsync(topicId, HubEvents.Editing, new HubEditingDto(topicId, pointId, me, name, editing), ct);
        return HubResult<bool>.Ok(true);
    }

    public async Task<HubResult<HubTopicDto>> CreateTaskAsync(Guid me, Guid topicId, Guid pointId, Guid projectId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return HubCore.NotFound<HubTopicDto>();
        var point = await db.HubResolutionPoints.FirstOrDefaultAsync(p => p.Id == pointId && p.TopicId == topicId && p.DeletedAt == null, ct);
        if (point is null || point.Kind != HubPointKinds.Action) return HubCore.Fail<HubTopicDto>("invalid", "Only an action item can become a task.");
        if (point.TaskId is { } has && has != Creating) return HubCore.Fail<HubTopicDto>("invalid", "This action item already has a task.");
        var (ok, message) = await MakeTaskAsync(me, topic, point, projectId, ct);
        if (!ok) return HubCore.Fail<HubTopicDto>("invalid", message!);
        var now = DateTime.UtcNow;
        Log(topicId, point.Id, me, now, "task", $"created a task in Projects for “{Quote(point.Text)}”", null);
        var result = await SavedAsync(me, topic, now, ct);
        return message is null || !result.Success ? result : result with { Message = message };
    }

    /// Creates the Projects task for an action item and assigns its PIC. (false, why) when Projects refuses;
    /// (true, note) when the task exists but the PIC couldn't be assigned (not a member of that project).
    private async Task<(bool Ok, string? Message)> MakeTaskAsync(Guid me, HubTopic topic, HubResolutionPoint point, Guid projectId, CancellationToken ct)
    {
        // Claim the point in one UPDATE first: two clicks at once (or two servers) can't both make a task.
        var now = DateTime.UtcNow;
        var stale = now - ClaimTimeout;
        var claimed = await db.HubResolutionPoints
            .Where(p => p.Id == point.Id && p.DeletedAt == null && (p.TaskId == null || (p.TaskId == Creating && p.UpdatedAt < stale)))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.TaskId, (Guid?)Creating).SetProperty(p => p.UpdatedAt, now), ct);
        if (claimed != 1) return (false, "A task is already being created for this action item.");
        var title = HubMentions.Plain(point.Text).Trim();
        if (title.Length > 300) title = title[..300];
        var created = await projects.CreateTaskAsync(me, new IPop.Application.Projects.CreateTaskRequest(projectId, null, title,
            TaskDescription, "todo", null, null, point.DueDate?.Date, null, null, "hub"), ct);
        if (!created.Success)
        {
            await db.HubResolutionPoints.Where(p => p.Id == point.Id && p.TaskId == Creating)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.TaskId, (Guid?)null), ct);
            return (false, created.Error switch
            {
                "forbidden" => "You can't add tasks to that project.",
                "not_found" => "That project wasn't found.",
                _ => $"Projects didn't accept the task: {created.Error}",
            });
        }
        point.TaskId = created.Task!.Id;
        point.UpdatedAt = now;
        point.ProjectId = projectId;
        string? note = null;
        if (point.PicUserId is { } pic)
        {
            var assigned = await projects.AssignUserAsync(me, created.Task.Id, pic, null, ct);
            if (!assigned.Success) note = $"The task was created, but {await core.NameAsync(pic, ct)} isn't in that project, so it has no assignee yet.";
        }
        // Only the project's own people (and those who see every project) hear it, with the project id alone: nothing says it came from the Hub.
        try { await IPop.Infrastructure.Projects.ProjectAudience.PushChangedAsync(db, core.Realtime, projectId, ct: ct); } catch { /* advisory */ }
        return (true, note);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<(HubTopic? Topic, HubResolutionPoint? Point, HubResult<HubTopicDto>? Fail)> OpenPointAsync(Guid me, Guid topicId, Guid pointId, CancellationToken ct)
    {
        var topic = await core.MemberTopicAsync(me, topicId, ct);
        if (topic is null) return (null, null, HubCore.NotFound<HubTopicDto>());
        if (topic.SolvedAt is not null) return (null, null, HubCore.Fail<HubTopicDto>("solved", "This topic is solved. Reopen it to change the resolution."));
        var point = await db.HubResolutionPoints.FirstOrDefaultAsync(p => p.Id == pointId && p.TopicId == topicId && p.DeletedAt == null, ct);
        return point is null ? (null, null, HubCore.Fail<HubTopicDto>("invalid", "That point isn't there any more.")) : (topic, point, null);
    }

    private async Task<(string Kind, string Text, Guid? Pic, DateTime? Due, string? Error)> ValidateAsync(Guid topicId, HubPointRequest req, CancellationToken ct)
    {
        var kind = HubPointKinds.All.Contains(req.Kind ?? "") ? req.Kind! : HubPointKinds.Note;
        var text = (await core.CanonicalMentionsAsync((req.Text ?? "").Trim(), ct)).Trim();
        if (text.Length < 2) return (kind, text, null, null, "Write the point first.");
        if (text.Length > HubEvents.PointMax) text = text[..HubEvents.PointMax];
        Guid? pic = kind == HubPointKinds.Action ? req.PicUserId : null;
        if (pic is { } p && !await db.HubMembers.AnyAsync(m => m.TopicId == topicId && m.UserId == p, ct))
            return (kind, text, null, null, "The PIC must be someone in this topic.");
        DateTime? due = kind == HubPointKinds.Action && req.DueDate is { } d ? DateTime.SpecifyKind(d.Date, DateTimeKind.Utc) : null;
        return (kind, text, pic, due, null);
    }

    private void Log(Guid topicId, Guid pointId, Guid me, DateTime now, string action, string summary, Snapshot? before) =>
        db.HubResolutionChanges.Add(new HubResolutionChange
        {
            Id = Guid.NewGuid(), TopicId = topicId, PointId = pointId, UserId = me, At = now, Action = action,
            Summary = summary.Length > 400 ? summary[..399] + "…" : summary,
            Before = before is null ? null : JsonSerializer.Serialize(before),
        });

    private async Task<HubResult<HubTopicDto>> SavedAsync(Guid me, HubTopic topic, DateTime now, CancellationToken ct)
    {
        topic.UpdatedAt = now;
        await core.TouchReadAsync(me, topic.Id, now, ct);
        await db.SaveChangesAsync(ct);
        await core.PushChangedAsync(topic.Id, ct);
        return HubResult<HubTopicDto>.Ok(await builder.BuildAsync(me, topic.Id, now, ct));
    }

    private static Snapshot Snap(HubResolutionPoint p) => new(p.Kind, p.Text, p.PicUserId, p.DueDate, p.DeletedAt is not null);

    private static string Quote(string text)
    {
        var one = string.Join(' ', HubMentions.Plain(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= 60 ? one : one[..57] + "…";
    }

    private static string Article(string kind) => kind switch { HubPointKinds.Decision => "a decision", HubPointKinds.Action => "an action item", _ => "a note" };
}
