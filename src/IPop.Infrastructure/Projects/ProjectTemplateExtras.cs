using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Projects;

/// What a template carries beyond tasks: the project's request form and its shared views (theme D).
/// Saved by name, not by id (the new project has new groups, columns and statuses), without submissions, without anybody
/// named and without a person filter. The form arrives switched off.
internal static class ProjectTemplateExtras
{
    public const int MaxViews = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record TplQuestion(string Key, string Label, string Type, bool Required, List<string>? Options, string MapsTo, string? FieldName);
    private sealed record TplForm(string Title, string Intro, string Audience, List<TplQuestion> Questions, string? GroupName, string? StatusLabel);
    private sealed record TplView(string Name, string State, string? GroupName);

    /// View-state keys that point at ids of the source project or at people: they never travel in a template.
    private static readonly string[] IdKeys = ["assigneeId", "groupId", "collapsed", "cols"];

    /// A view in a template carries no id of the source project: no person, group or column, and no status option id
    /// (a stage word such as "doing" is not an id and stays).
    private static void StripIds(JsonObject state)
    {
        foreach (var k in IdKeys) state.Remove(k);
        if (state["status"] is JsonValue v && v.TryGetValue<string>(out var status) && Guid.TryParse(status, out _)) state.Remove("status");
    }

    public static async Task<string?> SnapshotFormAsync(IPopDbContext db, Guid projectId, CancellationToken ct)
    {
        var form = await db.ProjectForms.AsNoTracking().FirstOrDefaultAsync(f => f.ProjectId == projectId, ct);
        if (form is null) return null;
        var fields = await db.ProjectFields.AsNoTracking().Where(f => f.ProjectId == projectId).ToDictionaryAsync(f => f.Id, f => f.Name, ct);
        var questions = ProjectFormService.Parse(form.QuestionsJson).Select(q =>
        {
            string? fieldName = null;
            var maps = q.MapsTo;
            if (maps.StartsWith("field:", StringComparison.Ordinal))
            {
                if (Guid.TryParse(maps[6..], out var fid) && fields.TryGetValue(fid, out var name)) { fieldName = name; maps = "field"; }
                else maps = "none";
            }
            return new TplQuestion(q.Key, q.Label, q.Type, q.Required, q.Options?.ToList(), maps, fieldName);
        }).ToList();
        string? groupName = form.IntakeGroupId is { } gid
            ? await db.ProjectGroups.AsNoTracking().Where(g => g.Id == gid && g.ProjectId == projectId).Select(g => g.Name).FirstOrDefaultAsync(ct) : null;
        string? statusLabel = form.InitialStatusOptionId is { } sid
            ? await db.ProjectStatusOptions.AsNoTracking().Where(o => o.Id == sid && o.ProjectId == projectId).Select(o => o.Label).FirstOrDefaultAsync(ct) : null;
        var json = JsonSerializer.Serialize(new TplForm(form.Title, form.Intro, form.AudienceScope, questions, groupName, statusLabel), Json);
        return json.Length <= 8000 ? json : null;
    }

    public static async Task<string?> SnapshotViewsAsync(IPopDbContext db, Guid projectId, CancellationToken ct)
    {
        var views = await db.ProjectSavedViews.AsNoTracking().Where(v => v.ProjectId == projectId && v.IsShared)
            .OrderBy(v => v.SortOrder).ThenBy(v => v.CreatedAt).Take(MaxViews).ToListAsync(ct);
        if (views.Count == 0) return null;
        var groups = await db.ProjectGroups.AsNoTracking().Where(g => g.ProjectId == projectId).ToDictionaryAsync(g => g.Id.ToString(), g => g.Name, ct);
        var list = new List<TplView>();
        foreach (var v in views)
        {
            if (ProjectService.SanitizeViewState(v.StateJson) is not { } clean || JsonNode.Parse(clean) is not JsonObject state) continue;
            string? groupName = state["groupId"]?.GetValue<string>() is { } g && groups.TryGetValue(g, out var gn) ? gn : null;
            StripIds(state);
            list.Add(new TplView(v.Name, state.ToJsonString(), groupName));
        }
        if (list.Count == 0) return null;
        var json = JsonSerializer.Serialize(list, Json);
        return json.Length <= 16000 ? json : null;
    }

