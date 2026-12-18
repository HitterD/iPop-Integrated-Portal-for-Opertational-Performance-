namespace IPop.Core.Entities;

/// One line of a task's light checklist (theme B2): a checkbox and some text, nothing else. It has no owner,
/// status or due date and never counts toward the task's progress; "Make subtask" turns it into a real subtask
/// (a child <see cref="ProjectTask"/>). Subtasks themselves are still <see cref="ProjectTask.ParentTaskId"/> rows.
public class ProjectTaskChecklistItem
{
    public Guid Id { get; set; }
    public Guid TaskId { get; set; }
    public required string Text { get; set; }
    public bool IsDone { get; set; }
    /// Order inside the task, numbered in steps of 100.
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; }
    /// Who added it; null when that user was deleted.
    public Guid? CreatedById { get; set; }
    public DateTime UpdatedAt { get; set; }

    public ProjectTask Task { get; set; } = default!;
    public User? CreatedBy { get; set; }
}
