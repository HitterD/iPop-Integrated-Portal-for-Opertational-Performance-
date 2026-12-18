namespace IPop.Core.Entities;

/// A reusable set of project statuses (theme A2). Built-ins (Simple, Standard, Approval) are global and read-only;
/// a team set is made by one person and is visible to that person and to everyone in the department they were in
/// when they saved it. Applying a set copies its statuses into the project, so later edits or a delete never
/// touch projects that already use it.
public class ProjectStatusSet
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    /// Creator; null for built-ins. Only the creator may rename, change or delete a team set.
    public Guid? OwnerId { get; set; }
    /// The creator's department at save time; null for built-ins (or a creator without one: then only they see it).
    public Guid? DepartmentId { get; set; }
    public bool IsBuiltIn { get; set; }
    /// Built-ins list first in their own order, team sets after (100).
    public int SortOrder { get; set; } = 100;
    /// JSON [{label,color,stage}] in display order; same vocabulary as <see cref="ProjectStatusOption"/>.
    public required string StatusesJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public User? Owner { get; set; }
    public Department? Department { get; set; }
}
