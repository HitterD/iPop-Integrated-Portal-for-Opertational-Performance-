using IPop.Application.Hub;
using Xunit;

namespace IPop.Tests;

/// The resolution (BIGIS 68): points any member adds and edits, history with restore, "X is editing", Agree as
/// information only, Create task, Mark as solved (starter or asked, ≥1 point), Undo, Reopen with a reason.
public class HubResolutionTests
{
    [Fact]
    public async Task Any_member_adds_and_edits_points_and_history_says_who_did_what()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var due = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
        var t = await w.AddPointAsync(topic.Id, "Prepare SRV-APP-03", HubPointKinds.Action, by: w.Dedi.Id, pic: w.Dedi.Id, due: due);
        var point = t.Resolution.Points.Single();
        Assert.Equal(("act", "Dedi Prakoso"), (point.Kind, point.Pic!.Name));

        var edited = await w.Res.EditPointAsync(w.Yuli.Id, topic.Id, point.Id,
            new HubPointRequest("act", "Prepare SRV-APP-03", w.Dedi.Id, due.AddDays(1), Expected: point.UpdatedAt), default);
        Assert.True(edited.Success, edited.Message);
        var last = edited.Value!.Resolution.LastChange!;
        Assert.Equal("Yuli Astuti", last.By.Name);
        Assert.Contains("changed the due date from Wed 16 Dec to Thu 17 Dec", last.Summary);
        Assert.Equal(2, edited.Value.Resolution.History.Count);