    /// Recreates the form (closed) and the shared views in a project just made from a template. Anything that no longer fits is skipped.
    public static async Task CloneAsync(IPopDbContext db, ProjectTemplate tpl, Guid projectId, Guid actorId, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tpl.FormJson) && string.IsNullOrWhiteSpace(tpl.ViewsJson)) return;
        var groups = await db.ProjectGroups.AsNoTracking().Where(g => g.ProjectId == projectId).OrderBy(g => g.SortOrder).ToListAsync(ct);
        // Best effort: the project is already saved, so a form or view that cannot be recreated must not fail the whole creation.
        try
        {
            await CloneFormAsync(db, tpl.FormJson, projectId, groups, now, ct);
            await CloneViewsAsync(db, tpl.ViewsJson, projectId, actorId, groups, now, ct);
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or JsonException)
        {
            foreach (var entry in db.ChangeTracker.Entries().Where(x => x.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
        }
    }

    private static Guid? GroupIdByName(IReadOnlyList<ProjectGroup> groups, string? name) =>
        name is null ? null : groups.FirstOrDefault(g => g.Name == name)?.Id;

    private static async Task CloneFormAsync(IPopDbContext db, string? json, Guid projectId, IReadOnlyList<ProjectGroup> groups, DateTime now, CancellationToken ct)
    {
        var form = Deserialize<TplForm>(json);
        if (form is null || await db.ProjectForms.AnyAsync(f => f.ProjectId == projectId, ct)) return;
        var fields = await db.ProjectFields.AsNoTracking().Where(f => f.ProjectId == projectId).ToListAsync(ct);
        var questions = form.Questions.Select(q => new FormQuestionDto(q.Key, q.Label, q.Type, q.Required, q.Options,
            q.MapsTo == "field" ? fields.FirstOrDefault(f => f.Name == q.FieldName) is { } f ? "field:" + f.Id : "none" : q.MapsTo)).ToList();
        var (clean, error) = ProjectFormRules.CleanQuestions(questions, fields.ToDictionary(f => f.Id, f => f.Type));
        var title = form.Title?.Trim() ?? "";
        if (clean is null || error is not null || title.Length is 0 or > 120 || !ProjectFormService.Scopes.Contains(form.Audience ?? "")) return;
        await ProjectStatusService.EnsureStatusesAsync(db, projectId, ct);
        var statusId = form.StatusLabel is null ? null : await db.ProjectStatusOptions.AsNoTracking()
            .Where(o => o.ProjectId == projectId && o.Label == form.StatusLabel && o.Stage != "done").Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        db.ProjectForms.Add(new ProjectForm
        {
            Id = Guid.NewGuid(), ProjectId = projectId, IsOpen = false, Title = title, Intro = (form.Intro ?? "").Trim(),
            AudienceScope = form.Audience!, AssigneeId = null, IntakeGroupId = GroupIdByName(groups, form.GroupName), InitialStatusOptionId = statusId,
            QuestionsJson = JsonSerializer.Serialize(clean, Json), CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync(ct);
    }

    private static async Task CloneViewsAsync(IPopDbContext db, string? json, Guid projectId, Guid actorId, IReadOnlyList<ProjectGroup> groups, DateTime now, CancellationToken ct)
    {
        var views = Deserialize<List<TplView>>(json);
        if (views is null) return;
        var sort = 0;
        foreach (var v in views.Take(MaxViews))
        {
            var name = v.Name?.Trim() ?? "";
            if (name.Length is 0 or > 40 || ParseObject(v.State) is not { } state) continue;
            StripIds(state);
            if (GroupIdByName(groups, v.GroupName) is { } gid) state["groupId"] = gid.ToString();
            if (ProjectService.SanitizeViewState(state.ToJsonString()) is not { } clean) continue;
            db.ProjectSavedViews.Add(new ProjectSavedView
                { Id = Guid.NewGuid(), ProjectId = projectId, OwnerId = actorId, Name = name, IsShared = true, StateJson = clean, SortOrder = (++sort) * 100, CreatedAt = now });
        }
        await db.SaveChangesAsync(ct);
    }

    private static JsonObject? ParseObject(string? json)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return null; }
    }
}
