using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Theme A2: status sets. Built-ins are global and read-only, a team set is visible to its creator and the
/// creator's department and only the creator changes it, applying a set goes through the same save as
/// PUT /statuses (so its validation and the "tasks of a removed status move" rule hold).
public sealed class ProjectStatusSetTests
{
    private sealed class World : IDisposable
    {
        public TestDb T = new();
        public Department Ict, Hc;
        public User Ratna, Dewi, Budi, Eka;   // Ratna + Dewi: ICT; Budi: HC; Eka: no department
        public World()
        {
            Ict = new Department { Id = Guid.NewGuid(), Code = "ICT", Name = "ICT" };
            Hc = new Department { Id = Guid.NewGuid(), Code = "HC", Name = "Human Capital" };
            T.Db.Departments.AddRange(Ict, Hc);
            T.Db.SaveChanges();
            Ratna = Person("R1", Ict); Dewi = Person("D2", Ict); Budi = Person("B3", Hc); Eka = Person("E4", null);
            ProjectStatusSetService.EnsureSeededAsync(T.Db, default).GetAwaiter().GetResult();
        }
        private User Person(string nik, Department? d)
        {
            var u = T.AddUser(nik);
            u.DepartmentId = d?.Id;
            T.Db.SaveChanges();
            return u;
        }
        public ProjectStatusSetService Sets() => new(T.Verify());
        public ProjectService Projects() => new(T.Verify());
        public void Dispose() => T.Dispose();
    }

    private static List<SaveStatusOptionRequest> Rows(params (string Label, string Color, string Stage)[] r) =>
        r.Select(x => new SaveStatusOptionRequest(null, x.Label, x.Color, x.Stage)).ToList();

    private static List<SaveStatusOptionRequest> IctRows() =>
        Rows(("Not started", "#c4c4c4", "todo"), ("Working on it", "#fdab3d", "doing"), ("Waiting vendor", "#a25ddc", "doing"), ("Done", "#00c875", "done"));

    private static async Task<Guid> NewProjectAsync(World w, User owner, Guid? setId = null)
    {
        var res = await w.Projects().CreateProjectAsync(owner.Id, new CreateProjectRequest("P", null, 2026, owner.Id, null, null, null, null, StatusSetId: setId), default);
        return res.Project!.Id;
    }

    // ── seed ──

    [Fact]
    public async Task Seed_adds_the_three_built_ins_once_and_repairs_a_drifted_one()
    {
        using var w = new World();
        await ProjectStatusSetService.EnsureSeededAsync(w.T.Db, default);
        await ProjectStatusSetService.EnsureSeededAsync(w.T.Db, default);
        var db = w.T.Verify();
        Assert.Equal(["Simple", "Standard", "Approval"], db.ProjectStatusSets.Where(s => s.IsBuiltIn).OrderBy(s => s.SortOrder).Select(s => s.Name).ToList());
        Assert.Equal(3, await db.ProjectStatusSets.CountAsync());

        var row = await db.ProjectStatusSets.SingleAsync(s => s.Id == ProjectStatusSetCatalog.SimpleId);
        row.Name = "Renamed"; row.StatusesJson = "[]";
        await db.SaveChangesAsync();
        await ProjectStatusSetService.EnsureSeededAsync(w.T.Verify(), default);
        Assert.Equal("Simple", (await w.T.Verify().ProjectStatusSets.SingleAsync(s => s.Id == ProjectStatusSetCatalog.SimpleId)).Name);
    }

    [Fact]
    public async Task Standard_is_exactly_what_a_blank_project_starts_with()
    {
        using var w = new World();
        var standard = await w.Sets().GetVisibleAsync(w.Ratna.Id, ProjectStatusSetCatalog.StandardId, default);
        Assert.Equal(ProjectStatusDefaults.Options.Select(o => (o.Label, o.Color, o.Stage)), standard!.Statuses.Select(s => (s.Label, s.Color, s.Stage)));
    }