        // A note can't have a PIC or a due date; the PIC must be in the topic.
        var note = await w.Res.AddPointAsync(w.Rina.Id, topic.Id, new HubPointRequest("note", "Old server stays read-only", w.Dedi.Id, due), default);
        Assert.Null(note.Value!.Resolution.Points.Last().Pic);
        Assert.Equal("invalid", (await w.Res.AddPointAsync(w.Rina.Id, topic.Id, new HubPointRequest("act", "Do it", w.Lina.Id, null), default)).Error);
        Assert.Equal("invalid", (await w.Res.AddPointAsync(w.Rina.Id, topic.Id, new HubPointRequest("dec", " ", null, null), default)).Error);
    }

    [Fact]
    public async Task Editing_from_an_old_version_is_a_conflict_not_a_silent_overwrite()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id)).Resolution.Points.Single();
        Assert.True((await w.Res.EditPointAsync(w.Dedi.Id, topic.Id, p.Id, new HubPointRequest("dec", "Dedi's text", null, null, Expected: p.UpdatedAt), default)).Success);
        var late = await w.Res.EditPointAsync(w.Rina.Id, topic.Id, p.Id, new HubPointRequest("dec", "Rina's text", null, null, Expected: p.UpdatedAt), default);
        Assert.Equal("conflict", late.Error);
        Assert.Contains("Dedi Prakoso", late.Message);
    }

    [Fact]
    public async Task Restore_puts_back_an_earlier_version_and_a_removed_point()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id, "Version one")).Resolution.Points.Single();
        var v2 = await w.Res.EditPointAsync(w.Dedi.Id, topic.Id, p.Id, new HubPointRequest("dec", "Version two", null, null, Expected: p.UpdatedAt), default);
        var edit = v2.Value!.Resolution.LastChange!;
        Assert.True(edit.CanRestore);
        var back = await w.Res.RestoreAsync(w.Rina.Id, topic.Id, edit.Id, default);
        Assert.Equal("Version one", back.Value!.Resolution.Points.Single().Text);

        var gone = await w.Res.RemovePointAsync(w.Dedi.Id, topic.Id, p.Id, default);
        Assert.Empty(gone.Value!.Resolution.Points);
        var again = await w.Res.RestoreAsync(w.Rina.Id, topic.Id, gone.Value.Resolution.LastChange!.Id, default);
        Assert.Single(again.Value!.Resolution.Points);
    }

    [Fact]
    public async Task Editing_presence_goes_to_members_only()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id)).Resolution.Points.Single();
        Assert.True((await w.Res.EditingAsync(w.Dedi.Id, topic.Id, p.Id, true, default)).Success);
        var evt = w.Rt.Events.Last(e => e.Evt == HubEvents.Editing);
        var dto = Assert.IsType<HubEditingDto>(evt.Payload);
        Assert.Equal(("Dedi Prakoso", true), (dto.Name, dto.Editing));
        Assert.Equal(new[] { "1001", "1002" }.Order(), evt.To.Order());
        Assert.Equal("not_found", (await w.Res.EditingAsync(w.Lina.Id, topic.Id, p.Id, true, default)).Error);
    }

    [Fact]
    public async Task Agree_is_information_only()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.AddPointAsync(topic.Id);
        var a = await w.Res.AgreeAsync(w.Dedi.Id, topic.Id, true, default);
        Assert.Equal(["Dedi Prakoso"], a.Value!.Resolution.Agreed.Select(x => x.Name));
        Assert.Empty((await w.Res.AgreeAsync(w.Dedi.Id, topic.Id, false, default)).Value!.Resolution.Agreed);
        // Nobody agreed, and the starter can still solve.
        Assert.True((await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(false, null), default)).Success);
    }

    [Fact]
    public async Task Create_task_makes_a_projects_task_for_the_pic_once()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var project = Guid.NewGuid();
        var p = (await w.AddPointAsync(topic.Id, "Freeze ETRANS on Thu 18 Dec", HubPointKinds.Action, pic: w.Dedi.Id, due: DateTime.UtcNow.AddDays(3))).Resolution.Points.Single();
        var r = await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, project, default);
        Assert.True(r.Success, r.Message);
        var made = Assert.Single(w.Pj.Created);
        Assert.Equal(("Freeze ETRANS on Thu 18 Dec", "hub", project), (made.Title, made.Tags, made.ProjectId));
        Assert.Equal(w.Dedi.Id, Assert.Single(w.Pj.Assigned).User);
        Assert.NotNull(r.Value!.Resolution.Points.Single().TaskId);
        Assert.Equal("invalid", (await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, project, default)).Error);

        var dec = (await w.AddPointAsync(topic.Id, "A decision")).Resolution.Points.Last();
        Assert.Equal("invalid", (await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, dec.Id, project, default)).Error);
    }

    [Fact]
    public async Task Create_task_reports_when_projects_refuses_or_the_pic_isnt_a_project_member()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id, "Issue the PO", HubPointKinds.Action, pic: w.Dedi.Id)).Resolution.Points.Single();
        w.Pj.FailWith = "forbidden";
        var refused = await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, Guid.NewGuid(), default);
        Assert.Equal("invalid", refused.Error);
        Assert.Equal("You can't add tasks to that project.", refused.Message);
        w.Pj.FailWith = null; w.Pj.AssignFails = true;
        var half = await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, Guid.NewGuid(), default);
        Assert.True(half.Success);
        Assert.Contains("isn't in that project", half.Message);
    }

    [Fact]
    public async Task Only_the_starter_or_someone_asked_can_solve_and_it_needs_a_point()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        Assert.Equal("rule", (await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(true, null), default)).Error);
        await w.AddPointAsync(topic.Id);
        Assert.Equal("forbidden", (await w.Res.SolveAsync(w.Dedi.Id, topic.Id, new HubSolveRequest(true, null), default)).Error);

        await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi?", null, w.Dedi.Id, null), default);
        var solved = await w.Res.SolveAsync(w.Dedi.Id, topic.Id, new HubSolveRequest(true, null), default);
        Assert.True(solved.Success, solved.Message);
        Assert.Equal(HubStatus.Solved, solved.Value!.Status);
        Assert.Contains(solved.Value.Resolution.Agreed, a => a.Id == w.Dedi.Id);
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.solved" && s.To.Contains(w.Rina.Id));
        Assert.Equal("Dedi Prakoso marked the topic as solved", solved.Value.Posts.Last().Body);
        Assert.Equal("solved", (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("more", null, null, null), default)).Error);
        Assert.Equal("solved", (await w.Res.AddPointAsync(w.Rina.Id, topic.Id, new HubPointRequest("note", "late", null, null), default)).Error);
    }

    [Fact]
    public async Task Solve_can_create_tasks_for_action_items_without_one_and_fails_cleanly()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.AddPointAsync(topic.Id, "Cancel PO-2611873", HubPointKinds.Action, pic: w.Dedi.Id);
        await w.AddPointAsync(topic.Id, "Stop in June");
        w.Pj.FailWith = "forbidden";
        Assert.Equal("invalid", (await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(true, Guid.NewGuid()), default)).Error);
        Assert.Null(w.T.Verify().HubTopics.Single().SolvedAt);
        w.Pj.FailWith = null;
        var ok = await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(true, Guid.NewGuid()), default);
        Assert.Single(w.Pj.Created);
        Assert.Contains("1 task added to Projects", ok.Value!.Posts.Last().Body);
    }

    [Fact]
    public async Task Undo_right_after_solving_and_reopen_needs_a_reason_and_keeps_the_resolution()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.AddPointAsync(topic.Id);
        await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(true, null), default);
        Assert.Equal("invalid", (await w.Res.UndoSolveAsync(w.Dedi.Id, topic.Id, default)).Error);   // only the one who solved it
        var undone = await w.Res.UndoSolveAsync(w.Rina.Id, topic.Id, default);
        Assert.Null(undone.Value!.SolvedAt);
        Assert.DoesNotContain(undone.Value.Posts, p => p.Event == "solved");

        await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(true, null), default);
        Assert.Equal("invalid", (await w.Res.ReopenAsync(w.Dedi.Id, topic.Id, new HubReopenRequest(" "), default)).Error);
        var reopened = await w.Res.ReopenAsync(w.Dedi.Id, topic.Id, new HubReopenRequest("PT Sinar Daya raised the price by 8%."), default);
        Assert.True(reopened.Success, reopened.Message);
        var line = reopened.Value!.Posts.Last();
        Assert.Equal(("reopened", "PT Sinar Daya raised the price by 8%."), (line.Event, line.EventNote));
        Assert.Single(reopened.Value.Resolution.Points);
        Assert.NotEqual(HubStatus.Solved, reopened.Value.Status);
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.reopened" && s.Message.Contains("8%"));
    }

    // ── review fixes (PR #33) ──

    [Fact]
    public async Task Projects_task_never_carries_the_topic_title()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id, "Cancel PO-2611873", HubPointKinds.Action, pic: w.Dedi.Id)).Resolution.Points.Single();
        await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, Guid.NewGuid(), default);
        var made = Assert.Single(w.Pj.Created);
        Assert.Equal("From a private Hub topic.", made.Description);
        Assert.DoesNotContain("Mocca", made.Description + made.Title);
    }

    [Fact]
    public async Task Editing_a_point_needs_the_version_it_started_from()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id)).Resolution.Points.Single();
        var blind = await w.Res.EditPointAsync(w.Dedi.Id, topic.Id, p.Id, new HubPointRequest("dec", "Overwrite blindly", null, null), default);
        Assert.Equal("invalid", blind.Error);
        Assert.Equal("Stop buying after the March PO.", w.T.Verify().HubResolutionPoints.Single().Text);
    }

    [Fact]
    public async Task Restore_drops_a_pic_who_is_no_longer_in_the_topic()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var p = (await w.AddPointAsync(topic.Id, "Count the stock", HubPointKinds.Action, pic: w.Yuli.Id)).Resolution.Points.Single();
        var v2 = await w.Res.EditPointAsync(w.Rina.Id, topic.Id, p.Id, new HubPointRequest("act", "Count the stock", w.Dedi.Id, null, Expected: p.UpdatedAt), default);
        await w.People.RemoveAsync(w.Rina.Id, topic.Id, w.Yuli.Id, default);
        var back = await w.Res.RestoreAsync(w.Rina.Id, topic.Id, v2.Value!.Resolution.LastChange!.Id, default);
        Assert.True(back.Success, back.Message);
        Assert.Null(back.Value!.Resolution.Points.Single().Pic);
    }

    [Fact]
    public async Task Two_create_task_clicks_at_once_make_one_task()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var p = (await w.AddPointAsync(topic.Id, "Issue the PO", HubPointKinds.Action, pic: w.Dedi.Id)).Resolution.Points.Single();
        // Another click (or server) has claimed the point a moment ago: this one is refused, no second task.
        using (var other = w.T.Verify())
        {
            var row = other.HubResolutionPoints.Single();
            row.TaskId = Guid.Empty; row.UpdatedAt = DateTime.UtcNow;
            other.SaveChanges();
        }
        var second = await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, Guid.NewGuid(), default);
        Assert.Equal("invalid", second.Error);
        Assert.Empty(w.Pj.Created);
        Assert.Null((await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!.Resolution.Points.Single().TaskId);   // "being created" isn't shown as a task

        // A claim left behind by a crash expires after two minutes.
        using (var other = w.T.Verify()) { other.HubResolutionPoints.Single().UpdatedAt = DateTime.UtcNow.AddMinutes(-3); other.SaveChanges(); }
        w.T.Db.ChangeTracker.Clear();
        var later = await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, p.Id, Guid.NewGuid(), default);
        Assert.True(later.Success, later.Message);
        Assert.Single(w.Pj.Created);
        Assert.NotEqual(Guid.Empty, w.T.Verify().HubResolutionPoints.Single().TaskId);

        // A refused task gives the point back.
        var q = (await w.AddPointAsync(topic.Id, "Second item", HubPointKinds.Action)).Resolution.Points.Last();
        w.Pj.FailWith = "forbidden";
        Assert.Equal("invalid", (await w.Res.CreateTaskAsync(w.Rina.Id, topic.Id, q.Id, Guid.NewGuid(), default)).Error);
        Assert.Null(w.T.Verify().HubResolutionPoints.Single(x => x.Id == q.Id).TaskId);
    }
}
