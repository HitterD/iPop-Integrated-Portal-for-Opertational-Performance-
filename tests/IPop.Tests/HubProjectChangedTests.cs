using IPop.Application.Hub;
using IPop.Core.Entities;
using Xunit;

namespace IPop.Tests;

/// D1: The Hub is secret, so a task made from a topic is announced (projectChanged) only to the people who can see
/// that project, never to everyone, and the event carries nothing but the project id.
public class HubProjectChangedTests
{
    private static Guid AddProject(HubWorld w, params User[] members)
    {
        var project = new Project { Id = Guid.NewGuid(), Name = "Line 3", Status = "active", Year = 2026, OwnerId = members[0].Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        w.T.Db.Projects.Add(project);
        w.T.Db.SaveChanges();
        foreach (var user in members) Join(w, project.Id, user);
        return project.Id;
    }

    private static void Join(HubWorld w, Guid projectId, User user)
    {
        w.T.Db.ProjectMembers.Add(new ProjectMember { Id = Guid.NewGuid(), ProjectId = projectId, UserId = user.Id, Role = "member", JoinedAt = DateTime.UtcNow });
        w.T.Db.SaveChanges();
    }

    private static User AddWithRole(HubWorld w, string nik, string roleName)
    {
        var user = w.T.AddUser(nik);
        var role = w.T.Db.Roles.FirstOrDefault(r => r.Name == roleName);
        if (role is null) w.T.Db.Roles.Add(role = new Role { Id = Guid.NewGuid(), Name = roleName });
        w.T.Db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id });
        w.T.Db.SaveChanges();
        return user;
    }

    /// Makes a task from a new action item and returns who got its projectChanged. An empty list = sent to everyone.
    private static async Task<List<string>> CreateTask(HubWorld w, Guid topicId, Guid projectId)
    {
        var point = (await w.AddPointAsync(topicId, "Issue the PO", HubPointKinds.Action)).Resolution.Points.Last();
        w.Rt.Events.Clear();
        var r = await w.Res.CreateTaskAsync(w.Rina.Id, topicId, point.Id, projectId, default);
        Assert.True(r.Success, r.Message);
        return Recipients(w, projectId);
    }

    private static List<string> Recipients(HubWorld w, Guid projectId)
    {
        var push = Assert.Single(w.Rt.Events, e => e.Evt == "projectChanged");
        Assert.Equal(projectId, Assert.IsType<Guid>(push.Payload));   // the id only: no topic id, title or text
        return push.To.Order().ToList();
    }

    private static List<string> Niks(params User[] users) => users.Select(u => u.Nik).Order().ToList();

    [Fact]
    public async Task A_task_from_a_topic_reaches_project_members_and_those_who_see_every_project_only()
    {
        var w = HubWorld.Make();
        var admin = AddWithRole(w, "2001", "Admin");
        var hr = AddWithRole(w, "2002", "HR");
        var super = AddWithRole(w, "2003", "Super Admin");
        AddWithRole(w, "2004", "Staff");
        // Dedi is in the topic but not in the project; Yuli is in the project but not in the topic; Lina is in neither.
        var topic = await w.StartAsync(w.Dedi.Id);
        var project = AddProject(w, w.Rina, w.Yuli);

        Assert.Equal(Niks(w.Rina, w.Yuli, admin, hr, super), await CreateTask(w, topic.Id, project));
    }

    [Fact]
    public async Task A_newly_added_member_hears_it_and_a_removed_one_does_not()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var project = AddProject(w, w.Rina, w.Yuli);
        Assert.Equal(Niks(w.Rina, w.Yuli), await CreateTask(w, topic.Id, project));

        Join(w, project, w.Lina);
        Assert.Equal(Niks(w.Rina, w.Yuli, w.Lina), await CreateTask(w, topic.Id, project));

        w.T.Db.ProjectMembers.Remove(w.T.Db.ProjectMembers.Single(m => m.ProjectId == project && m.UserId == w.Yuli.Id));
        w.T.Db.SaveChanges();
        Assert.Equal(Niks(w.Rina, w.Lina), await CreateTask(w, topic.Id, project));
    }

    [Fact]
    public async Task Tasks_made_while_solving_go_to_the_same_people()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var project = AddProject(w, w.Rina, w.Yuli);
        await w.AddPointAsync(topic.Id, "Cancel the PO", HubPointKinds.Action);
        w.Rt.Events.Clear();

        var r = await w.Res.SolveAsync(w.Rina.Id, topic.Id, new HubSolveRequest(false, project), default);

        Assert.True(r.Success, r.Message);
        Assert.Equal(Niks(w.Rina, w.Yuli), Recipients(w, project));
    }
}
