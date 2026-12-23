using System.Net;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Owner decision 2026-12-23: a new request never goes unheard. Responsible person, else project owner, else the project's
/// managers, else its members, else an application Admin. Only people who are active and may open the project are told.
public class ProjectFormRequestRecipientTests
{
    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed class Silent : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static NotificationGatewayService Gateway(IPopDbContext db) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Silent(), new PushQueue());

    /// An open form anyone may use; its default responsible person is chosen while still a member.
    private static async Task<ProjectDHost> StartAsync(Func<ProjectDHost, User?> responsible)
    {
        var h = await ProjectDHost.StartAsync();
        var saved = await new ProjectFormService(h.T.Verify()).SaveAsync(h.P, h.Owner.Id,
            new SaveProjectFormRequest(true, "Ask", "", "everyone", responsible(h)?.Id, [new("t", "Title", "text", true, null, "title")]), default);
        Assert.Null(saved.Error);
        return h;
    }

    private static async Task<Guid> SubmitAsync(ProjectDHost h, User by)
    {
        var db = h.T.Verify();
        var r = await new ProjectFormService(db, Gateway(db)).SubmitAsync(h.P, by.Id, new SubmitFormRequest(new() { ["t"] = "Fix pump" }), default);
        Assert.Null(r.Error);
        return r.Value!.TaskId;
    }

    private static void Leave(ProjectDHost h, User u) => h.T.Verify().ProjectMembers.Where(m => m.ProjectId == h.P && m.UserId == u.Id).ExecuteDelete();

    private static void Deactivate(ProjectDHost h, params User[] people)
    {
        foreach (var u in people) h.T.Verify().Users.Where(x => x.Id == u.Id).ExecuteUpdate(s => s.SetProperty(x => x.IsActive, false));
    }

    private static List<Guid> Told(ProjectDHost h) => h.T.Verify().NotificationDeliveries.Where(d => d.Request.EventType == "project.form_request")
        .Select(d => d.UserId).AsEnumerable().Order().ToList();

    private static List<Guid> Ids(params User[] people) => people.Select(p => p.Id).Order().ToList();

    [Fact]
    public async Task The_responsible_person_who_is_still_there_is_the_only_one_told()
    {
        await using var h = await StartAsync(h => h.Member);
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Member), Told(h));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_owner_is_told_when_the_responsible_person_left_or_is_deactivated(bool left)
    {
        await using var h = await StartAsync(h => h.Member);
        if (left) Leave(h, h.Member); else Deactivate(h, h.Member);
        var task = await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Owner), Told(h));
        Assert.Equal($"/projects/{h.P}?task={task}", h.T.Verify().NotificationRequests.Single().TargetUrl);
    }

    [Fact]
    public async Task The_owner_is_told_when_the_responsible_person_is_now_only_a_viewer()
    {
        await using var h = await StartAsync(h => h.Member);
        h.T.Verify().ProjectMembers.Where(m => m.ProjectId == h.P && m.UserId == h.Member.Id).ExecuteUpdate(s => s.SetProperty(m => m.Role, "viewer"));
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Owner), Told(h));
    }

    [Fact]
    public async Task Managers_are_told_when_the_owner_is_not_active_either()
    {
        await using var h = await StartAsync(h => h.Member);
        var second = h.T.AddUser("DH_G2");
        h.T.AddProjectMember(h.P, second.Id, "manager");
        Leave(h, h.Member);
        Deactivate(h, h.Owner);
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Manager, second), Told(h));
    }

    [Fact]
    public async Task A_form_without_a_responsible_person_whose_owner_left_goes_to_the_managers()
    {
        await using var h = await StartAsync(_ => null);
        Leave(h, h.Owner);
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Manager), Told(h));
    }

    [Fact]
    public async Task Members_but_not_viewers_are_told_when_there_is_no_active_owner_or_manager()
    {
        await using var h = await StartAsync(_ => null);
        Deactivate(h, h.Owner, h.Manager);
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(h.Member), Told(h));
    }

    [Fact]
    public async Task An_application_admin_is_told_when_nobody_in_the_project_can_act_and_loses_it_with_the_project()
    {
        await using var h = await StartAsync(_ => null);
        var admin = h.T.AddAdmin("DH_A");
        var gone = h.T.AddAdmin("DH_A2");
        Deactivate(h, h.Owner, h.Manager, h.Member, gone);
        await SubmitAsync(h, h.Outsider);
        Assert.Equal(Ids(admin), Told(h));
        Assert.Equal(HttpStatusCode.OK, (await h.Send(admin, HttpMethod.Get, $"/api/projects/{h.P}")).StatusCode);

        Assert.True((await new ProjectService(h.T.Verify()).DeleteProjectAsync(h.Owner.Id, h.P, default)).Success);
        Assert.Empty(Told(h));
    }

    [Fact]
    public async Task Someone_who_sends_the_request_themself_is_not_told_and_nobody_is_told_instead()
    {
        await using var h = await StartAsync(h => h.Member);
        Leave(h, h.Member);
        await SubmitAsync(h, h.Owner);
        Assert.Empty(Told(h));
    }
}
