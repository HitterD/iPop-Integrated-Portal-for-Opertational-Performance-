using IPop.Application.Projects;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

// "Save as template" lists what the project holds that a template can carry, so nothing is saved silently.
public sealed partial class ProjectTemplateService
{
    public async Task<TemplateResult<TemplateSourcePreviewDto>> PreviewAsync(Guid actorId, Guid projectId, CancellationToken ct)
    {
        // Same gate as saving: copying a project exposes its task list, so only its members may look.
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) return Fail<TemplateSourcePreviewDto>("not_found");
        if (!await db.ProjectMembers.AnyAsync(pm => pm.ProjectId == projectId && pm.UserId == actorId, ct)) return Fail<TemplateSourcePreviewDto>("forbidden");
        var tasks = await db.ProjectTasks.CountAsync(t => t.ProjectId == projectId && t.ParentTaskId == null, ct);
        var milestones = await db.ProjectMilestones.CountAsync(m => m.ProjectId == projectId, ct);
        var groups = await db.ProjectGroups.AsNoTracking().Where(g => g.ProjectId == projectId).OrderBy(g => g.SortOrder)
            .Select(g => new TemplatePreviewGroupDto(g.Name, g.Color)).ToListAsync(ct);
        var statuses = await db.ProjectStatusOptions.AsNoTracking().Where(o => o.ProjectId == projectId)
            .OrderBy(o => o.SortOrder).ThenBy(o => o.CreatedAt).Select(o => new ProjectTemplateStatusDto(o.Label, o.Color, o.Stage)).ToListAsync(ct);
        var columns = await db.ProjectFields.AsNoTracking().Where(f => f.ProjectId == projectId)
            .OrderBy(f => f.SortOrder).ThenBy(f => f.CreatedAt).Select(f => new TemplatePreviewColumnDto(f.Name, f.Type)).ToListAsync(ct);
        var enabled = await db.ProjectAutomations.AsNoTracking().Where(a => a.ProjectId == projectId && a.IsEnabled).Select(a => a.Kind).ToListAsync(ct);
        var automations = ProjectAutomationCatalogue.All.Where(e => e.Kind != ProjectAutomationCatalogue.FormToIntake && enabled.Contains(e.Kind))
            .Select(e => e.Title).ToList();
        var form = await db.ProjectForms.AsNoTracking().Where(f => f.ProjectId == projectId).Select(f => new { f.Title, f.QuestionsJson }).FirstOrDefaultAsync(ct);
        var views = await db.ProjectSavedViews.AsNoTracking().Where(v => v.ProjectId == projectId && v.IsShared)
            .OrderBy(v => v.SortOrder).ThenBy(v => v.CreatedAt).Take(ProjectTemplateExtras.MaxViews).Select(v => v.Name).ToListAsync(ct);
        return new(new TemplateSourcePreviewDto(tasks, milestones, groups, statuses, columns, automations,
            form is null ? null : new TemplatePreviewFormDto(form.Title, ProjectFormService.Parse(form.QuestionsJson).Count), views), null);
    }
}
