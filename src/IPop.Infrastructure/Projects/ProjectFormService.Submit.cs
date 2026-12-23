using System.Globalization;
using System.Text;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using static IPop.Infrastructure.Projects.ProjectAccess;

namespace IPop.Infrastructure.Projects;

// Submitting a request: every answer is checked here against its question (type, choices, person), whatever the UI sent.
public sealed partial class ProjectFormService
{
    public async Task<ProjectOpResult<SubmitFormResultDto>> SubmitAsync(Guid projectId, Guid userId, SubmitFormRequest request, CancellationToken ct)
    {
        var form = await db.ProjectForms.FirstOrDefaultAsync(f => f.ProjectId == projectId && f.IsOpen
            && f.Project.IsActive && f.Project.Status != "completed" && f.Project.Status != "cancelled", ct);
        if (form is null) return Fail<SubmitFormResultDto>("form_not_found");
        if (!await MayUseAsync(form, userId, ct)) return Fail<SubmitFormResultDto>("forbidden");

        var since = DateTime.UtcNow.AddHours(-1);
        if (await db.ProjectFormSubmissions.CountAsync(s => s.FormId == form.Id && s.SubmitterId == userId && s.CreatedAt > since, ct) >= MaxSubmissionsPerHour)
            return Fail<SubmitFormResultDto>("rate_limited");

        var questions = Parse(form.QuestionsJson);
        var people = questions.Any(q => q.Type == "person") ? await ProjectFormPeople.LoadAsync(db, projectId, ct) : [];
        var personIds = people.Select(p => p.Id).ToHashSet();
        var personNames = people.ToDictionary(p => p.Id, p => p.Name);
        var answers = request?.Answers ?? [];
        var values = new Dictionary<string, string>();
        foreach (var q in questions)
        {
            var raw = answers.TryGetValue(q.Key, out var v) ? v?.Trim() ?? "" : "";
            if (raw.Length == 0)
            {
                if (q.Required) return Fail<SubmitFormResultDto>("required_missing");
                continue;
            }
            if (raw.Length > MaxAnswerLength) return Fail<SubmitFormResultDto>("answer_too_long");
            if (ProjectFormRules.Normalize(q, raw, personIds, out var normalized) is { } bad) return Fail<SubmitFormResultDto>(bad);
            values[q.Key] = normalized;
        }

        var titleQ = questions.First(q => q.MapsTo == "title");
        var title = values.GetValueOrDefault(titleQ.Key) ?? "";
        if (title.Length == 0) return Fail<SubmitFormResultDto>("required_missing");
        if (title.Length > 200) title = title[..200];

        DateTime? due = null;
        if (questions.FirstOrDefault(q => q.MapsTo == "dueDate") is { } dueQ && values.TryGetValue(dueQ.Key, out var dueText))
            due = DateTime.SpecifyKind(DateTime.ParseExact(dueText, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Utc);

        string? priority = questions.FirstOrDefault(q => q.MapsTo == "priority") is { } priQ && values.TryGetValue(priQ.Key, out var priText)
            ? priText.ToLowerInvariant() : null;
        Guid? pickedOwner = questions.FirstOrDefault(q => q.MapsTo == "owner") is { } ownQ && values.TryGetValue(ownQ.Key, out var ownText)
            ? Guid.Parse(ownText) : null;

        var sb = new StringBuilder();
        if (questions.FirstOrDefault(q => q.MapsTo == "description") is { } descQ && values.TryGetValue(descQ.Key, out var body))
            sb.Append(ProjectFormRules.Display(descQ, body, personNames));
        foreach (var q in questions.Where(q => q.MapsTo is "none"))
            if (values.TryGetValue(q.Key, out var val))
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(q.Label).Append(": ").Append(ProjectFormRules.Display(q, val, personNames));
            }
        var description = sb.Length == 0 ? null : sb.ToString();
        if (description is { Length: > 4000 }) description = description[..4000];

        await ProjectStatusService.EnsureStatusesAsync(db, projectId, ct);
        var start = await StartStatusAsync(form, projectId, ct);
        var groupId = await TargetGroupAsync(form, ct);

        var project = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => new { p.OwnerId, p.Name }).FirstAsync(ct);
        var assigneeId = pickedOwner ?? form.AssigneeId ?? project.OwnerId;
        var now = DateTime.UtcNow;
        var maxSort = await db.ProjectTasks.Where(t => t.ProjectId == projectId && t.Status == start.Stage && t.ParentTaskId == null)
            .Select(t => (int?)t.SortOrder).MaxAsync(ct) ?? 0;
        var task = new ProjectTask
        {
            Id = Guid.NewGuid(), ProjectId = projectId, GroupId = groupId, Title = title, Description = description,
            Status = start.Stage, StatusOptionId = start.OptionId, Priority = priority, DueDate = due, SortOrder = maxSort + 100,
            CreatedById = userId, CreatedAt = now, UpdatedAt = now
        };
        db.ProjectTasks.Add(task);
        if (await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == assigneeId, ct))
            db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = task.Id, UserId = assigneeId, AssignedAt = now });

        foreach (var q in questions.Where(q => q.MapsTo.StartsWith("field:", StringComparison.Ordinal)))
        {
            if (!values.TryGetValue(q.Key, out var fv) || !Guid.TryParse(q.MapsTo[6..], out var fieldId)) continue;
            var field = await db.ProjectFields.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fieldId && f.ProjectId == projectId, ct);
            if (field is null) continue;
            var stored = field.Type switch
            {
                "Number" => decimal.TryParse(fv, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : null,
                "Date" => DateTime.TryParseExact(fv, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? fv : null,
                "Dropdown" or "Label" => ProjectFieldOptions.Parse(field.OptionsJson).FirstOrDefault(o => o.Name == fv)?.Name,
                "Checkbox" => fv is "true" or "1" or "yes" ? "true" : null,
                "Person" => q.Type == "person" && Guid.TryParse(fv, out var pid) && personIds.Contains(pid) ? fv : null,
                _ => ProjectFormRules.Display(q, fv, personNames) is { Length: > 0 } text ? (text.Length <= 2048 ? text : text[..2048]) : null
            };
            if (stored is not null)
                db.ProjectTaskFieldValues.Add(new ProjectTaskFieldValue { Id = Guid.NewGuid(), ProjectTaskId = task.Id, ProjectFieldId = fieldId, Value = stored, UpdatedAt = now });
        }

        db.ProjectFormSubmissions.Add(new ProjectFormSubmission
            { Id = Guid.NewGuid(), ProjectId = projectId, FormId = form.Id, SubmitterId = userId, TaskId = task.Id, CreatedAt = now });
        var submitterName = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Name).FirstOrDefaultAsync(ct) ?? userId.ToString();
        db.ProjectTaskActivities.Add(new ProjectTaskActivity
            { Id = Guid.NewGuid(), TaskId = task.Id, ActorId = userId, Action = "form_request", NewValue = submitterName, CreatedAt = now });
        await db.SaveChangesAsync(ct);
        await new ProjectService(db).RecalculateProgressAsync(projectId, ct);

        if (gateway is not null)
        {
            try
            {
                var (recipients, asAdmin) = await RequestRecipientsAsync(projectId, assigneeId, project.OwnerId, ct);
                foreach (var recipient in recipients.Where(r => r != userId))
                    await ProjectNotifications.PublishAsync(db, gateway, projectId, recipient, "project.form_request", $"New request: {title}",
                        $"{submitterName} sent a request in {project.Name}: \"{title}\".",
                        ProjectNotifications.RequestKey(task.Id, recipient), $"/projects/{projectId}?task={task.Id}", ct, asAdmin: asAdmin);
            }
            catch (Exception) { /* the request is saved; the notice is advisory */ }
        }
        return Ok(new SubmitFormResultDto(task.Id, title));
    }

    /// The status a new request starts in: the form's choice while it still exists (and is not a Done status), else the first "Not started".
    private async Task<(Guid? OptionId, string Stage)> StartStatusAsync(ProjectForm form, Guid projectId, CancellationToken ct)
    {
        if (form.InitialStatusOptionId is { } chosen)
        {
            var o = await db.ProjectStatusOptions.AsNoTracking().Where(x => x.Id == chosen && x.ProjectId == projectId && x.Stage != "done")
                .Select(x => new { x.Id, x.Stage }).FirstOrDefaultAsync(ct);
            if (o is not null) return (o.Id, o.Stage);
        }
        var todo = await db.ProjectStatusOptions.AsNoTracking().Where(o => o.ProjectId == projectId && o.Stage == "todo")
            .OrderBy(o => o.SortOrder).ThenBy(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        return (todo, "todo");
    }

    /// The group a new request lands in: the chosen one while it still exists in this project, else Intake.
    private async Task<Guid> TargetGroupAsync(ProjectForm form, CancellationToken ct)
    {
        if (form.IntakeGroupId is { } g && await db.ProjectGroups.AnyAsync(x => x.Id == g && x.ProjectId == form.ProjectId, ct)) return g;
        form.IntakeGroupId = null;
        await EnsureIntakeGroupAsync(form, DateTime.UtcNow, ct);
        return form.IntakeGroupId!.Value;
    }
}
