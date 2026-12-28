using System.Net;
using System.Net.Http.Json;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// A project name may be 200 long, the name of its chat room only 100. SQLite does not enforce the column, so the tests read
/// the limit from the model; with IPOP_TEST_PG set the same tests run on PostgreSQL, which refuses the long name itself.
public class ProjectLongNameTests
{
    public static TheoryData<string, string> Names => new()
    {
        { new string('a', 101), new string('a', 99) + "…" },
        { new string('a', 200), new string('a', 99) + "…" },
        // The emoji sits on the cut: it goes whole, never as half a surrogate pair.
        { new string('a', 98) + "😀" + new string('b', 100), new string('a', 98) + "…" },
        { new string('a', 97) + "😀" + new string('b', 101), new string('a', 97) + "😀…" },
        { new string('a', 100), new string('a', 100) },
    };

    private static CreateProjectRequest Req(string name, Guid owner) => new(name, null, 2026, owner, null, null, null, null);
    private static UpdateProjectRequest Rename(string name) => new(name, null, null, null, null, null, null, null, null);

    private static async Task AssertNamesAsync(IPopDbContext db, Guid projectId, string name, string roomName)
    {
        Assert.Equal(name, (await db.Projects.SingleAsync(p => p.Id == projectId)).Name);
        var room = (await db.ProjectRooms.Include(r => r.Room).SingleAsync(r => r.ProjectId == projectId)).Room;
        Assert.Equal(roomName, room.Name);
        Assert.True(room.Name!.Length <= db.Model.FindEntityType(typeof(ChatRoom))!.FindProperty(nameof(ChatRoom.Name))!.GetMaxLength());
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Create_keeps_the_name_and_cuts_only_the_room_name(string name, string roomName)
    {
        using var t = new TestDb();
        var owner = t.AddUser("LN1");

        var created = await new ProjectService(t.Verify()).CreateProjectAsync(owner.Id, Req(name, owner.Id), default);

        Assert.True(created.Success, created.Error);
        await AssertNamesAsync(t.Verify(), created.Project!.Id, name, roomName);
    }

    [Theory, MemberData(nameof(Names))]
    public async Task Rename_keeps_the_name_and_cuts_only_the_room_name(string name, string roomName)
    {
        using var t = new TestDb();
        var owner = t.AddUser("LN2");
        var id = (await new ProjectService(t.Verify()).CreateProjectAsync(owner.Id, Req("Short", owner.Id), default)).Project!.Id;

        var renamed = await new ProjectService(t.Verify()).UpdateProjectAsync(owner.Id, id, Rename(name), default);

        Assert.True(renamed.Success, renamed.Error);
        await AssertNamesAsync(t.Verify(), id, name, roomName);
    }

    [Theory, MemberData(nameof(Names))]
    public async Task A_room_made_on_first_open_cuts_the_name_too(string name, string roomName)
    {
        using var t = new TestDb();
        var owner = t.AddUser("LN3");
        var id = (await new ProjectService(t.Verify()).CreateProjectAsync(owner.Id, Req("Short", owner.Id), default)).Project!.Id;
        // A project from before rooms existed, with a long name.
        var db = t.Verify();
        db.ChatRooms.Remove((await db.ProjectRooms.Include(r => r.Room).SingleAsync(r => r.ProjectId == id)).Room);
        (await db.Projects.SingleAsync(p => p.Id == id)).Name = name;
        await db.SaveChangesAsync();

        var room = await new ProjectService(t.Verify()).GetProjectChatRoomAsync(id, owner.Id, default);

        Assert.Equal(roomName, room!.RoomName);
        await AssertNamesAsync(t.Verify(), id, name, roomName);
    }

    [Fact]
    public async Task Over_the_api_200_works_and_201_is_refused_not_500()
    {
        await using var h = await ProjectDHost.StartAsync();
        var long200 = new string('a', 198) + "😀";
        var long201 = new string('a', 201);

        var created = await h.Send(h.Owner, HttpMethod.Post, "/api/projects", Req(long200, h.Owner.Id));
        Assert.True(created.IsSuccessStatusCode, $"create: {created.StatusCode}");
        var renamed = await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}", new { name = long200 });
        Assert.True(renamed.IsSuccessStatusCode, $"rename: {renamed.StatusCode}");

        var tooLong = await h.Send(h.Owner, HttpMethod.Post, "/api/projects", Req(long201, h.Owner.Id));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        Assert.Equal("invalid_name", await h.Code(tooLong));
        var tooLongRename = await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}", new { name = long201 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLongRename.StatusCode);
        Assert.Equal(long200, (await h.T.Verify().Projects.SingleAsync(p => p.Id == h.P)).Name);
    }

    [Fact]
    public async Task A_project_from_a_template_takes_a_200_long_name()
    {
        await using var h = await ProjectDHost.StartAsync();
        var saved = await h.Send(h.Owner, HttpMethod.Post, "/api/projects/templates",
            new CreateProjectTemplateRequest("Long names", null, h.P, IncludeSections: true, IncludeMilestones: true, IncludeAssignees: false, Visibility: "private"));
        Assert.True(saved.IsSuccessStatusCode, $"template: {saved.StatusCode} {await saved.Content.ReadAsStringAsync()}");
        var template = (await h.Json<ProjectTemplateDto>(saved)).Id;
        var name = new string('a', 200);

        var created = await h.Send(h.Owner, HttpMethod.Post, "/api/projects/from-template",
            new CreateProjectFromTemplateRequest(template, name, null, 2026, h.Owner.Id, null, null));

        Assert.True(created.IsSuccessStatusCode, $"from template: {created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var id = (await h.T.Verify().Projects.SingleAsync(p => p.Name == name)).Id;
        await AssertNamesAsync(h.T.Verify(), id, name, new string('a', 99) + "…");
    }
}
