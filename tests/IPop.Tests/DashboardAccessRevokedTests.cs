using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Dashboard;
using Xunit;

namespace IPop.Tests;

/// Owner decision 2026-12-23: access taken away means the content is no longer visible, on the Dashboard too.
public class DashboardAccessRevokedTests
{
    private sealed class Permissions(params string[] denied) : IPop.Application.Rbac.IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) =>
            Task.FromResult(!denied.Contains(permissionCode));
    }

    private static async Task<IPop.Application.Dashboard.DashboardDto> ReadAsync(TestDb t, Guid userId, params string[] denied) =>
        (await new DashboardService(t.Verify(), permissions: new Permissions(denied)).GetAsync(userId))!;

    private static ChatMessage Mention(TestDb t, Guid roomId, Guid senderId, Guid userId, string text, DateTime? at = null)
    {
        var msg = t.AddMessage(roomId, senderId, text, at: at);
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = userId, CreatedAt = msg.CreatedAt });
        t.Db.SaveChanges();
        return msg;
    }

    private static (User Me, User Boss, ChatRoom Room) Group(TestDb t)
    {
        var me = t.AddUser("AR_ME"); var boss = t.AddUser("AR_BOSS");
        var room = t.AddRoom("group", "Payroll");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, boss.Id, "owner");
        Mention(t, room.Id, boss.Id, me.Id, "secret salary table", DateTime.UtcNow.AddMinutes(-10));
        return (me, boss, room);
    }

    [Fact]
    public async Task An_active_member_sees_the_mention_and_the_last_message()
    {
        using var t = new TestDb();
        var (me, _, _) = Group(t);

        var dto = await ReadAsync(t, me.Id);

        Assert.Equal("secret salary table", Assert.Single(dto.Attention, a => a.Kind == "mention").Sub);
        Assert.Equal("secret salary table", Assert.Single(dto.Chats).LastMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Someone_who_left_or_was_removed_sees_nothing_of_the_group(bool left)
    {
        using var t = new TestDb();
        var (me, boss, room) = Group(t);
        var chat = new ChatService(t.Db);
        var done = left ? await chat.LeaveGroupAsync(me.Id, room.Id, default) : await chat.RemoveMemberAsync(boss.Id, room.Id, me.Id, default);
        Assert.True(done.Success);

        var dto = await ReadAsync(t, me.Id);

        Assert.DoesNotContain(dto.Attention, a => a.Kind == "mention");
        Assert.Empty(dto.Chats);
        Assert.Equal(0, dto.Kpis.ChatUnread);
        Assert.Equal(0, dto.Kpis.ChatRooms);
    }

    [Fact]
    public async Task Mentions_of_a_left_group_do_not_push_out_the_ones_still_open_to_me()
    {
        using var t = new TestDb();
        var (me, boss, room) = Group(t);
        var gone = t.AddRoom("group", "Gone");
        t.AddMember(gone.Id, me.Id, leftAt: DateTime.UtcNow); t.AddMember(gone.Id, boss.Id);
        for (var i = 0; i < 12; i++) Mention(t, gone.Id, boss.Id, me.Id, $"gone {i}");

        var dto = await ReadAsync(t, me.Id);

        Assert.Equal($"/chat/{room.Id}", Assert.Single(dto.Attention, a => a.Kind == "mention").Url);
    }

    // Chat's own rule (AddMemberAsync): on joining, everything before that moment counts as read.
    [Fact]
    public async Task Someone_added_back_sees_new_mentions_and_not_the_old_ones()
    {
        using var t = new TestDb();
        var (me, boss, room) = Group(t);
        var chat = new ChatService(t.Db);
        Assert.True((await chat.RemoveMemberAsync(boss.Id, room.Id, me.Id, default)).Success);
        Assert.True((await chat.AddMemberAsync(boss.Id, room.Id, me.Id, default)).Success);

        Assert.DoesNotContain((await ReadAsync(t, me.Id)).Attention, a => a.Kind == "mention");

        Mention(t, room.Id, boss.Id, me.Id, "welcome back", DateTime.UtcNow.AddSeconds(1));
        var dto = await ReadAsync(t, me.Id);

        Assert.Equal("welcome back", Assert.Single(dto.Attention, a => a.Kind == "mention").Sub);
        Assert.Equal("welcome back", Assert.Single(dto.Chats).LastMessage);
    }

    [Fact]
    public async Task A_note_notification_shows_only_while_the_page_can_be_opened()
    {
        using var t = new TestDb();
        var me = t.AddUser("AN_ME"); var owner = t.AddUser("AN_OWN");
        var room = t.AddRoom("group", "Left"); t.AddMember(room.Id, me.Id, leftAt: DateTime.UtcNow);
        var now = DateTime.UtcNow;
        var client = new NotificationGatewayClient { Id = Guid.NewGuid(), ClientId = "notes", SecretHash = "x" };
        t.Db.NotificationGatewayClients.Add(client);
        void Notify(string title, Guid? user, Guid? viaRoom)
        {
            var page = new NotePage { Id = Guid.NewGuid(), OwnerId = owner.Id, Title = title, Accent = "default", Font = "default", CreatedAt = now, UpdatedAt = now };
            t.Db.NotePages.Add(page);
            if (user is not null || viaRoom is not null)
                t.Db.NoteShares.Add(new NoteShare { Id = Guid.NewGuid(), PageId = page.Id, UserId = user, RoomId = viaRoom, Level = "view", CreatedById = owner.Id, CreatedAt = now });
            var req = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = title, Priority = "normal", EventType = "note.mention",
                Title = title, Body = "b", TargetUrl = $"/notes/{page.Id}", Status = "delivered", AcceptedAt = now, CreatedAt = now, UpdatedAt = now };
            t.Db.NotificationRequests.Add(req);
            t.Db.NotificationDeliveries.Add(new NotificationDelivery { Id = Guid.NewGuid(), RequestId = req.Id, UserId = me.Id, Status = "delivered", CreatedAt = now, UpdatedAt = now });
        }
        Notify("Still shared", me.Id, null);
        Notify("Share taken back", null, null);
        Notify("Shared to a group I left", null, room.Id);
        t.Db.SaveChanges();

        var dto = await ReadAsync(t, me.Id);

        Assert.Equal("Still shared", Assert.Single(dto.Attention, a => a.Kind == "note").Title);
    }

    // Each module's API answers 403 without its read permission; the Dashboard must not show what the module refuses.
    [Theory]
    [InlineData("chat.read")]
    [InlineData("projects.read")]
    [InlineData("tickets.read")]
    [InlineData("notes.read")]
    public async Task A_module_whose_read_permission_was_taken_away_shows_nothing(string denied)
    {
        using var t = new TestDb();
        var (me, _, room) = Group(t);
        var now = DateTime.UtcNow;
        var project = t.AddProject("Titan", me.Id);
        var task = new ProjectTask { Id = Guid.NewGuid(), ProjectId = project.Id, GroupId = t.Db.ProjectGroups.Single(g => g.ProjectId == project.Id).Id,
            Title = "Late task", Status = "todo", DueDate = now.Date.AddDays(-3), CreatedById = me.Id, CreatedAt = now, UpdatedAt = now };
        t.Db.ProjectTasks.Add(task);
        t.Db.ProjectTaskAssignees.Add(new ProjectTaskAssignee { TaskId = task.Id, UserId = me.Id, AssignedAt = now });
        t.Db.Tickets.Add(new Ticket { Id = Guid.NewGuid(), UserId = me.Id, Provider = "idesk", Origin = "IPOP", Status = IPop.Application.Tickets.TicketStatus.Resolved,
            Priority = "LOW", Module = "ict", ModuleName = "ICT", Category = "Printer", Title = "Fixed printer", CreatedAt = now, UpdatedAt = now, ResolvedAt = now });
        t.Db.NotePages.Add(new NotePage { Id = Guid.NewGuid(), OwnerId = me.Id, Title = "Plan", Accent = "default", Font = "default", CreatedAt = now, UpdatedAt = now });
        t.Db.Meetings.Add(new Meeting { Id = Guid.NewGuid(), Title = "Salary talk", RoomId = room.Id, OrganizerId = me.Id, StartAt = now, EndAt = now.AddMinutes(30), CreatedAt = now });
        t.Db.SaveChanges();

        var dto = await ReadAsync(t, me.Id, denied);

        bool Shown(string code) => code != denied;
        Assert.Equal(Shown("chat.read"), dto.Attention.Any(a => a.Kind == "mention"));
        Assert.Equal(Shown("chat.read"), dto.Chats.Count > 0);
        Assert.Equal(Shown("chat.read") ? "Salary talk" : null, dto.Kpis.NextMeetingTitle);
        Assert.Equal(Shown("projects.read"), dto.MyTasks.Count > 0);
        Assert.Equal(Shown("projects.read"), dto.Projects.Count > 0);
        Assert.Equal(Shown("projects.read"), dto.Attention.Any(a => a.Kind == "overdue"));
        Assert.Equal(Shown("tickets.read"), dto.Attention.Any(a => a.Kind == "ticket"));
        Assert.Equal(Shown("notes.read"), dto.Notes.Count > 0);
    }

    // The copy kept in the browser outlives the tab and the membership: no chat text in it.
    [Fact]
    public void The_stored_copy_holds_no_chat_text()
    {
        var id = Guid.NewGuid();
        var stored = IPop.Web.Pages.Dashboard.ForStorage(new("Me", new(0, 0, 0, 0, 0, 0, null, null, null, 0, 0), [],
            [new("mention", "Boss mentioned you in Payroll", "secret salary table", "Reply", $"/chat/{id}"), new("overdue", "Late", "Titan · due 01 Dec", "Open", "/projects")],
            [], [], [new(id, "group", "Payroll", "secret salary table", null, 1, null)], [], [], 0, [], [], [], false));

        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(stored));
        Assert.Equal("Boss mentioned you in Payroll", stored.Attention[0].Title);
        Assert.Equal("Titan · due 01 Dec", stored.Attention[1].Sub);
    }
}
