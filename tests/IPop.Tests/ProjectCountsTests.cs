using IPop.Application.Projects;
using IPop.Infrastructure.Projects;
using Xunit;

namespace IPop.Tests;

/// D5: the project list and the project detail count members and tasks in SQL. Subtasks count, deleted tasks do not.
public class ProjectCountsTests
{
    [Fact]
    public async Task List_and_detail_count_members_and_live_tasks()
    {
        using var t = new TestDb();
        var owner = t.AddUser("CNT_O"); var member = t.AddUser("CNT_M");
        var svc = new ProjectService(t.Verify());
        var p = (await svc.CreateProjectAsync(owner.Id, new CreateProjectRequest("Counts", null, 2026, owner.Id, null, null, null, null), default)).Project!;
        t.AddProjectMember(p.Id, member.Id);

        async Task<Guid> Add(string title, string status, Guid? parent = null) => (await new ProjectService(t.Verify()).CreateTaskAsync(owner.Id,
            new CreateTaskRequest(p.Id, parent, title, null, status, null, null, null, null, null, null), default)).Task!.Id;

        var parent = await Add("A", "todo");
        await Add("A.1", "doing", parent);
        await Add("B", "review");
        await Add("C", "done");
        var gone = await Add("D", "todo");
        Assert.True((await new ProjectService(t.Verify()).DeleteTaskAsync(owner.Id, gone, default)).Success);

        var row = Assert.Single((await new ProjectService(t.Verify()).GetProjectsAsync(owner.Id, null, null, 1, 50, default)).Items);
        Assert.Equal((2, 4, "User CNT_O"), (row.MemberCount, row.TaskCount, row.OwnerName));

        var detail = (await new ProjectService(t.Verify()).GetProjectAsync(p.Id, owner.Id, default))!;
        Assert.Equal((2, 4), (detail.MemberCount, detail.TaskCount));
        Assert.Equal((1, 1, 1, 1), (detail.TodoCount, detail.DoingCount, detail.ReviewCount, detail.DoneCount));
        Assert.Equal(("User CNT_O", "CNT_O"), (detail.OwnerName, detail.OwnerNik));
    }
}
