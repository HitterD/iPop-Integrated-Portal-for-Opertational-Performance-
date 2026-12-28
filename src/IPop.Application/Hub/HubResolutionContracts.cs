namespace IPop.Application.Hub;

/// The resolution pinned at the top of a topic (BIGIS 68): Decision / Action item / Note points that every member
/// can add and edit, with a history. Mark as solved needs at least one point.
public static class HubPointKinds
{
    public const string Decision = "dec";
    public const string Action = "act";
    public const string Note = "note";
    public static readonly IReadOnlyList<string> All = [Decision, Action, Note];

    public static string Label(string kind) => kind switch { Decision => "Decision", Action => "Action", _ => "Note" };
}

public sealed record HubPointDto(Guid Id, string Kind, string Text, HubPersonDto? Pic, DateTime? DueDate,
    Guid? TaskId, Guid? ProjectId, string? TaskLabel, Guid? SourcePostId, string? Source, HubPersonDto By, DateTime UpdatedAt);

public sealed record HubChangeDto(Guid Id, Guid PointId, HubPersonDto By, DateTime At, string Action, string Summary, bool CanRestore);

public sealed record HubResolutionDto(IReadOnlyList<HubPointDto> Points, IReadOnlyList<HubPersonDto> Agreed,
    HubChangeDto? LastChange, IReadOnlyList<HubChangeDto> History)
{
    public static readonly HubResolutionDto Empty = new([], [], null, []);
}

/// Add or edit a point. Expected = the UpdatedAt the editor started from: a newer one means someone else saved first.
public sealed record HubPointRequest(string? Kind, string? Text, Guid? PicUserId, DateTime? DueDate, Guid? SourcePostId = null, DateTime? Expected = null);
public sealed record HubTaskRequest(Guid ProjectId);
public sealed record HubSolveRequest(bool Agree, Guid? TaskProjectId);
public sealed record HubReopenRequest(string? Reason);
public sealed record HubProjectOptionDto(Guid Id, string Name, string? Color);

/// Live "Rina is editing" on a point; Editing=false when they stop.
public sealed record HubEditingDto(Guid TopicId, Guid PointId, Guid UserId, string Name, bool Editing);

public interface IHubResolutionService
{
    Task<HubResult<HubTopicDto>> AddPointAsync(Guid me, Guid topicId, HubPointRequest req, CancellationToken ct);
    Task<HubResult<HubTopicDto>> EditPointAsync(Guid me, Guid topicId, Guid pointId, HubPointRequest req, CancellationToken ct);
    Task<HubResult<HubTopicDto>> RemovePointAsync(Guid me, Guid topicId, Guid pointId, CancellationToken ct);
    /// Puts a point back the way it was before one history entry.
    Task<HubResult<HubTopicDto>> RestoreAsync(Guid me, Guid topicId, Guid changeId, CancellationToken ct);
    Task<HubResult<HubTopicDto>> AgreeAsync(Guid me, Guid topicId, bool agree, CancellationToken ct);
    Task<HubResult<bool>> EditingAsync(Guid me, Guid topicId, Guid pointId, bool editing, CancellationToken ct);
    /// "Create task": the action item becomes a Projects task for its PIC (one click, manual).
    Task<HubResult<HubTopicDto>> CreateTaskAsync(Guid me, Guid topicId, Guid pointId, Guid projectId, CancellationToken ct);
    /// The starter or someone who was asked; needs at least one resolution point.
    Task<HubResult<HubTopicDto>> SolveAsync(Guid me, Guid topicId, HubSolveRequest req, CancellationToken ct);
    /// The toast's Undo, right after Mark as solved (the person who solved it, within a few minutes).
    Task<HubResult<HubTopicDto>> UndoSolveAsync(Guid me, Guid topicId, CancellationToken ct);
    /// Any member, with a reason shown in the timeline. The resolution stays.
    Task<HubResult<HubTopicDto>> ReopenAsync(Guid me, Guid topicId, HubReopenRequest req, CancellationToken ct);
}
