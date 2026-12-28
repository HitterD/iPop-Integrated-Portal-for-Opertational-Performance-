namespace IPop.Application.Projects;

/// One status inside a set: same vocabulary as a project status (stage = todo | doing | review | done).
public record ProjectStatusSetItemDto(string Label, string Color, string Stage);

/// A status set in the New project picker and the Statuses modal. Mine = the caller made it, so only they may
/// change or delete it. People are keyed by user id plus name and department; never NIK or job title.
public record ProjectStatusSetDto(Guid Id, string Name, bool IsBuiltIn, bool Mine, Guid? OwnerId, string? CreatedByName,
    string? DepartmentName, IReadOnlyList<ProjectStatusSetItemDto> Statuses);

/// Save a set. Statuses use the same row shape and rules as PUT /statuses (Id is ignored).
public record SaveStatusSetRequest(string? Name, IReadOnlyList<SaveStatusOptionRequest>? Statuses);

public record ApplyStatusSetRequest(Guid SetId);

/// Error codes: "not_found", "forbidden", "invalid_name", "duplicate_name", "too_many_sets", "built_in",
/// plus the status codes of PUT /statuses (invalid_label, invalid_color, invalid_stage, duplicate_label,
/// stage_required, too_many) and "project_not_found".
public record StatusSetResult<T>(T? Value, string? Error)
{
    public bool Success => Error is null;
}

public interface IProjectStatusSetService
{
    /// Built-ins, the caller's own sets, and team sets of the caller's department.
    Task<IReadOnlyList<ProjectStatusSetDto>> ListAsync(Guid userId, CancellationToken ct);
    /// The set when the caller may use it, else null (a hidden set looks like a missing one).
    Task<ProjectStatusSetDto?> GetVisibleAsync(Guid userId, Guid setId, CancellationToken ct);
    Task<StatusSetResult<ProjectStatusSetDto>> CreateAsync(Guid userId, SaveStatusSetRequest req, CancellationToken ct);
    /// Creator only; built-ins never.
    Task<StatusSetResult<ProjectStatusSetDto>> UpdateAsync(Guid userId, Guid setId, SaveStatusSetRequest req, CancellationToken ct);
    /// Creator only; built-ins never. Projects that already use the set keep their statuses.
    Task<StatusSetResult<bool>> DeleteAsync(Guid userId, Guid setId, CancellationToken ct);
    /// Project owner/manager applies a visible set through the same save as PUT /statuses (same validation);
    /// tasks of statuses that go away are matched to the closest status of their group.
    Task<ProjectStatusResult<IReadOnlyList<ProjectStatusOptionDto>>> ApplyAsync(Guid userId, Guid projectId, Guid setId, CancellationToken ct);
}
