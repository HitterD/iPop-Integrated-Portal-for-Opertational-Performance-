using IPop.Application.Projects;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// The light checklist of a task (theme B2): checkbox lines with no owner, status or due date, kept apart from the
/// subtasks (child tasks). Items never touch the task's progress. Writing follows the task rules: project owner,
/// manager and member may write, a Viewer may not, and an item must belong to the task in the URL.
public sealed partial class ProjectService : IProjectChecklistItems
{
    private sealed record ChecklistHost(Guid ProjectId, Guid GroupId, Guid? ParentTaskId);

    private Task<ChecklistHost?> ChecklistHostAsync(Guid taskId, CancellationToken ct) =>
        db.ProjectTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new ChecklistHost(t.ProjectId, t.GroupId, t.ParentTaskId)).FirstOrDefaultAsync(ct);

    private static ChecklistItemDto ToDto(ProjectTaskChecklistItem i) => new(i.Id, i.TaskId, i.Text, i.IsDone, i.SortOrder);

    private static string? CleanText(string? text)
    {
        var t = text?.Trim();
        return string.IsNullOrEmpty(t) || t.Length > IProjectChecklistItems.MaxTextLength ? null : t;
    }

    public async Task<IReadOnlyList<ChecklistItemDto>?> ListAsync(Guid userId, Guid taskId, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null || !await CanViewAsync(host.ProjectId, userId, ct)) return null;
        return (await db.ProjectTaskChecklistItems.AsNoTracking().Where(i => i.TaskId == taskId)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.CreatedAt).ToListAsync(ct)).Select(ToDto).ToList();
    }

    public async Task<ChecklistResult<ChecklistItemDto>> AddAsync(Guid actorId, Guid taskId, string? text, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null) return new(null, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, host.ProjectId, ct)) return new(null, "forbidden");
        if (host.ParentTaskId is not null) return new(null, "not_top_level");
        var clean = CleanText(text);
        if (clean is null) return new(null, "invalid_text");
        var count = await db.ProjectTaskChecklistItems.CountAsync(i => i.TaskId == taskId, ct);
        if (count >= IProjectChecklistItems.MaxItems) return new(null, "too_many_items");

        var now = DateTime.UtcNow;
        var last = await db.ProjectTaskChecklistItems.Where(i => i.TaskId == taskId).Select(i => (int?)i.SortOrder).MaxAsync(ct) ?? 0;
        var item = new ProjectTaskChecklistItem
        {
            Id = Guid.NewGuid(), TaskId = taskId, Text = clean, IsDone = false, SortOrder = last + 100,
            CreatedAt = now, CreatedById = actorId, UpdatedAt = now
        };
        db.ProjectTaskChecklistItems.Add(item);
        await db.SaveChangesAsync(ct);
        return new(ToDto(item), null);
    }

    public async Task<ChecklistResult<ChecklistItemDto>> UpdateAsync(Guid actorId, Guid taskId, Guid itemId, UpdateChecklistItemRequest req, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null) return new(null, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, host.ProjectId, ct)) return new(null, "forbidden");
        var item = await db.ProjectTaskChecklistItems.FirstOrDefaultAsync(i => i.Id == itemId && i.TaskId == taskId, ct);
        if (item is null) return new(null, "item_not_found");

        if (req.Text is not null)
        {
            var clean = CleanText(req.Text);
            if (clean is null) return new(null, "invalid_text");
            item.Text = clean;
        }
        if (req.IsDone is { } done) item.IsDone = done;
        item.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new(ToDto(item), null);
    }

    public async Task<ChecklistResult<bool>> DeleteAsync(Guid actorId, Guid taskId, Guid itemId, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null) return new(false, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, host.ProjectId, ct)) return new(false, "forbidden");
        var item = await db.ProjectTaskChecklistItems.FirstOrDefaultAsync(i => i.Id == itemId && i.TaskId == taskId, ct);
        if (item is null) return new(false, "item_not_found");
        db.ProjectTaskChecklistItems.Remove(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(false, "item_not_found"); }   // someone deleted it first
        return new(true, null);
    }

    public async Task<ChecklistResult<bool>> ReorderAsync(Guid actorId, Guid taskId, IReadOnlyList<Guid> orderedIds, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null) return new(false, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, host.ProjectId, ct)) return new(false, "forbidden");

        var items = await db.ProjectTaskChecklistItems.Where(i => i.TaskId == taskId).ToListAsync(ct);
        if (orderedIds.Count != items.Count || orderedIds.Distinct().Count() != orderedIds.Count
            || items.Select(i => i.Id).Except(orderedIds).Any())
            return new(false, "invalid_order");

        var byId = items.ToDictionary(i => i.Id);
        var now = DateTime.UtcNow;
        for (var n = 0; n < orderedIds.Count; n++)
        {
            var item = byId[orderedIds[n]];
            var order = (n + 1) * 100;
            if (item.SortOrder == order) continue;
            item.SortOrder = order;
            item.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);   // one save = one transaction: every renumbering or none
        return new(true, null);
    }

    public async Task<ChecklistResult<MakeSubtaskResultDto>> MakeSubtaskAsync(Guid actorId, Guid taskId, Guid itemId, CancellationToken ct)
    {
        var host = await ChecklistHostAsync(taskId, ct);
        if (host is null) return new(null, "task_not_found");
        if (!await CanMutateTasksAsync(actorId, host.ProjectId, ct)) return new(null, "forbidden");
        if (host.ParentTaskId is not null) return new(null, "not_top_level");
        var item = await db.ProjectTaskChecklistItems.FirstOrDefaultAsync(i => i.Id == itemId && i.TaskId == taskId, ct);
        if (item is null) return new(null, "item_not_found");

        // A ticked item becomes a done subtask: creating a subtask with that status is allowed for every member
        // (the same call the subtask "Add" makes), so the tick is not lost.
        var stage = item.IsDone ? "done" : "todo";
        var resolved = await ResolveStatusAsync(host.ProjectId, stage, null, null, ct);
        if (resolved.Error is not null) return new(null, resolved.Error);
        var last = await db.ProjectTasks.Where(t => t.ParentTaskId == taskId).Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? 0;
        var now = DateTime.UtcNow;
        var subtask = new ProjectTask
        {
            Id = Guid.NewGuid(), ProjectId = host.ProjectId, GroupId = host.GroupId, ParentTaskId = taskId,
            Title = item.Text, Status = resolved.Stage, StatusOptionId = resolved.OptionId, SortOrder = last + 100,
            CreatedById = actorId, CreatedAt = now, UpdatedAt = now, CompletedAt = resolved.Stage == "done" ? now : null
        };
        // Add + remove in one SaveChanges: the database commits both rows or neither, so a failure keeps the item.
        db.ProjectTasks.Add(subtask);
        db.ProjectTaskChecklistItems.Remove(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return new(null, "item_not_found"); }   // a second click got there first
        await RecalculateProgressAsync(host.ProjectId, ct);
        return new(new MakeSubtaskResultDto(subtask.Id), null);
    }
}
