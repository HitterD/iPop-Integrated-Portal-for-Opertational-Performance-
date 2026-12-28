using IPop.Application.Projects;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

// Saved views (Fase 2c, theme D2): a named set of the page's filters, plus (optionally) the Table columns and the folded groups.
// Mine + the ones shared with the project; one of them can be the user's default (opens by itself, stored on the membership).
// Who may do what is decided here, never by the UI: members who can edit tasks save (Viewers use views but do not save),
// only the project owner/manager shares, a view's owner changes it, the owner/manager may delete a shared one.
public sealed partial class ProjectService
{
    private const int MaxSavedViewsPerUser = 20;

    public async Task<IReadOnlyList<ProjectSavedViewDto>?> GetSavedViewsAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        if (!await CanViewAsync(projectId, userId, ct)) return null;
        var defaultId = await db.ProjectMembers.AsNoTracking().Where(m => m.ProjectId == projectId && m.UserId == userId)
            .Select(m => m.DefaultViewId).FirstOrDefaultAsync(ct);
        return await db.ProjectSavedViews.AsNoTracking()
            .Where(v => v.ProjectId == projectId && (v.OwnerId == userId || v.IsShared))
            .OrderBy(v => v.OwnerId == userId ? 0 : 1).ThenBy(v => v.SortOrder).ThenBy(v => v.CreatedAt)
            .Select(v => new ProjectSavedViewDto(v.Id, v.ProjectId, v.OwnerId, v.Owner.Name, v.Name, v.IsShared,
                v.StateJson, v.SortOrder, v.OwnerId == userId, defaultId != null && v.Id == defaultId))
            .ToListAsync(ct);
    }

    public async Task<SavedViewResultDto> CreateSavedViewAsync(Guid actorId, Guid projectId, SaveProjectViewRequest req, CancellationToken ct)
    {
        if (!await CanMutateTasksAsync(actorId, projectId, ct)) return new(false, null, "forbidden");
        var name = req.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 40) return new(false, null, "invalid_name");
        var (state, error) = ProjectViewStateRules.Clean(req.StateJson);
        if (state is null) return new(false, null, error);
        if (req.IsShared && !await CanManageGroupsAsync(actorId, projectId, ct)) return new(false, null, "forbidden");
        var mine = await db.ProjectSavedViews.Where(v => v.ProjectId == projectId && v.OwnerId == actorId).CountAsync(ct);
        if (mine >= MaxSavedViewsPerUser) return new(false, null, "too_many_views");
        var maxSort = await db.ProjectSavedViews.Where(v => v.ProjectId == projectId && v.OwnerId == actorId)
            .Select(v => (int?)v.SortOrder).MaxAsync(ct) ?? 0;
        var view = new ProjectSavedView
        {
            Id = Guid.NewGuid(), ProjectId = projectId, OwnerId = actorId, Name = name, IsShared = req.IsShared,
            StateJson = state, SortOrder = maxSort + 100, CreatedAt = DateTime.UtcNow
        };
        db.ProjectSavedViews.Add(view);
        await db.SaveChangesAsync(ct);
        if (req.MakeDefault == true) await StoreDefaultAsync(projectId, actorId, view.Id, ct);
        return new(true, await MapSavedViewAsync(view.Id, actorId, ct), null);
    }

    public async Task<SavedViewResultDto> UpdateSavedViewAsync(Guid actorId, Guid viewId, SaveProjectViewRequest req, CancellationToken ct)
    {
        var view = await db.ProjectSavedViews.FirstOrDefaultAsync(v => v.Id == viewId, ct);
        if (view is null) return new(false, null, "view_not_found");
        if (!await CanMutateTasksAsync(actorId, view.ProjectId, ct)) return new(false, null, "forbidden");
        if (view.OwnerId != actorId) return new(false, null, "forbidden");
        var name = req.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 40) return new(false, null, "invalid_name");
        var (state, error) = ProjectViewStateRules.Clean(req.StateJson);
        if (state is null) return new(false, null, error);
        if (req.IsShared != view.IsShared && !await CanManageGroupsAsync(actorId, view.ProjectId, ct))
            return new(false, null, "forbidden");
        var unshared = view.IsShared && !req.IsShared;
        view.Name = name;
        view.StateJson = state;
        view.IsShared = req.IsShared;
        await db.SaveChangesAsync(ct);
        // Other people's default must not keep pointing at a view they can no longer see.
        if (unshared) await ClearDefaultsAsync(view.Id, except: actorId, ct);
        if (req.MakeDefault is { } makeDefault) await StoreDefaultAsync(view.ProjectId, actorId, makeDefault ? view.Id : null, ct);
        return new(true, await MapSavedViewAsync(view.Id, actorId, ct), null);
    }

    public async Task<MemberResultDto> DeleteSavedViewAsync(Guid actorId, Guid viewId, CancellationToken ct)
    {
        var view = await db.ProjectSavedViews.FirstOrDefaultAsync(v => v.Id == viewId, ct);
        if (view is null) return new(false, "view_not_found");
        if (!await CanMutateTasksAsync(actorId, view.ProjectId, ct)) return new(false, "forbidden");
        if (view.OwnerId != actorId && !(view.IsShared && await CanManageGroupsAsync(actorId, view.ProjectId, ct)))
            return new(false, "forbidden");
        db.ProjectSavedViews.Remove(view);
        await db.SaveChangesAsync(ct);
        await ClearDefaultsAsync(viewId, except: null, ct);
        return new(true, null);
    }

    /// The caller's own default view of a project (null clears it). Any member, a Viewer too: it is a preference, not a change
    /// to the project. The view must be one the caller can see (their own or a shared one of this project).
    public async Task<MemberResultDto> SetDefaultSavedViewAsync(Guid actorId, Guid projectId, Guid? viewId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) return new(false, "project_not_found");
        if (!await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == actorId, ct)) return new(false, "forbidden");
        if (viewId is { } id && !await db.ProjectSavedViews.AnyAsync(v => v.Id == id && v.ProjectId == projectId && (v.OwnerId == actorId || v.IsShared), ct))
            return new(false, "view_not_found");
        await StoreDefaultAsync(projectId, actorId, viewId, ct);
        return new(true, null);
    }

    private Task<int> StoreDefaultAsync(Guid projectId, Guid userId, Guid? viewId, CancellationToken ct) =>
        db.ProjectMembers.Where(m => m.ProjectId == projectId && m.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DefaultViewId, viewId), ct);

    private Task<int> ClearDefaultsAsync(Guid viewId, Guid? except, CancellationToken ct) =>
        db.ProjectMembers.Where(m => m.DefaultViewId == viewId && (except == null || m.UserId != except))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DefaultViewId, (Guid?)null), ct);

    public async Task<Guid?> SavedViewProjectIdAsync(Guid viewId, CancellationToken ct) =>
        await db.ProjectSavedViews.Where(v => v.Id == viewId).Select(v => (Guid?)v.ProjectId).FirstOrDefaultAsync(ct);

    private async Task<ProjectSavedViewDto> MapSavedViewAsync(Guid viewId, Guid userId, CancellationToken ct)
    {
        var view = await db.ProjectSavedViews.AsNoTracking().Where(v => v.Id == viewId).Select(v => new { v.Id, v.ProjectId, v.OwnerId, OwnerName = v.Owner.Name, v.Name, v.IsShared, v.StateJson, v.SortOrder }).FirstAsync(ct);
        var isDefault = await db.ProjectMembers.AsNoTracking().AnyAsync(m => m.ProjectId == view.ProjectId && m.UserId == userId && m.DefaultViewId == viewId, ct);
        return new ProjectSavedViewDto(view.Id, view.ProjectId, view.OwnerId, view.OwnerName, view.Name, view.IsShared, view.StateJson, view.SortOrder, view.OwnerId == userId, isDefault);
    }

    /// Keeps only what a saved view may hold (see <see cref="ProjectViewStateRules"/>). Null when it is not a JSON object or too big.
    public static string? SanitizeViewState(string? json) => ProjectViewStateRules.Clean(json).State;
}
