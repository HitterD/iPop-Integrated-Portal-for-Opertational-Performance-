namespace IPop.Application.Projects;

/// A line of a task's light checklist (theme B2). Not a subtask: no owner, status or due date, and it never counts
/// toward the task's progress. People are not part of it, so nothing here is masked by the NIK privacy filter.
public record ChecklistItemDto(Guid Id, Guid TaskId, string Text, bool IsDone, int SortOrder);

public record AddChecklistItemRequest(string? Text);

/// Change the text, the tick, or both; a field left null stays as it is.
public record UpdateChecklistItemRequest(string? Text, bool? IsDone);

/// The full, ordered list of the task's items (same contract as the subtask order).
public record ReorderChecklistRequest(IReadOnlyList<Guid>? Ids);

/// "Make subtask" answer: the id of the new subtask (the item is gone).
public record MakeSubtaskResultDto(Guid SubtaskId);

/// Error codes: "task_not_found", "item_not_found", "forbidden", "invalid_text", "too_many_items", "invalid_order",
/// "not_top_level" (only a task that is not itself a subtask has a checklist).
public record ChecklistResult<T>(T? Value, string? Error)
{
    public bool Success => Error is null;
}

public interface IProjectChecklistItems
{
    public const int MaxItems = 100;
    public const int MaxTextLength = 300;

    /// The items in order, or null when the task does not exist or the caller cannot see its project.
    Task<IReadOnlyList<ChecklistItemDto>?> ListAsync(Guid userId, Guid taskId, CancellationToken ct);
    Task<ChecklistResult<ChecklistItemDto>> AddAsync(Guid actorId, Guid taskId, string? text, CancellationToken ct);
    Task<ChecklistResult<ChecklistItemDto>> UpdateAsync(Guid actorId, Guid taskId, Guid itemId, UpdateChecklistItemRequest req, CancellationToken ct);
    Task<ChecklistResult<bool>> DeleteAsync(Guid actorId, Guid taskId, Guid itemId, CancellationToken ct);
    /// <paramref name="orderedIds"/> must list every item of the task exactly once; a stale list is refused.
    Task<ChecklistResult<bool>> ReorderAsync(Guid actorId, Guid taskId, IReadOnlyList<Guid> orderedIds, CancellationToken ct);
    /// One step, one transaction: a subtask with the item's text is created under the task (not started, no owner;
    /// "done" when the item was ticked) and the item is removed. If anything fails the item stays.
    Task<ChecklistResult<MakeSubtaskResultDto>> MakeSubtaskAsync(Guid actorId, Guid taskId, Guid itemId, CancellationToken ct);
}
