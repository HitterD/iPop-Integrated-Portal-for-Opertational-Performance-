using System.Text.Json;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Projects;
using Xunit;

namespace IPop.Tests;

/// Theme D1, request form on the service: answer types Number / Yes-No / Person, Priority and Owner as what an answer fills, the
/// group and status a request starts in. Every answer is checked on the server (type, choices, person), never only in the UI.
public class ProjectFormDServiceTests
{
    private sealed class Env : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Owner, Member, Other, Viewer, Outsider;
        public readonly Guid P;
        public Env()
        {
            Owner = T.AddUser("FD_O"); Member = T.AddUser("FD_M"); Other = T.AddUser("FD_X"); Viewer = T.AddUser("FD_V"); Outsider = T.AddUser("FD_Z");
            P = new ProjectService(T.Verify()).CreateProjectAsync(Owner.Id, new CreateProjectRequest("FD", null, 2026, Owner.Id, null, null, null, null), default).Result.Project!.Id;
            T.AddProjectMember(P, Member.Id); T.AddProjectMember(P, Other.Id); T.AddProjectMember(P, Viewer.Id, "viewer");
        }
        public ProjectFormService Form() => new(T.Verify());
        public Guid FieldOf(string type, string name = "F")
        {
            var f = new ProjectField { Id = Guid.NewGuid(), ProjectId = P, Name = name, Type = type, SortOrder = 0, CreatedAt = DateTime.UtcNow };
            T.Db.ProjectFields.Add(f); T.Db.SaveChanges();
            return f.Id;
        }
        public void Dispose() => T.Dispose();
    }

    private static FormQuestionDto Title => new("what", "What", "text", true, null, "title");
    private static SaveProjectFormRequest Save(Guid? group = null, Guid? status = null, params FormQuestionDto[] more) =>
        new(true, "Ask", "", "everyone", null, [Title, .. more], group, status);
    private static SubmitFormRequest Answers(params (string, string)[] a) => new(a.ToDictionary(x => x.Item1, x => x.Item2));
    private static async Task<ProjectTask> TaskOf(Env e, Guid id) => await Task.FromResult(e.T.Verify().ProjectTasks.Single(t => t.Id == id));

    // ───────────── saving the questions ─────────────

    [Theory]
    [InlineData("number", "none")] [InlineData("yesno", "description")] [InlineData("person", "owner")] [InlineData("person", "none")]
    public async Task Save_accepts_the_new_types(string type, string maps)
    {
        using var e = new Env();
        var r = await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null, new FormQuestionDto("q", "Q", type, false, null, maps)), default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(type, r.Value!.Questions[1].Type);
    }

    [Theory]
    [InlineData("number", "dueDate")]      // a due date needs a date
    [InlineData("number", "priority")]     // priority needs choices
    [InlineData("text", "owner")]          // owner needs a person
    [InlineData("person", "title")]
    [InlineData("yesno", "priority")]
    [InlineData("choice", "owner")]
    public async Task Save_refuses_a_type_that_cannot_fill_the_column(string type, string maps)
    {
        using var e = new Env();
        var q = new FormQuestionDto("q", "Q", type, false, type == "choice" ? ["A", "B"] : null, maps);
        Assert.Equal("invalid_mapping", (await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null, q), default)).Error);
    }

    [Fact]
    public async Task Save_priority_needs_priority_choices_and_each_column_is_filled_once()
    {
        using var e = new Env();
        var form = e.Form();
        Assert.Equal("invalid_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, new FormQuestionDto("p", "P", "choice", false, ["Red", "Blue"], "priority")), default)).Error);
        var ok = await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, new FormQuestionDto("p", "P", "choice", false, ["Low", "Medium", "HIGH"], "priority")), default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("duplicate_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null,
            new FormQuestionDto("p", "P", "choice", false, ["Low"], "priority"), new FormQuestionDto("p2", "P2", "choice", false, ["High"], "priority")), default)).Error);
        Assert.Equal("duplicate_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null,
            new FormQuestionDto("o", "O", "person", false, null, "owner"), new FormQuestionDto("o2", "O2", "person", false, null, "owner")), default)).Error);
    }

    [Fact]
    public async Task Save_new_types_must_fit_the_custom_column_they_fill()
    {
        using var e = new Env();
        var number = e.FieldOf("Number", "Cost"); var check = e.FieldOf("Checkbox", "Needs PC"); var who = e.FieldOf("Person", "Contact"); var date = e.FieldOf("Date", "When");
        var form = e.Form();
        FormQuestionDto Q(string type, Guid field) => new("q", "Q", type, false, null, "field:" + field);
        Assert.True((await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("number", number)), default)).Success);
        Assert.True((await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("yesno", check)), default)).Success);
        Assert.True((await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("person", who)), default)).Success);
        Assert.Equal("invalid_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("number", date)), default)).Error);
        Assert.Equal("invalid_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("yesno", number)), default)).Error);
        Assert.Equal("invalid_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("person", check)), default)).Error);
        Assert.Equal("invalid_mapping", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, null, Q("number", Guid.NewGuid())), default)).Error);
    }

    [Fact]
    public async Task Save_checks_the_target_group_and_status()
    {
        using var e = new Env();
        var form = e.Form();
        var other = new ProjectService(e.T.Verify()).CreateProjectAsync(e.Owner.Id, new CreateProjectRequest("Other", null, 2026, e.Owner.Id, null, null, null, null), default).Result.Project!.Id;
        var foreignGroup = e.T.Verify().ProjectGroups.First(g => g.ProjectId == other).Id;
        Assert.Equal("invalid_group", (await form.SaveAsync(e.P, e.Owner.Id, Save(foreignGroup), default)).Error);

        await ProjectStatusService.EnsureStatusesAsync(e.T.Db, e.P, default);
        await ProjectStatusService.EnsureStatusesAsync(e.T.Db, other, default);
        var done = e.T.Verify().ProjectStatusOptions.First(o => o.ProjectId == e.P && o.Stage == "done").Id;
        var foreign = e.T.Verify().ProjectStatusOptions.First(o => o.ProjectId == other).Id;
        Assert.Equal("invalid_status", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, done), default)).Error);
        Assert.Equal("invalid_status", (await form.SaveAsync(e.P, e.Owner.Id, Save(null, foreign), default)).Error);

        var group = e.T.Verify().ProjectGroups.First(g => g.ProjectId == e.P).Id;
        var doing = e.T.Verify().ProjectStatusOptions.First(o => o.ProjectId == e.P && o.Stage == "doing").Id;
        var saved = (await form.SaveAsync(e.P, e.Owner.Id, Save(group, doing), default)).Value!;
        Assert.Equal(group, saved.IntakeGroupId);
        Assert.Equal(doing, saved.InitialStatusOptionId);
    }

    [Fact]
    public async Task Only_owner_and_managers_change_the_form()
    {
        using var e = new Env();
        var q = new FormQuestionDto("n", "N", "number", false, null, "none");
        Assert.Equal("forbidden", (await e.Form().SaveAsync(e.P, e.Member.Id, Save(null, null, q), default)).Error);
        Assert.Equal("forbidden", (await e.Form().SaveAsync(e.P, e.Viewer.Id, Save(null, null, q), default)).Error);
        Assert.Equal("forbidden", (await e.Form().SaveAsync(e.P, e.Outsider.Id, Save(null, null, q), default)).Error);
    }

    // ───────────── submitting ─────────────

    [Fact]
    public async Task Submit_number_yesno_and_person_are_checked_on_the_server()
    {
        using var e = new Env();
        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null,
            new FormQuestionDto("cost", "Cost", "number", false, null, "none"),
            new FormQuestionDto("pc", "Needs PC", "yesno", true, null, "none"),
            new FormQuestionDto("who", "Contact", "person", false, null, "none")), default);
        async Task<string?> Err(params (string, string)[] a) => (await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(a), default)).Error;
        var good = ("what", "Printer"); var pc = ("pc", "yes");

        Assert.Equal("invalid_number", await Err(good, pc, ("cost", "abc")));
        Assert.Equal("invalid_number", await Err(good, pc, ("cost", "1e5")));
        Assert.Equal("invalid_number", await Err(good, pc, ("cost", "4.500.000")));
        Assert.Equal("invalid_number", await Err(good, pc, ("cost", new string('9', 40))));
        Assert.Equal("invalid_yesno", await Err(good, ("pc", "maybe")));
        Assert.Equal("required_missing", await Err(good));                                   // Yes / no is required
        Assert.Equal("invalid_person", await Err(good, pc, ("who", "not-a-guid")));
        Assert.Equal("invalid_person", await Err(good, pc, ("who", Guid.NewGuid().ToString())));
        Assert.Equal("invalid_person", await Err(good, pc, ("who", e.Viewer.Id.ToString())));     // a viewer cannot do tasks
        Assert.Equal("invalid_person", await Err(good, pc, ("who", e.Outsider.Id.ToString())));   // not in the project
        Assert.Null(await Err(good, pc, ("cost", "4500000.50"), ("who", e.Other.Id.ToString())));
        Assert.Null(await Err(good, ("pc", "NO")));
    }

    [Fact]
    public async Task Submit_writes_new_answers_into_the_description_in_words()
    {
        using var e = new Env();
        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null,
            new FormQuestionDto("cost", "Cost", "number", false, null, "none"),
            new FormQuestionDto("pc", "Needs PC", "yesno", false, null, "none"),
            new FormQuestionDto("who", "Contact", "person", false, null, "none")), default);
        var r = await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "Printer"), ("cost", "4500000"), ("pc", "yes"), ("who", e.Other.Id.ToString())), default);
        var desc = (await TaskOf(e, r.Value!.TaskId)).Description!;
        Assert.Contains("Cost: 4500000", desc);
        Assert.Contains("Needs PC: Yes", desc);
        Assert.Contains($"Contact: {e.Other.Name}", desc);
        Assert.DoesNotContain(e.Other.Id.ToString(), desc);   // the id is never shown as text
    }

    [Fact]
    public async Task Submit_priority_is_stored_lower_case_and_the_chosen_owner_beats_the_form_assignee()
    {
        using var e = new Env();
        var saved = await e.Form().SaveAsync(e.P, e.Owner.Id, new SaveProjectFormRequest(true, "Ask", "", "project", e.Member.Id,
        [
            Title, new FormQuestionDto("urg", "How urgent?", "choice", false, ["Low", "Medium", "High"], "priority"),
            new FormQuestionDto("own", "Who does it?", "person", false, null, "owner")
        ]), default);
        Assert.True(saved.Success, saved.Error);

        var withOwner = await e.Form().SubmitAsync(e.P, e.Other.Id, Answers(("what", "A"), ("urg", "High"), ("own", e.Owner.Id.ToString())), default);
        var t1 = await TaskOf(e, withOwner.Value!.TaskId);
        Assert.Equal("high", t1.Priority);
        Assert.Equal([e.Owner.Id], e.T.Verify().ProjectTaskAssignees.Where(a => a.TaskId == t1.Id).Select(a => a.UserId));

        var without = await e.Form().SubmitAsync(e.P, e.Other.Id, Answers(("what", "B")), default);
        var t2 = await TaskOf(e, without.Value!.TaskId);
        Assert.Null(t2.Priority);
        Assert.Equal([e.Member.Id], e.T.Verify().ProjectTaskAssignees.Where(a => a.TaskId == t2.Id).Select(a => a.UserId));   // the form's own assignee

        Assert.Equal("invalid_choice", (await e.Form().SubmitAsync(e.P, e.Other.Id, Answers(("what", "C"), ("urg", "Critical")), default)).Error);
    }

    [Fact]
    public async Task Submit_lands_in_the_chosen_group_and_status_and_falls_back_when_they_are_gone()
    {
        using var e = new Env();
        await ProjectStatusService.EnsureStatusesAsync(e.T.Db, e.P, default);
        var doing = e.T.Verify().ProjectStatusOptions.First(o => o.ProjectId == e.P && o.Stage == "doing");
        var group = new ProjectGroup { Id = Guid.NewGuid(), ProjectId = e.P, Name = "Triage", Color = "#0A84FF", SortOrder = 500 };
        e.T.Db.ProjectGroups.Add(group); e.T.Db.SaveChanges();
        await e.Form().SaveAsync(e.P, e.Owner.Id, new SaveProjectFormRequest(true, "Ask", "", "project", null, [Title], group.Id, doing.Id), default);

        var t = await TaskOf(e, (await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "A")), default)).Value!.TaskId);
        Assert.Equal(group.Id, t.GroupId);
        Assert.Equal(doing.Id, t.StatusOptionId);
        Assert.Equal("doing", t.Status);

        // the group and the status are deleted later: requests still land (Intake / Not started)
        var db = e.T.Db;
        db.ProjectTasks.RemoveRange(db.ProjectTasks.Where(x => x.GroupId == group.Id)); db.SaveChanges();
        db.ProjectGroups.Remove(group); db.ProjectStatusOptions.Remove(db.ProjectStatusOptions.First(o => o.Id == doing.Id)); db.SaveChanges();
        var t2 = await TaskOf(e, (await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "B")), default)).Value!.TaskId);
        Assert.Equal("Intake", e.T.Verify().ProjectGroups.Single(g => g.Id == t2.GroupId).Name);
        Assert.Equal("todo", t2.Status);
    }

    [Fact]
    public async Task Submit_stores_new_answers_in_their_custom_columns()
    {
        using var e = new Env();
        var number = e.FieldOf("Number", "Cost"); var check = e.FieldOf("Checkbox", "Needs PC"); var who = e.FieldOf("Person", "Contact");
        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null,
            new FormQuestionDto("c", "Cost", "number", false, null, "field:" + number),
            new FormQuestionDto("p", "Needs PC", "yesno", false, null, "field:" + check),
            new FormQuestionDto("w", "Contact", "person", false, null, "field:" + who)), default);
        var r = await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "A"), ("c", "12.50"), ("p", "yes"), ("w", e.Other.Id.ToString())), default);
        var values = e.T.Verify().ProjectTaskFieldValues.Where(v => v.ProjectTaskId == r.Value!.TaskId).ToDictionary(v => v.ProjectFieldId, v => v.Value);
        Assert.Equal("12.50", values[number]);
        Assert.Equal("true", values[check]);
        Assert.Equal(e.Other.Id.ToString(), values[who]);

        var no = await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "B"), ("p", "no")), default);
        Assert.DoesNotContain(e.T.Verify().ProjectTaskFieldValues, v => v.ProjectTaskId == no.Value!.TaskId && v.ProjectFieldId == check);   // "No" = no value row
    }

    // ───────────── what the requester is given ─────────────

    [Fact]
    public async Task Public_form_lists_people_only_for_a_person_question_and_never_a_nik_or_position()
    {
        using var e = new Env();
        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(), default);
        Assert.Null((await e.Form().GetPublicAsync(e.P, e.Member.Id, default)).Value!.People);

        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null, new FormQuestionDto("w", "Contact", "person", false, null, "owner")), default);
        var form = (await e.Form().GetPublicAsync(e.P, e.Member.Id, default)).Value!;
        var ids = form.People!.Select(p => p.Id).ToHashSet();
        Assert.Contains(e.Owner.Id, ids); Assert.Contains(e.Member.Id, ids); Assert.Contains(e.Other.Id, ids);
        Assert.DoesNotContain(e.Viewer.Id, ids);       // viewers cannot be an owner
        Assert.DoesNotContain(e.Outsider.Id, ids);

        var json = JsonSerializer.Serialize(form, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("nik", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"" + e.Owner.Nik + "\"", json);   // the NIK as a value (the name only contains it as a word)
        Assert.DoesNotContain("position", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Equal_names_are_told_apart_by_department_then_email()
    {
        using var e = new Env();
        e.T.Db.Users.Find(e.Other.Id)!.Name = e.Member.Name;
        var ict = e.T.EnsureDepartment("ICT", "ICT"); var hc = e.T.EnsureDepartment("HC", "Human Capital");
        e.T.AssignDepartment(e.Member.Id, ict.Id); e.T.AssignDepartment(e.Other.Id, hc.Id); e.T.Db.SaveChanges();
        await e.Form().SaveAsync(e.P, e.Owner.Id, Save(null, null, new FormQuestionDto("w", "Contact", "person", false, null, "owner")), default);
        var people = (await e.Form().GetPublicAsync(e.P, e.Owner.Id, default)).Value!.People!.Where(p => p.Name == e.Member.Name).ToList();
        Assert.Equal(["Human Capital", "ICT"], people.Select(p => p.Detail).Order());

        e.T.AssignDepartment(e.Other.Id, ict.Id); e.T.Db.SaveChanges();   // same name, same department: the email decides
        var again = (await e.Form().GetPublicAsync(e.P, e.Owner.Id, default)).Value!.People!.Where(p => p.Name == e.Member.Name).ToList();
        Assert.Equal([e.Member.Email, e.Other.Email], again.Select(p => p.Detail).Order());
    }

    [Fact]
    public async Task The_audience_and_the_hourly_limit_still_guard_the_new_questions()
    {
        using var e = new Env();
        await e.Form().SaveAsync(e.P, e.Owner.Id, new SaveProjectFormRequest(true, "Ask", "", "project", null,
            [Title, new FormQuestionDto("n", "N", "number", false, null, "none")]), default);
        Assert.Equal("forbidden", (await e.Form().SubmitAsync(e.P, e.Outsider.Id, Answers(("what", "x"), ("n", "1")), default)).Error);
        for (var i = 0; i < ProjectFormService.MaxSubmissionsPerHour; i++)
            Assert.True((await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "n" + i), ("n", i.ToString())), default)).Success);
        Assert.Equal("rate_limited", (await e.Form().SubmitAsync(e.P, e.Member.Id, Answers(("what", "more"), ("n", "1")), default)).Error);
    }
}
