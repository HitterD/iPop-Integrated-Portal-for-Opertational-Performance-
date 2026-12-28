using IPop.Core.Entities;
using IPop.Application.Realtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// D1: a change in one project must reach only the people who can see it (projectChanged used to go to everyone).
public class ProjectPushAudienceTests
{
    private static void GiveRole(ProjectDHost h, User user, string roleName)
    {
        var role = h.T.Db.Roles.FirstOrDefault(r => r.Name == roleName);
        if (role is null) h.T.Db.Roles.Add(role = new Role { Id = Guid.NewGuid(), Name = roleName });
        h.T.Db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id });
        h.T.Db.SaveChanges();
    }

    private static HubWorld.Realtime Realtime(ProjectDHost h) => (HubWorld.Realtime)h.App.Services.GetRequiredService<IRealtime>();

    /// The recipients of the only projectChanged push of the last request. An empty list = sent to everyone.
    private static List<string> Recipients(ProjectDHost h)
    {
        var rt = Realtime(h);
        var push = Assert.Single(rt.Events, e => e.Evt == "projectChanged" && (Guid)e.Payload! == h.P);
        rt.Events.Clear();
        return push.To.Order().ToList();
    }

    private static List<string> Niks(params User[] users) => users.Select(u => u.Nik).Order().ToList();

    private static async Task Rename(ProjectDHost h, User actor)
    {
        var res = await h.Send(actor, HttpMethod.Put, $"/api/projects/{h.P}", new { description = "changed" });
        res.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_change_reaches_members_and_those_who_see_every_project_only()
    {
        await using var h = await ProjectDHost.StartAsync();
        var admin = h.T.AddUser("AU_ADMIN"); GiveRole(h, admin, "Admin");
        var hr = h.T.AddUser("AU_HR"); GiveRole(h, hr, "HR");
        var super = h.T.AddUser("AU_SUPER"); GiveRole(h, super, "Super Admin");
        var other = h.T.AddUser("AU_STAFF"); GiveRole(h, other, "Staff");

        await Rename(h, h.Owner);

        Assert.Equal(Niks(h.Owner, h.Manager, h.Member, h.Viewer, admin, hr, super), Recipients(h));
    }

    [Fact]
    public async Task A_newly_added_member_gets_the_add_and_later_changes()
    {
        await using var h = await ProjectDHost.StartAsync();

        (await h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/members", new { userId = h.Outsider.Id, role = "member" })).EnsureSuccessStatusCode();
        Assert.Equal(Niks(h.Owner, h.Manager, h.Member, h.Viewer, h.Outsider), Recipients(h));

        await Rename(h, h.Owner);
        Assert.Contains(h.Outsider.Nik, Recipients(h));
    }

    [Fact]
    public async Task A_removed_member_gets_the_removal_and_nothing_after_it()
    {
        await using var h = await ProjectDHost.StartAsync();

        (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}/members/{h.Member.Id}")).EnsureSuccessStatusCode();
        Assert.Equal(Niks(h.Owner, h.Manager, h.Member, h.Viewer), Recipients(h));

        await Rename(h, h.Owner);
        Assert.Equal(Niks(h.Owner, h.Manager, h.Viewer), Recipients(h));
    }

    [Fact]
    public async Task A_deleted_project_is_announced_to_its_members()
    {
        await using var h = await ProjectDHost.StartAsync();

        (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}")).EnsureSuccessStatusCode();

        Assert.Equal(Niks(h.Owner, h.Manager, h.Member, h.Viewer), Recipients(h));
    }
}
