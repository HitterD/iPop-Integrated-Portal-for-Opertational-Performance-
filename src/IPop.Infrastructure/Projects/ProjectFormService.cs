using System.Globalization;
using System.Text;
using System.Text.Json;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static IPop.Infrastructure.Projects.ProjectAccess;

namespace IPop.Infrastructure.Projects;

/// Per-project request form. Internal only: every caller is a signed-in iPop user, there is no
/// anonymous or public link. The "file" question type is not supported in this stage.
public sealed partial class ProjectFormService(IPopDbContext db, INotificationGatewayService? gateway = null) : IProjectFormService
{
    public const int MaxQuestions = ProjectFormRules.MaxQuestions;
    public const int MaxSubmissionsPerHour = 10;
    public const int MaxAnswerLength = 2000;
    public static readonly string[] Scopes = ["project", "department", "everyone"];
    public static readonly string[] QuestionTypes = ProjectFormRules.QuestionTypes;
    public const string IntakeGroupName = "Intake";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static IReadOnlyList<FormQuestionDto> DefaultQuestions() =>
    [
        new("title", "What do you need?", "text", true, null, "title"),
        new("details", "Tell us more", "longtext", false, null, "description"),
        new("due", "When do you need it?", "date", false, null, "dueDate"),
    ];

    internal static IReadOnlyList<FormQuestionDto> Parse(string json)
    {
        try { return JsonSerializer.Deserialize<List<FormQuestionDto>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    public async Task<ProjectOpResult<ProjectFormDto>> GetAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        if (!await ProjectExistsAsync(db, projectId, ct)) return Fail<ProjectFormDto>("project_not_found");
        if (!await CanManageAsync(db, projectId, userId, ct)) return Fail<ProjectFormDto>("forbidden");
        var form = await db.ProjectForms.FirstOrDefaultAsync(f => f.ProjectId == projectId, ct);
        if (form is null)
        {
            var now = DateTime.UtcNow;
            form = new ProjectForm
            {
                Id = Guid.NewGuid(), ProjectId = projectId, IsOpen = false, Title = "Request something", Intro = "",
                AudienceScope = "project", QuestionsJson = JsonSerializer.Serialize(DefaultQuestions(), Json), CreatedAt = now, UpdatedAt = now
            };
            db.ProjectForms.Add(form);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // A concurrent first read created the form (unique ProjectId); use that one.
                db.Entry(form).State = EntityState.Detached;
                form = await db.ProjectForms.FirstAsync(f => f.ProjectId == projectId, ct);
            }
        }
        return Ok(await ToDtoAsync(form, ct));
    }

    public async Task<ProjectOpResult<ProjectFormDto>> SaveAsync(Guid projectId, Guid userId, SaveProjectFormRequest request, CancellationToken ct)
    {
        if (!await ProjectExistsAsync(db, projectId, ct)) return Fail<ProjectFormDto>("project_not_found");
        if (!await CanManageAsync(db, projectId, userId, ct)) return Fail<ProjectFormDto>("forbidden");
        if (request is null) return Fail<ProjectFormDto>("invalid_request");

        var title = request.Title?.Trim() ?? "";
        if (title.Length is 0 or > 120) return Fail<ProjectFormDto>("invalid_title");
        var intro = request.Intro?.Trim() ?? "";
        if (intro.Length > 500) return Fail<ProjectFormDto>("invalid_intro");
        var scope = request.AudienceScope?.Trim().ToLowerInvariant() ?? "";
        if (!Scopes.Contains(scope)) return Fail<ProjectFormDto>("invalid_scope");

        if (request.AssigneeId is { } aid && !await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == aid
            && (m.Role == "owner" || m.Role == "manager" || m.Role == "member") && m.User.IsActive, ct))
            return Fail<ProjectFormDto>("invalid_assignee");

        var fields = await db.ProjectFields.AsNoTracking().Where(f => f.ProjectId == projectId).ToDictionaryAsync(f => f.Id, f => f.Type, ct);
        var (clean, questionError) = ProjectFormRules.CleanQuestions(request.Questions, fields);
        if (clean is null) return Fail<ProjectFormDto>(questionError!);
        if (request.IntakeGroupId is { } gid && !await db.ProjectGroups.AnyAsync(g => g.Id == gid && g.ProjectId == projectId, ct))
            return Fail<ProjectFormDto>("invalid_group");
        if (request.InitialStatusOptionId is { } sid)
        {
            await ProjectStatusService.EnsureStatusesAsync(db, projectId, ct);
            if (!await db.ProjectStatusOptions.AnyAsync(o => o.Id == sid && o.ProjectId == projectId && o.Stage != "done", ct))
                return Fail<ProjectFormDto>("invalid_status");
        }
        var json = JsonSerializer.Serialize(clean, Json);
        if (json.Length > 4000) return Fail<ProjectFormDto>("form_too_large");

