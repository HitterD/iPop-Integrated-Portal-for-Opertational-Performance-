using System.Text.Json;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Projects;

/// Status sets (theme A2): the built-ins plus team sets. A team set is visible to its creator and to the people in
/// the creator's department; only the creator changes or deletes it. Everything is checked here, not in the UI.
public sealed class ProjectStatusSetService(IPopDbContext db, INotificationNeeds? needs = null, ILogger<ProjectStatusService>? log = null) : IProjectStatusSetService
{
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ProjectStatusSetDto>> ListAsync(Guid userId, CancellationToken ct)
    {
        var rows = await VisibleQuery(userId, await DepartmentOfAsync(userId, ct)).ToListAsync(ct);
        return await ToDtosAsync(rows.OrderByDescending(r => r.IsBuiltIn).ThenBy(r => r.SortOrder).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(), userId, ct);
    }

    public async Task<ProjectStatusSetDto?> GetVisibleAsync(Guid userId, Guid setId, CancellationToken ct)
    {
        var row = await VisibleQuery(userId, await DepartmentOfAsync(userId, ct)).FirstOrDefaultAsync(s => s.Id == setId, ct);
        return row is null ? null : (await ToDtosAsync([row], userId, ct))[0];
    }

    public async Task<StatusSetResult<ProjectStatusSetDto>> CreateAsync(Guid userId, SaveStatusSetRequest req, CancellationToken ct)
    {
        var (name, statuses, error) = Check(req);
        if (error is not null) return Fail<ProjectStatusSetDto>(error);
        if (await db.ProjectStatusSets.CountAsync(s => s.OwnerId == userId, ct) >= ProjectStatusSetCatalog.MaxPerOwner) return Fail<ProjectStatusSetDto>("too_many_sets");
        if (await NameTakenAsync(userId, name!, null, ct)) return Fail<ProjectStatusSetDto>("duplicate_name");
        var now = DateTime.UtcNow;
        var row = new ProjectStatusSet
        {
            Id = Guid.NewGuid(), Name = name!, OwnerId = userId, DepartmentId = await DepartmentOfAsync(userId, ct),
            StatusesJson = JsonSerializer.Serialize(statuses, Camel), CreatedAt = now, UpdatedAt = now,
        };
        db.ProjectStatusSets.Add(row);
        await db.SaveChangesAsync(ct);
        return new((await ToDtosAsync([row], userId, ct))[0], null);
    }

    public async Task<StatusSetResult<ProjectStatusSetDto>> UpdateAsync(Guid userId, Guid setId, SaveStatusSetRequest req, CancellationToken ct)
    {
        var (row, denied) = await LoadForChangeAsync(userId, setId, ct);
        if (row is null) return Fail<ProjectStatusSetDto>(denied!);
        // A partial request keeps what it leaves out, so a rename never has to resend the statuses.
        var (name, statuses, error) = Check(new SaveStatusSetRequest(req?.Name ?? row.Name,
            req?.Statuses ?? Read(row).Select(s => new SaveStatusOptionRequest(null, s.Label, s.Color, s.Stage)).ToList()));
        if (error is not null) return Fail<ProjectStatusSetDto>(error);
        if (await NameTakenAsync(userId, name!, setId, ct)) return Fail<ProjectStatusSetDto>("duplicate_name");
        row.Name = name!;
        row.StatusesJson = JsonSerializer.Serialize(statuses, Camel);
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new((await ToDtosAsync([row], userId, ct))[0], null);
    }

    public async Task<StatusSetResult<bool>> DeleteAsync(Guid userId, Guid setId, CancellationToken ct)
    {
        var (row, denied) = await LoadForChangeAsync(userId, setId, ct);
        if (row is null) return Fail<bool>(denied!);
        db.ProjectStatusSets.Remove(row);
        await db.SaveChangesAsync(ct);
        return new(true, null);
    }