    [Fact]
    public void Every_built_in_passes_the_server_status_rules()
    {
        foreach (var b in ProjectStatusSetCatalog.All)
        {
            var (_, error) = ProjectStatusRules.Validate(b.Statuses.Select(s => new SaveStatusOptionRequest(null, s.Label, s.Color, s.Stage)).ToList());
            Assert.Null(error);
        }
    }

    // ── visibility ──

    [Fact]
    public async Task List_shows_built_ins_my_sets_and_my_departments_sets_only()
    {
        using var w = new World();
        await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("ICT standard", IctRows()), default);
        await w.Sets().CreateAsync(w.Budi.Id, new SaveStatusSetRequest("HC flow", IctRows()), default);

        var ratna = await w.Sets().ListAsync(w.Ratna.Id, default);
        var dewi = await w.Sets().ListAsync(w.Dewi.Id, default);
        var budi = await w.Sets().ListAsync(w.Budi.Id, default);
        var eka = await w.Sets().ListAsync(w.Eka.Id, default);

        Assert.Equal(["Simple", "Standard", "Approval", "ICT standard"], ratna.Select(s => s.Name));
        Assert.Equal(["Simple", "Standard", "Approval", "ICT standard"], dewi.Select(s => s.Name));   // same department
        Assert.Equal(["Simple", "Standard", "Approval", "HC flow"], budi.Select(s => s.Name));       // other department sees only its own
        Assert.Equal(["Simple", "Standard", "Approval"], eka.Select(s => s.Name));                    // no department: nothing shared
        Assert.True(ratna.Single(s => s.Name == "ICT standard").Mine);
        Assert.False(dewi.Single(s => s.Name == "ICT standard").Mine);
        Assert.Equal("ICT", dewi.Single(s => s.Name == "ICT standard").DepartmentName);
        Assert.Equal("User R1", dewi.Single(s => s.Name == "ICT standard").CreatedByName);
        Assert.All(ratna.Where(s => s.IsBuiltIn), s => Assert.False(s.Mine));
    }

    [Fact]
    public async Task A_creator_without_a_department_keeps_the_set_to_themselves()
    {
        using var w = new World();
        await w.Sets().CreateAsync(w.Eka.Id, new SaveStatusSetRequest("Mine only", IctRows()), default);
        Assert.Contains(await w.Sets().ListAsync(w.Eka.Id, default), s => s.Name == "Mine only");
        foreach (var other in new[] { w.Ratna, w.Budi })
            Assert.DoesNotContain(await w.Sets().ListAsync(other.Id, default), s => s.Name == "Mine only");
    }

    [Fact]
    public async Task A_hidden_set_looks_missing()
    {
        using var w = new World();
        var made = (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("ICT standard", IctRows()), default)).Value!;
        Assert.Null(await w.Sets().GetVisibleAsync(w.Budi.Id, made.Id, default));
        Assert.Equal("not_found", (await w.Sets().UpdateAsync(w.Budi.Id, made.Id, new SaveStatusSetRequest("x", null), default)).Error);
        Assert.Equal("not_found", (await w.Sets().DeleteAsync(w.Budi.Id, made.Id, default)).Error);
    }

    // ── change / delete: creator only ──

    [Fact]
    public async Task Only_the_creator_changes_or_deletes_a_set_even_inside_the_department()
    {
        using var w = new World();
        var made = (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("ICT standard", IctRows()), default)).Value!;

        Assert.Equal("forbidden", (await w.Sets().UpdateAsync(w.Dewi.Id, made.Id, new SaveStatusSetRequest("Hijack", null), default)).Error);
        Assert.Equal("forbidden", (await w.Sets().DeleteAsync(w.Dewi.Id, made.Id, default)).Error);

        var renamed = await w.Sets().UpdateAsync(w.Ratna.Id, made.Id, new SaveStatusSetRequest("ICT flow", null), default);
        Assert.Equal("ICT flow", renamed.Value!.Name);
        Assert.Equal(4, renamed.Value.Statuses.Count);   // a rename keeps the statuses

        var changed = await w.Sets().UpdateAsync(w.Ratna.Id, made.Id, new SaveStatusSetRequest(null, Rows(("Open", "#c4c4c4", "todo"), ("Closed", "#00c875", "done"))), default);
        Assert.Equal(["Open", "Closed"], changed.Value!.Statuses.Select(s => s.Label));

        Assert.True((await w.Sets().DeleteAsync(w.Ratna.Id, made.Id, default)).Success);
        Assert.Null(await w.Sets().GetVisibleAsync(w.Ratna.Id, made.Id, default));
    }

    [Fact]
    public async Task Built_in_sets_are_read_only_for_everyone_including_admin()
    {
        using var w = new World();
        var admin = w.T.AddAdmin("ADM");
        foreach (var user in new[] { w.Ratna, admin })
        {
            Assert.Equal("built_in", (await w.Sets().UpdateAsync(user.Id, ProjectStatusSetCatalog.SimpleId, new SaveStatusSetRequest("X", null), default)).Error);
            Assert.Equal("built_in", (await w.Sets().DeleteAsync(user.Id, ProjectStatusSetCatalog.StandardId, default)).Error);
        }
        Assert.Equal(3, await w.T.Verify().ProjectStatusSets.CountAsync(s => s.IsBuiltIn));
    }

    // ── validation ──

    [Fact]
    public async Task Create_validates_name_and_statuses_with_the_project_rules()
    {
        using var w = new World();
        string? Err(string? name, List<SaveStatusOptionRequest>? rows) => w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest(name, rows), default).GetAwaiter().GetResult().Error;

        Assert.Equal("invalid_name", Err("  ", IctRows()));
        Assert.Equal("invalid_name", Err(new string('x', 61), IctRows()));
        Assert.Equal("invalid_label", Err("S", Rows(("", "#c4c4c4", "todo"), ("Done", "#00c875", "done"))));
        Assert.Equal("invalid_color", Err("S", Rows(("A", "red", "todo"), ("Done", "#00c875", "done"))));
        Assert.Equal("invalid_stage", Err("S", Rows(("A", "#c4c4c4", "later"), ("Done", "#00c875", "done"))));
        Assert.Equal("duplicate_label", Err("S", Rows(("A", "#c4c4c4", "todo"), ("a", "#fdab3d", "doing"), ("Done", "#00c875", "done"))));
        Assert.Equal("stage_required", Err("S", Rows(("A", "#c4c4c4", "doing"), ("Done", "#00c875", "done"))));
        Assert.Equal("stage_required", Err("S", Rows(("A", "#c4c4c4", "todo"), ("B", "#fdab3d", "doing"))));
        Assert.Equal("too_many", Err("S", Enumerable.Range(0, ProjectStatusDefaults.MaxOptions + 1).Select(i => new SaveStatusOptionRequest(null, "S" + i, "#c4c4c4", i == 0 ? "todo" : "done")).ToList()));
        Assert.Equal(0, await w.T.Verify().ProjectStatusSets.CountAsync(s => !s.IsBuiltIn));
    }

    [Fact]
    public async Task A_name_is_unique_per_person_and_a_person_keeps_at_most_30()
    {
        using var w = new World();
        Assert.True((await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("Flow", IctRows()), default)).Success);
        Assert.Equal("duplicate_name", (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("flow", IctRows()), default)).Error);
        Assert.True((await w.Sets().CreateAsync(w.Dewi.Id, new SaveStatusSetRequest("Flow", IctRows()), default)).Success);   // another person may reuse it
        for (var i = 0; i < ProjectStatusSetCatalog.MaxPerOwner - 1; i++)
            Assert.True((await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("S" + i, IctRows()), default)).Success);
        Assert.Equal("too_many_sets", (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("One more", IctRows()), default)).Error);
    }

    // ── apply to a project ──

    [Fact]
    public async Task Apply_replaces_the_projects_statuses_and_keeps_every_task_in_its_group()
    {
        using var w = new World();
        var project = await NewProjectAsync(w, w.Ratna);
        var statuses = new ProjectStatusService(w.T.Verify());
        var current = (await statuses.GetAsync(project, w.Ratna.Id, default)).Data!;
        async Task<ProjectTaskDto> Task(string title, string label) =>
            (await w.Projects().CreateTaskAsync(w.Ratna.Id, new CreateTaskRequest(project, null, title, null, "todo", null, null, null, null, null, null, StatusOptionId: current.Single(o => o.Label == label).Id), default)).Task!;
        var stuck = await Task("Stuck one", "Stuck");
        var check = await Task("Needs check one", "Ready to check");
        var done = await Task("Done one", "Done");
        var todo = await Task("Todo one", "Not started");

        var result = await w.Sets().ApplyAsync(w.Ratna.Id, project, ProjectStatusSetCatalog.ApprovalId, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Not started", "Working on it", "Waiting approval", "Done"], result.Data!.Select(o => o.Label));
        Assert.Equal(["todo", "doing", "review", "done"], result.Data!.Select(o => o.Stage));
        var after = w.Projects();
        var t = async (Guid id) => (await after.GetTaskAsync(id, w.Ratna.Id, default))!;
        // "Ready to check" (review) took over by "Waiting approval": same row, so the task follows it.
        Assert.Equal("review", (await t(check.Id)).Status);
        Assert.Equal(result.Data!.Single(o => o.Label == "Waiting approval").Id, (await t(check.Id)).StatusOptionId);
        // "Stuck" (doing) is gone: its task moves to the other "doing" status.
        Assert.Equal(result.Data!.Single(o => o.Label == "Working on it").Id, (await t(stuck.Id)).StatusOptionId);
        Assert.Equal("doing", (await t(stuck.Id)).Status);
        Assert.Equal("done", (await t(done.Id)).Status);
        Assert.Equal("todo", (await t(todo.Id)).Status);
        Assert.Equal(4, await w.T.Verify().ProjectStatusOptions.CountAsync(o => o.ProjectId == project));
    }

    [Fact]
    public async Task Apply_to_a_project_with_no_such_stage_sends_tasks_to_the_nearest_group()
    {
        using var w = new World();
        var project = await NewProjectAsync(w, w.Ratna);
        var current = (await new ProjectStatusService(w.T.Verify()).GetAsync(project, w.Ratna.Id, default)).Data!;
        var review = (await w.Projects().CreateTaskAsync(w.Ratna.Id, new CreateTaskRequest(project, null, "R", null, "todo", null, null, null, null, null, null,
            StatusOptionId: current.Single(o => o.Stage == "review").Id), default)).Task!;

        var result = await w.Sets().ApplyAsync(w.Ratna.Id, project, ProjectStatusSetCatalog.SimpleId, default);   // no review status

        Assert.True(result.Success, result.Error);
        var moved = (await w.Projects().GetTaskAsync(review.Id, w.Ratna.Id, default))!;
        Assert.Equal("doing", moved.Status);
        Assert.Equal(result.Data!.Single(o => o.Label == "Working on it").Id, moved.StatusOptionId);
    }

    [Fact]
    public async Task Only_a_project_owner_or_manager_applies_and_the_set_must_be_visible()
    {
        using var w = new World();
        var project = await NewProjectAsync(w, w.Ratna);
        w.T.AddProjectMember(project, w.Dewi.Id, "member");
        w.T.AddProjectMember(project, w.Budi.Id, "viewer");
        var teamSet = (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("ICT standard", IctRows()), default)).Value!;
        var hrSet = (await w.Sets().CreateAsync(w.Budi.Id, new SaveStatusSetRequest("HC flow", IctRows()), default)).Value!;

        Assert.Equal("forbidden", (await w.Sets().ApplyAsync(w.Dewi.Id, project, teamSet.Id, default)).Error);    // plain member
        Assert.Equal("forbidden", (await w.Sets().ApplyAsync(w.Budi.Id, project, hrSet.Id, default)).Error);      // viewer
        Assert.Equal("forbidden", (await w.Sets().ApplyAsync(w.Eka.Id, project, teamSet.Id, default)).Error);      // not a member
        Assert.Equal("status_set_not_found", (await w.Sets().ApplyAsync(w.Ratna.Id, project, hrSet.Id, default)).Error);   // other department's set
        Assert.Equal("project_not_found", (await w.Sets().ApplyAsync(w.Ratna.Id, Guid.NewGuid(), teamSet.Id, default)).Error);
        Assert.Equal(0, await w.T.Verify().ProjectStatusOptions.CountAsync(o => o.ProjectId == project));   // every refusal happened before anything was written

        var ok = await w.Sets().ApplyAsync(w.Ratna.Id, project, teamSet.Id, default);
        Assert.True(ok.Success, ok.Error);
        Assert.Equal(["Not started", "Working on it", "Waiting vendor", "Done"], ok.Data!.Select(o => o.Label));
    }

    [Fact]
    public async Task A_deleted_set_does_not_touch_projects_that_used_it()
    {
        using var w = new World();
        var project = await NewProjectAsync(w, w.Ratna);
        var made = (await w.Sets().CreateAsync(w.Ratna.Id, new SaveStatusSetRequest("ICT standard", IctRows()), default)).Value!;
        await w.Sets().ApplyAsync(w.Ratna.Id, project, made.Id, default);
        await w.Sets().DeleteAsync(w.Ratna.Id, made.Id, default);
        Assert.Equal(["Not started", "Working on it", "Waiting vendor", "Done"],
            (await new ProjectStatusService(w.T.Verify()).GetAsync(project, w.Ratna.Id, default)).Data!.Select(o => o.Label));
    }

    // ── the matching plan (pure) ──

    private static ProjectStatusOptionDto Opt(string label, string stage, int order, int tasks = 0) =>
        new(Guid.NewGuid(), label, "#c4c4c4", stage, order, tasks);

    [Fact]
    public void Plan_keeps_same_named_statuses_and_counts_the_tasks_that_notice()
    {
        var current = new[] { Opt("Not started", "todo", 100, 3), Opt("Working on it", "doing", 200, 2), Opt("Stuck", "doing", 300, 1), Opt("Ready to check", "review", 400, 4), Opt("Done", "done", 500, 5) };
        var plan = ProjectStatusSetPlan.Build(current, ProjectStatusSetCatalog.All.Single(b => b.Id == ProjectStatusSetCatalog.ApprovalId).Statuses);

        Assert.Equal(current[0].Id, plan.Request.Options[0].Id);
        Assert.Equal(current[1].Id, plan.Request.Options[1].Id);
        Assert.Equal(current[3].Id, plan.Request.Options[2].Id);   // "Waiting approval" takes over "Ready to check" (same stage)
        Assert.Equal(current[4].Id, plan.Request.Options[3].Id);
        Assert.Equal(current[1].Id, plan.Request.Reassign![current[2].Id]);   // Stuck's tasks go to the other doing status
        Assert.Equal(1 + 4, plan.AffectedTasks);                              // Stuck (moved) + Ready to check (renamed)
    }

    [Fact]
    public void Plan_adds_new_rows_for_statuses_nothing_can_take_over()
    {
        var current = new[] { Opt("Open", "todo", 100), Opt("Closed", "done", 200) };
        var plan = ProjectStatusSetPlan.Build(current, ProjectStatusSetCatalog.All.Single(b => b.Id == ProjectStatusSetCatalog.SimpleId).Statuses);
        Assert.Equal([current[0].Id, null, current[1].Id], plan.Request.Options.Select(o => o.Id));
        Assert.Equal(["Not started", "Working on it", "Done"], plan.Request.Options.Select(o => o.Label));
    }
}
