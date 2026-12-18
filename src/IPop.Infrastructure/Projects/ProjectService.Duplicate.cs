using IPop.Application.Projects;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// The bulk "duplicate" action (theme B1): a copy of each selected task with its fields, owners and subtasks.
public sealed partial class ProjectService
{
    private const int MaxDuplicateRows = 600;

    /// Copies the selected tasks into the same group (a selected subtask is copied under its own parent) and
    /// returns how many copies were made. A copy starts "not started" (its light checklist items come along, unticked); the evidence block, time logged, comments,
    /// files, dependencies and the repeat rule stay with the original. Subtasks whose parent is also selected are copied with it.
    private async Task<int> DuplicateTasksAsync(Guid projectId, IReadOnlyList<ProjectTask> selected, Guid actorId, DateTime now,
        List<BulkSkippedDto> skipped, CancellationToken ct)
    {
        var chosen = selected.Select(t => t.Id).ToHashSet();
        var roots = new List<ProjectTask>();
        foreach (var t in selected)
        {
            if (t.ParentTaskId is { } p && chosen.Contains(p)) { skipped.Add(new(t.Id, "copied_with_parent")); continue; }
            roots.Add(t);
        }
        var rootIds = roots.Select(t => t.Id).ToList();
        var children = await db.ProjectTasks.AsNoTracking().Where(t => t.ParentTaskId != null && rootIds.Contains(t.ParentTaskId.Value))
            .OrderBy(t => t.SortOrder).ThenBy(t => t.CreatedAt).ToListAsync(ct);
        var sources = roots.Concat(children).ToList();
        if (sources.Count > MaxDuplicateRows) { skipped.AddRange(roots.Select(t => new BulkSkippedDto(t.Id, "too_many_to_copy"))); return 0; }
        var sourceIds = sources.Select(t => t.Id).ToList();
        var assignees = await db.ProjectTaskAssignees.AsNoTracking().Where(a => sourceIds.Contains(a.TaskId)).ToListAsync(ct);
        var values = await db.ProjectTaskFieldValues.AsNoTracking().Where(v => sourceIds.Contains(v.ProjectTaskId)).ToListAsync(ct);
        var checklist = await db.ProjectTaskChecklistItems.AsNoTracking().Where(i => sourceIds.Contains(i.TaskId)).ToListAsync(ct);

        var todo = await ResolveStatusAsync(projectId, "todo", null, null, ct);
        var nextSort = (await db.ProjectTasks.Where(t => t.ProjectId == projectId && t.Status == "todo" && t.ParentTaskId == null)
            .Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? 0) + 100;
        var copyOf = new Dictionary<Guid, Guid>();
        var checklistNext = new Dictionary<Guid, int>();

        ProjectTask Copy(ProjectTask s, Guid? parentId, int sort)
        {
            var id = copyOf[s.Id] = Guid.NewGuid();
            var title = parentId is null ? $"{s.Title} (copy)" : s.Title;
            var description = s.Description is null ? null : EvidenceBlock.Replace(s.Description, "").Trim();
            var copy = new ProjectTask
            {
                Id = id, ProjectId = projectId, GroupId = s.GroupId, ParentTaskId = parentId,
                Title = title.Length > 300 ? title[..300] : title,
                Description = string.IsNullOrEmpty(description) ? null : description,
                Status = "todo", StatusOptionId = todo.OptionId, Priority = s.Priority,
                StartDate = s.StartDate, DueDate = s.DueDate, DeadlineDate = s.DeadlineDate,
                ConstraintType = s.ConstraintType, ConstraintDate = s.ConstraintDate, EstimatedHours = s.EstimatedHours,
                SortOrder = sort, Tags = s.Tags,   // a copy does not repeat: IsRecurring / RecurrenceRule are not copied, so no second series starts
                CreatedById = actorId, CreatedAt = now, UpdatedAt = now
            };
            db.ProjectTasks.Add(copy);
            foreach (var a in assignees.Where(a => a.TaskId == s.Id))
                db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = id, UserId = a.UserId, AssignedAt = now });
            foreach (var v in values.Where(v => v.ProjectTaskId == s.Id))
                db.ProjectTaskFieldValues.Add(new ProjectTaskFieldValue
                    { Id = Guid.NewGuid(), ProjectTaskId = id, ProjectFieldId = v.ProjectFieldId, Value = v.Value, UpdatedAt = now });
            // The light checklist (theme B2) comes along, every item unticked like a not-started copy.
            foreach (var i in checklist.Where(i => i.TaskId == s.Id))
                db.ProjectTaskChecklistItems.Add(new ProjectTaskChecklistItem
                    { Id = Guid.NewGuid(), TaskId = id, Text = i.Text, IsDone = false, SortOrder = i.SortOrder, CreatedAt = now, CreatedById = actorId, UpdatedAt = now });
            db.ProjectTaskActivities.Add(new ProjectTaskActivity
                { Id = Guid.NewGuid(), TaskId = id, ActorId = actorId, Action = "duplicated", OldValue = s.Title, CreatedAt = now });
            return copy;
        }

        foreach (var r in roots)
        {
            // A subtask copied on its own goes right behind its siblings; a task goes to the end of "not started".
            int sort;
            if (r.ParentTaskId is { } parent)
            {
                sort = checklistNext.TryGetValue(parent, out var next) ? next : await NextChecklistSortAsync(parent, ct);
                checklistNext[parent] = sort + 100;
            }
            else { sort = nextSort; nextSort += 100; }
            Copy(r, r.ParentTaskId, sort);
            foreach (var c in children.Where(c => c.ParentTaskId == r.Id)) Copy(c, copyOf[r.Id], c.SortOrder);
        }
        return roots.Count;
    }

    private async Task<int> NextChecklistSortAsync(Guid parentId, CancellationToken ct) =>
        (await db.ProjectTasks.Where(t => t.ParentTaskId == parentId).Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? 0) + 100;
}
