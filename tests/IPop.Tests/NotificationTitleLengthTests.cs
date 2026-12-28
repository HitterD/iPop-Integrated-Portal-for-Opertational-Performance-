using IPop.Application.Auth;
using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Core.Presence;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// A notification title has 200 characters in the database. PostgreSQL refuses a longer one and the notice is lost; SQLite
/// does not, so these assert the stored text itself.
public class NotificationTitleLengthTests
{
    private const string Emoji = "😀";

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => "h:" + password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed class Silent : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static NotificationGatewayService Gateway(IPopDbContext db) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Silent());

    private static string Stored(TestDb t, string eventType) =>
        t.Verify().NotificationRequests.Single(r => r.EventType == eventType).Title;

    private static async Task<string> PublishAsync(string title)
    {
        using var t = new TestDb();
        var u = t.AddUser("NT_1");
        var result = await Gateway(t.Verify()).PublishInternalAsync("meetings", "meeting.invited", title, "body",
            new NotificationTarget(UserId: u.Id), ct: default);
        Assert.True(result.Success, result.Error);
        return Stored(t, "meeting.invited");
    }

    [Theory]
    [InlineData("abcd", "abcd")]
    [InlineData("abcde", "abc…")]
    [InlineData("ab😀cd", "ab…")]                 // surrogate pair
    [InlineData("a👨‍👩‍👧b", "a…")]                    // one emoji made of five
    [InlineData("abe\u0301fg", "ab…")]           // a letter and its accent
    public void A_cut_keeps_whole_characters(string text, string expected) =>
        Assert.Equal(expected, NotificationText.Cut(text, 4));

    [Fact]
    public async Task The_gateway_stores_a_long_title_cut_before_the_emoji()
    {
        using var t = new TestDb();
        Assert.Equal(200, t.Db.Model.FindEntityType(typeof(NotificationRequest))!.FindProperty(nameof(NotificationRequest.Title))!.GetMaxLength());
        Assert.Equal(NotificationText.MaxTitle, 200);

        Assert.Equal(new string('a', 198) + "…", await PublishAsync(new string('a', 198) + Emoji + new string('b', 100)));
        Assert.Equal(new string('a', 200), await PublishAsync(new string('a', 200)));
    }

    [Fact]
    public async Task A_cut_cannot_leave_half_a_passcode()
    {
        // The cut falls after "123 4": no longer a passcode to the mask that runs when the notice leaves iPop.
        var title = new string('a', 184) + " passcode 123 456 " + new string('b', 40);
        Assert.Contains("123 4", PasscodeMask.Title(NotificationText.Cut(title, 200)));

        var stored = await PublishAsync(title);

        Assert.True(stored.Length <= 200);
        Assert.DoesNotContain(stored, char.IsDigit);
        Assert.Equal(new string('a', 184) + " passcode hidde…", stored);
    }

    [Fact]
    public async Task A_meeting_link_at_the_cut_keeps_no_passcode()
    {
        var stored = await PublishAsync(new string('a', 160) + " https://ipop.example/calls/j/123456789#p=483920 " + new string('b', 60));

        Assert.True(stored.Length <= 200);
        Assert.DoesNotContain("483", stored);
        Assert.Contains(MeetingLinkMask.Label, stored);
    }

    [Fact]
    public async Task A_title_that_fits_keeps_its_passcode_for_the_invitee()
    {
        const string title = "New passcode: Standup passcode 123 456";
        Assert.Equal(title, await PublishAsync(title));
    }

    [Fact]
    public async Task An_outside_client_with_a_long_title_is_accepted_and_cut()
    {
        using var t = new TestDb();
        var u = t.AddUser("NT_1");
        var client = t.AddNotificationClient("hr", "h:secret123", null, null, 0, 1000, true);

        var result = await Gateway(t.Verify()).EnqueueAsync(client.Id, new NotificationEnqueueRequest("k1", "normal", "hr.note",
            new string('a', 250), "body", new NotificationTarget(UserId: u.Id)), default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(new string('a', 199) + "…", Stored(t, "hr.note"));
    }

    // ── Projects ─────────────────────────────────────────────────────────────────

    private static ProjectService Projects(TestDb t)
    {
        var db = t.Verify();
        return new ProjectService(db, Gateway(db));
    }

    /// 200 characters, the most a project name holds, with an emoji where "Joined Project: " pushes the cut.
    private static readonly string LongName = new string('p', 182) + Emoji + new string('z', 16);

    private static async Task<Guid> ProjectAsync(TestDb t, User actor, User owner, string name)
    {
        var made = await Projects(t).CreateProjectAsync(actor.Id, new CreateProjectRequest(name, null, 2026, owner.Id, null, null, null, null), default);
        Assert.True(made.Success, made.Error);
        return made.Project!.Id;
    }

    [Fact]
    public async Task Joined_project_and_new_project_are_told_when_the_name_is_very_long()
    {
        using var t = new TestDb();
        var (admin, owner, member) = (t.AddUser("NT_A"), t.AddUser("NT_O"), t.AddUser("NT_M"));
        var project = await ProjectAsync(t, admin, owner, LongName);

        Assert.True((await Projects(t).AddMemberAsync(owner.Id, project, new AddProjectMemberRequest(member.Id, "member"), default)).Success);

        var titles = t.Verify().NotificationRequests.Where(r => r.EventType == "project.member_added").Select(r => r.Title).ToList();
        Assert.Equal(["Joined Project: " + new string('p', 182) + "…", "New Project: " + new string('p', 182) + Emoji + "zz" + "…"],
            titles.Order().ToList());
    }

    private static async Task<(Guid Task, User Owner, User Member)> TaskAsync(TestDb t, string title)
    {
        var (owner, member) = (t.AddUser("NT_O"), t.AddUser("NT_M"));
        var project = await ProjectAsync(t, owner, owner, "Pumps");
        t.AddProjectMember(project, member.Id);
        var made = await Projects(t).CreateTaskAsync(owner.Id, new CreateTaskRequest(project, null, title, null, "todo", null, null, null, null, null, null), default);
        Assert.True(made.Success, made.Error);
        return (made.Task!.Id, owner, member);
    }

    [Fact]
    public async Task Task_assigned_is_told_when_the_task_title_is_very_long()
    {
        using var t = new TestDb();
        var (task, owner, member) = await TaskAsync(t, new string('t', 181) + Emoji + new string('z', 100));

        Assert.True((await Projects(t).AssignUserAsync(owner.Id, task, member.Id, null, default)).Success);

        Assert.Equal("Task Assignment: " + new string('t', 181) + "…", Stored(t, "project.task_assigned"));
    }

    [Fact]
    public async Task A_mention_is_told_when_the_task_title_and_the_comment_are_very_long()
    {
        using var t = new TestDb();
        const string prefix = "User NT_O mentioned you in ";
        var filler = 198 - prefix.Length;
        var (task, owner, member) = await TaskAsync(t, new string('t', filler) + Emoji + new string('z', 100));
        var content = "@" + member.Name + " ";
        content += new string('c', 139 - content.Length) + Emoji + " more";   // the preview cut falls inside this one

        Assert.Equal(1, await ProjectCommentMentions.NotifyAsync(t.Verify(), Gateway(t.Verify()), task, Guid.NewGuid(), owner.Id, content, default));

        var row = t.Verify().NotificationRequests.Single(r => r.EventType == "project.task_mention");
        Assert.Equal(prefix + new string('t', filler) + "…", row.Title);
        Assert.Equal($"\"{content[..139]}…\" · Pumps", row.Body);
    }

    // ── Writers that do not go through the gateway ───────────────────────────────

    [Fact]
    public async Task Chat_history_does_not_split_an_emoji_in_a_long_name()
    {
        using var t = new TestDb();
        var (sender, me) = (t.AddUser("NT_S"), t.AddUser("NT_M"));
        var room = t.AddRoom("dm");
        t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, me.Id);
        t.AddMessage(room.Id, sender.Id);

        await ChatHistoryNotifications.UpsertAsync(t.Verify(), room.Id, sender.Id, new string('n', 148) + Emoji + "zz", "hi", [me.Id], DateTime.UtcNow, default);

        Assert.Equal(new string('n', 148) + "…", Stored(t, ChatHistoryNotifications.EventType));
    }

    [Fact]
    public async Task Chat_mention_and_emergency_from_a_very_long_name_fit()
    {
        using var t = new TestDb();
        var (sender, me) = (t.AddUser("NT_S"), t.AddUser("NT_M"));
        var room = t.AddRoom("dm");
        var chat = new IPop.Infrastructure.Chat.NotificationGateway(NullLogger<IPop.Infrastructure.Chat.NotificationGateway>.Instance, t.Verify(), new Silent());
        var name = new string('n', 250);   // a DM is titled after the sender

        await chat.SendMentionNotificationAsync(me.Id, name, name, "hi", false, default, Guid.NewGuid(), room.Id, sender.Id);
        await chat.SendEmergencyNotificationAsync([me.Id], name, name, "help", default, room.Id, sender.Id, Guid.NewGuid());

        Assert.Equal("Mention in " + new string('n', 188) + "…", Stored(t, "chat.mention"));
        Assert.Equal("EMERGENCY in " + new string('n', 186) + "…", Stored(t, "chat.emergency"));
    }

    [Fact]
    public async Task A_missed_call_from_a_very_long_name_fits()
    {
        using var t = new TestDb();
        var (caller, me) = (t.AddUser("NT_C"), t.AddUser("NT_M"));
        var (callId, at) = (Guid.NewGuid(), DateTime.UtcNow);
        t.Db.CallRooms.Add(new CallRoom { Id = callId, Kind = "user", Status = CallStatus.Missed, CreatorId = caller.Id, StartedAt = at, EndedAt = at, Version = 1 });
        t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = callId, PerformerId = me.Id, Direction = "incoming", Result = "missed", StartedAt = at });
        t.Db.SaveChanges();

        await MissedCallNotifications.SyncAsync(t.Verify(), new CallRoomDto(callId, "user", CallStatus.Missed, null, caller.Id, at, null, at, null,
            [new CallParticipantDto(caller.Id, caller.Nik, new string('n', 250), "joined", false, false, at)]), default);

        var title = Stored(t, MissedCallNotifications.EventType);
        Assert.Equal(200, title.Length);
        Assert.StartsWith("Missed call from nnn", title);
    }
}
