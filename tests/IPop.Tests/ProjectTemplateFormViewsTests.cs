using System.Text.Json;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Theme D: "Save as template" also carries the request form and the shared views, each part can be left out, and a project made
/// from the template gets them back (form switched off, shared views of the creator, no submissions, nobody named).
public sealed class ProjectTemplateFormViewsTests
{
    private sealed class Env : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Owner, Member, Outsider;
        public readonly Guid P;
        public readonly Guid FieldCost, GroupBuild;
        public Env()
        {
            Owner = T.AddUser("TF_O"); Member = T.AddUser("TF_M"); Outsider = T.AddUser("TF_Z");
            P = new ProjectService(T.Verify()).CreateProjectAsync(Owner.Id, new CreateProjectRequest("TF", null, 2026, Owner.Id, null, null, null, null), default).Result.Project!.Id;
            T.AddProjectMember(P, Member.Id);
            var group = new ProjectGroup { Id = Guid.NewGuid(), ProjectId = P, Name = "Build", Color = "#00c875", SortOrder = 500 };
            var field = new ProjectField { Id = Guid.NewGuid(), ProjectId = P, Name = "Cost", Type = "Number", SortOrder = 0, CreatedAt = DateTime.UtcNow };
            T.Db.ProjectGroups.Add(group); T.Db.ProjectFields.Add(field); T.Db.SaveChanges();
            GroupBuild = group.Id; FieldCost = field.Id;
        }
        public ProjectTemplateService Svc() { var db = T.Verify(); return new ProjectTemplateService(db, new ProjectService(db)); }
        public void Dispose() => T.Dispose();

        public async Task SetUpFormAsync()
        {
            await ProjectStatusService.EnsureStatusesAsync(T.Db, P, default);
            var doing = T.Verify().ProjectStatusOptions.First(o => o.ProjectId == P && o.Stage == "doing");
            var r = await new ProjectFormService(T.Verify()).SaveAsync(P, Owner.Id, new SaveProjectFormRequest(true, "Ask us", "Tell us", "everyone", Member.Id,
            [
                new("what", "What", "text", true, null, "title"),
                new("cost", "How much", "number", false, null, $"field:{FieldCost}"),
                new("who", "Who", "person", false, null, "owner"),
                new("urg", "How urgent", "choice", false, ["Low", "High"], "priority"),
            ], GroupBuild, doing.Id), default);
            Assert.True(r.Success, r.Error);
            Assert.True((await new ProjectFormService(T.Verify()).SubmitAsync(P, Member.Id, new SubmitFormRequest(new() { ["what"] = "First request" }), default)).Success);
        }

