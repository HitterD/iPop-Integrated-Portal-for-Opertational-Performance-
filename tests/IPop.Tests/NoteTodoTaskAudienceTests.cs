using IPop.Application.Notes;
using IPop.Application.Projects;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Projects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace IPop.Tests;

/// D1: a task made from a note's to-do ("→ Task") tells the people of that project only (projectChanged used to go to everyone).
/// The real Notes endpoint and Projects service; Maya owns the project and the note, Rina and Budi are colleagues.
public class NoteTodoTaskAudienceTests
{
    private sealed class Rig(NoteNotificationCleanupTests.World world, HubWorld.Realtime realtime, Guid project, Guid page) : IAsyncDisposable
    {
        public NoteNotificationCleanupTests.World W => world;
        public Guid Project => project;
        public ProjectService Projects => new(W.T.Verify());

        public static async Task<Rig> StartAsync()
        {
            var realtime = new HubWorld.Realtime();
            var w = await NoteNotificationCleanupTests.World.StartAsync(b =>
            {
                b.Services.Replace(ServiceDescriptor.Singleton<IRealtime>(realtime));
                b.Services.Replace(ServiceDescriptor.Scoped<IProjectService, ProjectService>());
            });
            return new Rig(w, realtime, w.T.AddProject("Payroll move", w.Maya.Id).Id, await w.Page("Weekly"));
        }

        public User WithRole(string nik, string roleName)
        {
            var user = W.T.AddUser(nik);
            var role = new Role { Id = Guid.NewGuid(), Name = roleName };
            W.T.Db.Roles.Add(role);
            W.T.Db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role.Id });
            W.T.Db.SaveChanges();
            return user;
        }

        /// Maya makes a task from the note; returns the one projectChanged push it caused.
        public async Task<(object? Payload, List<string> To)> MakeTask()
        {
            realtime.Events.Clear();
            await W.Send(W.Maya, HttpMethod.Post, $"/{page}/todo-task", new NoteTodoTaskRequest("Order SSD", Project, null, null));
            var push = Assert.Single(realtime.Events, e => e.Evt == RealtimeEvents.ProjectChanged);
            return (push.Payload, push.To.Order().ToList());   // an empty list = sent to everyone
        }

        public ValueTask DisposeAsync() => W.DisposeAsync();
    }

    private static List<string> Niks(params User[] users) => users.Select(u => u.Nik).Order().ToList();

    [Fact]
    public async Task Only_members_and_those_who_see_every_project_hear_it_and_it_carries_only_the_project_id()
    {
        await using var r = await Rig.StartAsync();
        r.W.T.AddProjectMember(r.Project, r.W.Rina.Id, "viewer");
        var admin = r.WithRole("NT_ADMIN", "Admin"); var hr = r.WithRole("NT_HR", "HR"); var super = r.WithRole("NT_SUPER", "Super Admin");
        r.WithRole("NT_STAFF", "Staff");

        var push = await r.MakeTask();

        Assert.Equal(Niks(r.W.Maya, r.W.Rina, admin, hr, super), push.To);   // not Budi, not the other staff
        Assert.Equal(r.Project, Assert.IsType<Guid>(push.Payload));          // no title, note or person
    }

    [Fact]
    public async Task Someone_just_added_to_the_project_hears_it_and_someone_removed_no_longer_does()
    {
        await using var r = await Rig.StartAsync();
        Assert.Equal(Niks(r.W.Maya), (await r.MakeTask()).To);

        Assert.True((await r.Projects.AddMemberAsync(r.W.Maya.Id, r.Project, new AddProjectMemberRequest(r.W.Budi.Id, "member"), default)).Success);
        Assert.Equal(Niks(r.W.Maya, r.W.Budi), (await r.MakeTask()).To);

        Assert.True((await r.Projects.RemoveMemberAsync(r.W.Maya.Id, r.Project, r.W.Budi.Id, default)).Success);
        Assert.Equal(Niks(r.W.Maya), (await r.MakeTask()).To);
    }
}