    public async Task<ProjectStatusResult<IReadOnlyList<ProjectStatusOptionDto>>> ApplyAsync(Guid userId, Guid projectId, Guid setId, CancellationToken ct)
    {
        var statusService = new ProjectStatusService(db, needs, log);
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.IsActive, ct)) return new(null, "project_not_found");
        // Permission first (the save checks it too) so a non-manager never learns which sets exist.
        if (!await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId && (m.Role == "owner" || m.Role == "manager"), ct)) return new(null, "forbidden");
        var set = await GetVisibleAsync(userId, setId, ct);
        if (set is null) return new(null, "status_set_not_found");
        var current = await statusService.GetAsync(projectId, userId, ct);
        if (!current.Success) return new(null, current.Error);
        return await statusService.SaveAsync(projectId, userId, ProjectStatusSetPlan.Build(current.Data!, set.Statuses).Request, ct);
    }

    /// Adds the built-in sets that are missing and keeps the shipped definition current. Idempotent (fixed ids).
    public static async Task EnsureSeededAsync(IPopDbContext db, CancellationToken ct)
    {
        var ids = ProjectStatusSetCatalog.All.Select(b => b.Id).ToList();
        var existing = await db.ProjectStatusSets.Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var now = DateTime.UtcNow;
        foreach (var b in ProjectStatusSetCatalog.All)
        {
            var json = JsonSerializer.Serialize(b.Statuses, Camel);
            if (!existing.TryGetValue(b.Id, out var row))
                db.ProjectStatusSets.Add(new ProjectStatusSet { Id = b.Id, Name = b.Name, IsBuiltIn = true, SortOrder = b.SortOrder, StatusesJson = json, CreatedAt = now, UpdatedAt = now });
            else if (row.Name != b.Name || row.StatusesJson != json || row.SortOrder != b.SortOrder || !row.IsBuiltIn)
            {
                row.Name = b.Name; row.StatusesJson = json; row.SortOrder = b.SortOrder; row.IsBuiltIn = true; row.UpdatedAt = now;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<ProjectStatusSet> VisibleQuery(Guid userId, Guid? departmentId) =>
        db.ProjectStatusSets.Where(s => s.IsBuiltIn || s.OwnerId == userId || (departmentId != null && s.DepartmentId == departmentId));

    private Task<Guid?> DepartmentOfAsync(Guid userId, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DepartmentId).FirstOrDefaultAsync(ct);

    private Task<bool> NameTakenAsync(Guid userId, string name, Guid? exceptId, CancellationToken ct) =>
        db.ProjectStatusSets.AnyAsync(s => s.OwnerId == userId && s.Id != exceptId && s.Name.ToLower() == name.ToLower(), ct);

    /// Built-in = "built_in"; someone else's visible or hidden set = "forbidden" / "not_found".
    private async Task<(ProjectStatusSet? Row, string? Error)> LoadForChangeAsync(Guid userId, Guid setId, CancellationToken ct)
    {
        var row = await VisibleQuery(userId, await DepartmentOfAsync(userId, ct)).FirstOrDefaultAsync(s => s.Id == setId, ct);
        if (row is null) return (null, "not_found");
        if (row.IsBuiltIn) return (null, "built_in");
        return row.OwnerId == userId ? (row, null) : (null, "forbidden");
    }

    private static (string? Name, IReadOnlyList<ProjectStatusSetItemDto>? Statuses, string? Error) Check(SaveStatusSetRequest? req)
    {
        var name = req?.Name?.Trim() ?? "";
        if (name.Length is 0 or > ProjectStatusSetCatalog.MaxNameLength) return (null, null, "invalid_name");
        var (rows, error) = ProjectStatusRules.Validate(req?.Statuses);
        if (error is not null) return (null, null, error);
        return (name, rows!.Select(r => new ProjectStatusSetItemDto(r.Label, r.Color, r.Stage)).ToList(), null);
    }

    private static List<ProjectStatusSetItemDto> Read(ProjectStatusSet row)
    {
        try { return JsonSerializer.Deserialize<List<ProjectStatusSetItemDto>>(row.StatusesJson, Camel) ?? []; }
        catch (JsonException) { return []; }
    }

    private async Task<IReadOnlyList<ProjectStatusSetDto>> ToDtosAsync(IReadOnlyList<ProjectStatusSet> rows, Guid userId, CancellationToken ct)
    {
        var ownerIds = rows.Where(r => r.OwnerId != null).Select(r => r.OwnerId!.Value).Distinct().ToList();
        var deptIds = rows.Where(r => r.DepartmentId != null).Select(r => r.DepartmentId!.Value).Distinct().ToList();
        var owners = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
        var depts = await db.Departments.AsNoTracking().Where(d => deptIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
        return rows.Select(r => new ProjectStatusSetDto(r.Id, r.Name, r.IsBuiltIn, !r.IsBuiltIn && r.OwnerId == userId, r.OwnerId,
            r.OwnerId is { } o ? owners.GetValueOrDefault(o) : null,
            r.DepartmentId is { } d ? depts.GetValueOrDefault(d) : null, Read(r))).ToList();
    }

    private static StatusSetResult<T> Fail<T>(string code) => new(default, code);
}