        public void AddView(string name, bool shared, string state, Guid? owner = null)
        {
            T.Db.ProjectSavedViews.Add(new ProjectSavedView { Id = Guid.NewGuid(), ProjectId = P, OwnerId = owner ?? Owner.Id, Name = name, IsShared = shared, StateJson = state, SortOrder = 100, CreatedAt = DateTime.UtcNow });
            T.Db.SaveChanges();
        }
        public async Task<ProjectTemplate> SaveTemplateAsync(CreateProjectTemplateRequest req)
        {
            var r = await Svc().CreateAsync(Owner.Id, req, default);
            Assert.True(r.Error is null, r.Error);
            return await T.Verify().ProjectTemplates.SingleAsync(t => t.Id == r.Value!.Id);
        }
    }

    private static CreateProjectTemplateRequest Req(Guid source, string name = "Tpl", bool form = true, bool views = true, bool statuses = true, bool columns = true) =>
        new(name, null, source, Visibility: "private", IncludeForm: form, IncludeViews: views, IncludeStatuses: statuses, IncludeColumns: columns);

    [Fact]
    public async Task Save_keeps_the_form_and_the_shared_views_by_name_without_people_or_ids()
    {
        using var e = new Env();
        await e.SetUpFormAsync();
        e.AddView("Late this week", true, $"{{\"tab\":\"0\",\"overdue\":true,\"groupId\":\"{e.GroupBuild}\",\"assigneeId\":\"{e.Member.Id}\",\"myTasks\":true}}");
        e.AddView("Only mine", false, "{\"tab\":\"0\",\"overdue\":true}");
        var tpl = await e.SaveTemplateAsync(Req(e.P));

        Assert.NotNull(tpl.FormJson); Assert.NotNull(tpl.ViewsJson);
        Assert.DoesNotContain(e.Member.Id.ToString(), tpl.FormJson!);          // the assignee is not named
        Assert.DoesNotContain(e.FieldCost.ToString(), tpl.FormJson!);          // a column is kept by name
        Assert.Contains("Cost", tpl.FormJson!); Assert.Contains("Build", tpl.FormJson!);
        Assert.DoesNotContain(e.Member.Id.ToString(), tpl.ViewsJson!);         // no person filter in a shared view
        Assert.DoesNotContain(e.GroupBuild.ToString(), tpl.ViewsJson!);
        Assert.Contains("Late this week", tpl.ViewsJson!);
        Assert.DoesNotContain("Only mine", tpl.ViewsJson!);                    // a private view never travels
        Assert.Contains("overdue", tpl.ViewsJson!);
    }

    [Fact]
    public async Task Each_part_can_be_left_out()
    {
        using var e = new Env();
        await e.SetUpFormAsync();
        e.AddView("Shared", true, "{\"tab\":\"0\"}");
        var tpl = await e.SaveTemplateAsync(Req(e.P, form: false, views: false, statuses: false, columns: false));
        Assert.Null(tpl.FormJson); Assert.Null(tpl.ViewsJson); Assert.Null(tpl.StatusesJson); Assert.Null(tpl.FieldsJson);
        var withAll = await e.SaveTemplateAsync(Req(e.P, "All"));
        Assert.NotNull(withAll.StatusesJson); Assert.NotNull(withAll.FieldsJson);
    }

    [Fact]
    public async Task A_project_without_a_form_or_shared_views_saves_null_for_both()
    {
        using var e = new Env();
        e.AddView("Only mine", false, "{\"tab\":\"0\"}");
        var tpl = await e.SaveTemplateAsync(Req(e.P));
        Assert.Null(tpl.FormJson); Assert.Null(tpl.ViewsJson);
    }

    [Fact]
    public async Task A_new_project_gets_a_switched_off_form_and_the_shared_views_but_no_submissions()
    {
        using var e = new Env();
        await e.SetUpFormAsync();
        e.AddView("Late this week", true, $"{{\"tab\":\"0\",\"overdue\":true,\"groupId\":\"{e.GroupBuild}\",\"cols\":{{\"order\":[\"task\"]}},\"collapsed\":[\"{e.GroupBuild}\"]}}");
        e.AddView("Board", true, "{\"tab\":\"1\"}", e.Member.Id);
        var tpl = await e.SaveTemplateAsync(Req(e.P));

        var made = await e.Svc().CreateProjectAsync(e.Owner.Id, new CreateProjectFromTemplateRequest(tpl.Id, "Copy", null, 2027, e.Owner.Id, new DateTime(2027, 1, 4), null), default);
        Assert.True(made.Error is null, made.Error);
        var np = made.Value!.Id;
        using var db = e.T.Verify();

        var form = await db.ProjectForms.SingleAsync(f => f.ProjectId == np);
        Assert.False(form.IsOpen);                                   // starts switched off
        Assert.Equal("Ask us", form.Title); Assert.Equal("everyone", form.AudienceScope);
        Assert.Null(form.AssigneeId);                                // nobody specific
        Assert.Equal(await db.ProjectGroups.Where(g => g.ProjectId == np && g.Name == "Build").Select(g => (Guid?)g.Id).SingleAsync(), form.IntakeGroupId);
        Assert.Equal("doing", (await db.ProjectStatusOptions.SingleAsync(o => o.Id == form.InitialStatusOptionId)).Stage);
        var questions = ProjectFormService.Parse(form.QuestionsJson);
        Assert.Equal(["title", $"field:{await db.ProjectFields.Where(f => f.ProjectId == np && f.Name == "Cost").Select(f => f.Id).SingleAsync()}", "owner", "priority"], questions.Select(q => q.MapsTo));
        Assert.Equal(0, await db.ProjectFormSubmissions.CountAsync(s => s.ProjectId == np));
        Assert.Equal(1, await db.ProjectFormSubmissions.CountAsync(s => s.ProjectId == e.P));   // the source keeps its own

        var views = await db.ProjectSavedViews.Where(v => v.ProjectId == np).ToListAsync();
        Assert.All(views, v => { Assert.True(v.IsShared); Assert.Equal(e.Owner.Id, v.OwnerId); });
        Assert.Equal(["Board", "Late this week"], views.Select(v => v.Name).Order());   // every shared view, whoever made it; the creator owns the copies
    }

    [Fact]
    public async Task Cloned_views_point_at_the_new_projects_groups_and_drop_old_ids()
    {
        using var e = new Env();
        e.AddView("Build only", true, $"{{\"tab\":\"0\",\"groupId\":\"{e.GroupBuild}\",\"search\":\"printer\"}}");
        var tpl = await e.SaveTemplateAsync(Req(e.P));
        var made = await e.Svc().CreateProjectAsync(e.Owner.Id, new CreateProjectFromTemplateRequest(tpl.Id, "Copy", null, 2027, e.Owner.Id, new DateTime(2027, 1, 4), null), default);
        using var db = e.T.Verify();
        var view = await db.ProjectSavedViews.SingleAsync(v => v.ProjectId == made.Value!.Id);
        var state = JsonDocument.Parse(view.StateJson).RootElement;
        var newBuild = await db.ProjectGroups.Where(g => g.ProjectId == made.Value!.Id && g.Name == "Build").Select(g => g.Id).SingleAsync();
        Assert.Equal(newBuild.ToString(), state.GetProperty("groupId").GetString());
        Assert.NotEqual(e.GroupBuild.ToString(), state.GetProperty("groupId").GetString());
        Assert.Equal("printer", state.GetProperty("search").GetString());
    }

    [Fact]
    public async Task A_template_drops_a_status_option_id_from_a_shared_view_but_keeps_a_stage_word()
    {
        using var e = new Env();
        e.AddView("By option", true, $"{{\"tab\":\"1\",\"status\":\"{Guid.NewGuid()}\",\"overdue\":true}}");
        e.AddView("By stage", true, "{\"tab\":\"1\",\"status\":\"doing\"}");
        var tpl = await e.SaveTemplateAsync(Req(e.P));
        var saved = JsonDocument.Parse(tpl.ViewsJson!).RootElement.EnumerateArray().ToDictionary(v => v.GetProperty("name").GetString()!, v => JsonDocument.Parse(v.GetProperty("state").GetString()!).RootElement);
        Assert.False(saved["By option"].TryGetProperty("status", out _));
        Assert.True(saved["By option"].GetProperty("overdue").GetBoolean());
        Assert.Equal("doing", saved["By stage"].GetProperty("status").GetString());

        // an older template that still carries an option id loses it when the project is made
        using (var db = e.T.Verify())
        {
            var row = await db.ProjectTemplates.SingleAsync(t => t.Id == tpl.Id);
            row.ViewsJson = $"[{{\"name\":\"Old\",\"state\":\"{{\\\"tab\\\":\\\"1\\\",\\\"status\\\":\\\"{Guid.NewGuid()}\\\"}}\"}}]";
            await db.SaveChangesAsync();
        }
        var made = await e.Svc().CreateProjectAsync(e.Owner.Id, new CreateProjectFromTemplateRequest(tpl.Id, "Copy", null, 2027, e.Owner.Id, new DateTime(2027, 1, 4), null), default);
        Assert.True(made.Error is null, made.Error);
        var view = await e.T.Verify().ProjectSavedViews.SingleAsync(v => v.ProjectId == made.Value!.Id);
        Assert.DoesNotContain("status", view.StateJson);
    }

    [Fact]
    public async Task A_broken_or_old_template_still_makes_a_project()
    {
        using var e = new Env();
        var tpl = await e.SaveTemplateAsync(Req(e.P));
        using (var db = e.T.Verify())
        {
            var row = await db.ProjectTemplates.SingleAsync(t => t.Id == tpl.Id);
            row.FormJson = "{not json"; row.ViewsJson = "[{\"name\":\"\",\"state\":\"{}\"},{\"name\":\"ok\",\"state\":\"nope\"}]";
            await db.SaveChangesAsync();
        }
        var made = await e.Svc().CreateProjectAsync(e.Owner.Id, new CreateProjectFromTemplateRequest(tpl.Id, "Copy", null, 2027, e.Owner.Id, new DateTime(2027, 1, 4), null), default);
        Assert.True(made.Error is null, made.Error);
        using var v = e.T.Verify();
        Assert.False(await v.ProjectForms.AnyAsync(f => f.ProjectId == made.Value!.Id));
        Assert.False(await v.ProjectSavedViews.AnyAsync(x => x.ProjectId == made.Value!.Id));
    }

    [Fact]
    public async Task Built_in_templates_carry_no_form_or_views()
    {
        using var e = new Env();
        await BuiltInProjectTemplates.EnsureSeededAsync(e.T.Verify());
        using var db = e.T.Verify();
        Assert.All(await db.ProjectTemplates.Where(t => t.IsBuiltIn).ToListAsync(), t => { Assert.Null(t.FormJson); Assert.Null(t.ViewsJson); });
        var made = await e.Svc().CreateProjectAsync(e.Owner.Id, new CreateProjectFromTemplateRequest(BuiltInProjectTemplates.ItProcurementId, "From built-in", null, 2027, e.Owner.Id, new DateTime(2027, 1, 4), null), default);
        Assert.True(made.Error is null, made.Error);
        Assert.False(await e.T.Verify().ProjectForms.AnyAsync(f => f.ProjectId == made.Value!.Id));
    }

    // ───────────── the Include list ─────────────

    [Fact]
    public async Task Preview_lists_what_the_template_would_carry()
    {
        using var e = new Env();
        await e.SetUpFormAsync();
        e.AddView("Late this week", true, "{\"tab\":\"0\"}");
        e.AddView("Only mine", false, "{\"tab\":\"0\"}");
        var r = await e.Svc().PreviewAsync(e.Member.Id, e.P, default);
        var p = r.Value!;
        Assert.Contains(p.Groups, g => g.Name == "Build");
        Assert.Contains(p.Columns, c => c.Name == "Cost" && c.Type == "Number");
        Assert.NotEmpty(p.Statuses);
        Assert.Equal(("Ask us", 4), (p.Form!.Title, p.Form.QuestionCount));
        Assert.Equal(["Late this week"], p.SharedViews);
    }

    [Fact]
    public async Task Preview_is_for_members_only_and_a_missing_project_is_not_found()
    {
        using var e = new Env();
        Assert.Equal("forbidden", (await e.Svc().PreviewAsync(e.Outsider.Id, e.P, default)).Error);
        Assert.Equal("not_found", (await e.Svc().PreviewAsync(e.Owner.Id, Guid.NewGuid(), default)).Error);
        Assert.Null((await e.Svc().PreviewAsync(e.Owner.Id, e.P, default)).Value!.Form);
    }
}
