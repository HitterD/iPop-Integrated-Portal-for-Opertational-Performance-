using IPop.Application.Projects;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// Checklist items are subtasks. Rename and delete reuse UpdateTaskAsync / DeleteTaskAsync; only the order
/// needs its own call, because it changes several rows at once and must be all-or-nothing.
public sealed partial class ProjectService
{
    /// Sets the order of a task's live checklist items. <paramref name="orderedIds"/> must list every live item of the
    /// parent exactly once (a stale client list is refused so a concurrent add or delete is never silently reshuffled).
    /// Ids are numbered in steps of 100 across all statuses, so a done item keeps its place.
    public async Task<MemberResultDto> ReorderSubtasksAsync(Guid actorId, Guid parentTaskId, IReadOnlyList<Guid> orderedIds, CancellationToken ct)
    {
        var parent = await db.ProjectTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == parentTaskId, ct);
        if (parent is null) return new MemberResultDto(false, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, parent.ProjectId, ct)) return new MemberResultDto(false, "forbidden");

        var items = await db.ProjectTasks.Where(t => t.ParentTaskId == parentTaskId).ToListAsync(ct);
        if (orderedIds.Count != items.Count || orderedIds.Distinct().Count() != orderedIds.Count
            || items.Select(i => i.Id).Except(orderedIds).Any())
            return new MemberResultDto(false, "invalid_order");

        var byId = items.ToDictionary(i => i.Id);
        var now = DateTime.UtcNow;
        var changed = false;
        for (var i = 0; i < orderedIds.Count; i++)
        {
            var item = byId[orderedIds[i]];
            var order = (i + 1) * 100;
            if (item.SortOrder == order) continue;
            item.SortOrder = order;
            item.UpdatedAt = now;
            changed = true;
        }
        if (changed) await db.SaveChangesAsync(ct);
        return new MemberResultDto(true, null);
    }
}