        var form = await db.ProjectForms.FirstOrDefaultAsync(f => f.ProjectId == projectId, ct);
        var now = DateTime.UtcNow;
        if (form is null)
        {
            form = new ProjectForm { Id = Guid.NewGuid(), ProjectId = projectId, CreatedAt = now };
            db.ProjectForms.Add(form);
        }
        form.IsOpen = request.IsOpen;
        form.Title = title;
        form.Intro = intro;
        form.AudienceScope = scope;
        form.AssigneeId = request.AssigneeId;
        if (request.IntakeGroupId is { } chosenGroup) form.IntakeGroupId = chosenGroup;
        form.InitialStatusOptionId = request.InitialStatusOptionId;
        form.QuestionsJson = json;
        form.UpdatedAt = now;
        if (form.IsOpen) await EnsureIntakeGroupAsync(form, now, ct);
        await db.SaveChangesAsync(ct);
        return Ok(await ToDtoAsync(form, ct));
    }

    /// Opens or closes the form (the "form_to_intake" automation row toggles this). No-op when there is no form yet and closing.
    internal static async Task SetOpenAsync(IPopDbContext db, Guid projectId, bool open, CancellationToken ct)
    {
        var form = await db.ProjectForms.FirstOrDefaultAsync(f => f.ProjectId == projectId, ct);
        if (form is null)
        {
            if (!open) return;
            var now = DateTime.UtcNow;
            form = new ProjectForm
            {
                Id = Guid.NewGuid(), ProjectId = projectId, Title = "Request something", AudienceScope = "project",
                QuestionsJson = JsonSerializer.Serialize(DefaultQuestions(), Json), CreatedAt = now, UpdatedAt = now
            };
            db.ProjectForms.Add(form);
        }
        form.IsOpen = open;
        form.UpdatedAt = DateTime.UtcNow;
        if (open)
        {
            var svc = new ProjectFormService(db);
            await svc.EnsureIntakeGroupAsync(form, DateTime.UtcNow, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureIntakeGroupAsync(ProjectForm form, DateTime now, CancellationToken ct)
    {
        if (form.IntakeGroupId is { } gid && await db.ProjectGroups.AnyAsync(g => g.Id == gid, ct)) return;
        var existing = await db.ProjectGroups.Where(g => g.ProjectId == form.ProjectId && g.Name == IntakeGroupName)
            .Select(g => (Guid?)g.Id).FirstOrDefaultAsync(ct);
        if (existing is not null) { form.IntakeGroupId = existing; return; }
        var max = await db.ProjectGroups.Where(g => g.ProjectId == form.ProjectId).Select(g => (int?)g.SortOrder).MaxAsync(ct) ?? 0;
        var group = new ProjectGroup { Id = Guid.NewGuid(), ProjectId = form.ProjectId, Name = IntakeGroupName, Color = "#0A84FF", SortOrder = max + 100 };
        db.ProjectGroups.Add(group);
        form.IntakeGroupId = group.Id;
    }

    private async Task<ProjectFormDto> ToDtoAsync(ProjectForm form, CancellationToken ct)
    {
        var assigneeId = form.AssigneeId;
        string? assigneeName = null;
        if (assigneeId is { } a) assigneeName = await db.Users.AsNoTracking().Where(u => u.Id == a).Select(u => u.Name).FirstOrDefaultAsync(ct);
        var count = await db.ProjectFormSubmissions.CountAsync(s => s.FormId == form.Id, ct);
        return new ProjectFormDto(form.ProjectId, form.IsOpen, form.Title, form.Intro, form.AudienceScope, form.AssigneeId,
            assigneeName, form.IntakeGroupId, Parse(form.QuestionsJson), count, form.InitialStatusOptionId);
    }

    private async Task<bool> MayUseAsync(ProjectForm form, Guid userId, CancellationToken ct)
    {
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.IsActive, ct)) return false;
        if (form.AudienceScope == "everyone") return true;
        if (await db.ProjectMembers.AnyAsync(m => m.ProjectId == form.ProjectId && m.UserId == userId, ct)) return true;
        if (form.AudienceScope != "department") return false;
        var ownerDept = await db.Projects.AsNoTracking().Where(p => p.Id == form.ProjectId)
            .Select(p => p.Owner.DepartmentId).FirstOrDefaultAsync(ct);
        if (ownerDept is null) return false;
        return await db.Users.AnyAsync(u => u.Id == userId && u.DepartmentId == ownerDept, ct);
    }

    public async Task<ProjectOpResult<PublicFormDto>> GetPublicAsync(Guid projectId, Guid userId, CancellationToken ct)
    {
        var form = await db.ProjectForms.AsNoTracking().FirstOrDefaultAsync(f => f.ProjectId == projectId && f.IsOpen
            && f.Project.IsActive && f.Project.Status != "completed" && f.Project.Status != "cancelled", ct);
        if (form is null) return Fail<PublicFormDto>("form_not_found");
        if (!await MayUseAsync(form, userId, ct)) return Fail<PublicFormDto>("forbidden");
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => new { p.Name, p.Color }).FirstAsync(ct);
        var questions = Parse(form.QuestionsJson);
        var people = questions.Any(q => q.Type == "person") ? await ProjectFormPeople.LoadAsync(db, projectId, ct) : null;
        return Ok(new PublicFormDto(projectId, project.Name, project.Color, form.Title, form.Intro, questions, people));
    }
}
