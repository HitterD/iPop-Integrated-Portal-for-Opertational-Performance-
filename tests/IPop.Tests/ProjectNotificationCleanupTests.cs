using System.Net;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S1 + S2 for Projects: whoever is taken out of a project loses its notifications (and those of its chat
/// room), a deleted comment leaves "Message deleted", and nobody else's notifications change.
public class ProjectNotificationCleanupTests
{
    private const string Secret = "gaji Sari 12.500.000";

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    /// Runs right after the notification is saved: the moment something else can happen at the same time.
    private sealed class AfterSave(Action? then) : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) { then?.Invoke(); return Task.CompletedTask; }
    }

    private static NotificationGatewayService Gateway(IPopDbContext db, Action? then = null) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new AfterSave(then), new PushQueue());

    private static ProjectService Projects(TestDb t, Action? then = null)
    {
        var db = t.Verify();
        return new ProjectService(db, Gateway(db, then));
    }

    private static List<(string Type, string Body)> Inbox(TestDb t, User u) => t.Verify().NotificationDeliveries.Where(d => d.UserId == u.Id)
        .Select(d => new { d.Request.EventType, d.Request.Body }).AsEnumerable().Select(x => (x.EventType, x.Body)).OrderBy(x => x).ToList();

    private static List<string> Types(TestDb t, User u) => Inbox(t, u).Select(x => x.Type).ToList();

    private static async Task<Guid> TaskAsync(ProjectDHost h, Guid? project = null) =>
        (await Projects(h.T).CreateTaskAsync(h.Owner.Id, new CreateTaskRequest(project ?? h.P, null, "Pump", null, "todo", null, null, null, null, null, null), default)).Task!.Id;

    /// A comment by the owner that mentions these people, with its notifications.
    private static async Task<Guid> CommentAsync(ProjectDHost h, Guid task, Action<Guid>? then = null, params User[] people)
    {
        var db = h.T.Verify();
        var c = new ProjectTaskComment { Id = Guid.NewGuid(), TaskId = task, AuthorId = h.Owner.Id, CreatedAt = DateTime.UtcNow,
            Content = string.Join(" ", people.Select(p => "@" + p.Name)) + " " + Secret };
        db.ProjectTaskComments.Add(c);
        await db.SaveChangesAsync();
        await ProjectCommentMentions.NotifyAsync(db, Gateway(db, then is null ? null : () => then(c.Id)), task, c.Id, h.Owner.Id, c.Content, default);
        return c.Id;
    }

    private static Task ChatNoticeAsync(ProjectDHost h, Guid room, User u) => Gateway(h.T.Verify()).PublishInternalAsync("chat", "chat.message", "Room", Secret,
        new NotificationTarget(UserId: u.Id), targetUrl: $"/chat/{room}");

    [Fact]
    public async Task Someone_removed_loses_the_projects_notifications_and_its_chat_rooms_the_others_keep_theirs()
    {
        await using var h = await ProjectDHost.StartAsync();
        var room = h.T.Verify().ProjectRooms.Single(r => r.ProjectId == h.P).RoomId;
        var elsewhere = h.T.AddRoom("group", "Other").Id;
        h.T.AddMember(room, h.Member.Id); h.T.AddMember(room, h.Manager.Id);
        var other = (await Projects(h.T).CreateProjectAsync(h.Owner.Id, new CreateProjectRequest("Other", null, 2026, h.Member.Id, null, null, null, null), default)).Project!.Id;
        var task = await TaskAsync(h);
        foreach (var u in new[] { h.Member, h.Manager })
        {
            Assert.True((await Projects(h.T).AssignUserAsync(h.Owner.Id, task, u.Id, null, default)).Success);
            await ChatNoticeAsync(h, room, u);
        }
        await ChatNoticeAsync(h, elsewhere, h.Member);
        await CommentAsync(h, task, null, h.Member, h.Manager);
        Assert.Equal(["chat.message", "chat.message", "project.member_added", "project.task_assigned", "project.task_mention"], Types(h.T, h.Member));
        var manager = Inbox(h.T, h.Manager);
        Assert.Equal(3, manager.Count);

        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}/members/{h.Member.Id}")).StatusCode);

        // Left: the other chat and the other project.
        Assert.Equal(["chat.message", "project.member_added"], Types(h.T, h.Member));
        var left = h.T.Verify().NotificationDeliveries.Where(d => d.UserId == h.Member.Id).Select(d => d.Request.TargetUrl).ToList();
        Assert.Equal(new[] { $"/chat/{elsewhere}", $"/projects/{other}" }.Order(), left.Order());
        Assert.Equal(manager, Inbox(h.T, h.Manager));
        Assert.NotNull(h.T.Verify().ChatRoomMembers.Single(m => m.RoomId == room && m.UserId == h.Member.Id).LeftAt);
    }

    [Fact]
    public async Task A_refused_removal_clears_nothing()
    {
        await using var h = await ProjectDHost.StartAsync();
        await CommentAsync(h, await TaskAsync(h), null, h.Member);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Viewer, HttpMethod.Delete, $"/api/projects/{h.P}/members/{h.Member.Id}")).StatusCode);
        Assert.Single(Inbox(h.T, h.Member));
    }

    [Fact]
    public async Task A_deleted_comment_reads_Message_deleted_and_other_comments_keep_their_text()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        var gone = await CommentAsync(h, task, null, h.Member, h.Manager);
        await CommentAsync(h, task, null, h.Member);

        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/tasks/{task}/comments/{gone}")).StatusCode);

        Assert.Equal([("project.task_mention", "Message deleted")], Inbox(h.T, h.Manager));
        var member = Inbox(h.T, h.Member).Select(x => x.Body).ToList();
        Assert.Equal(2, member.Count);
        Assert.Single(member, "Message deleted");
        Assert.Single(member, b => b.Contains(Secret));
        // The toasts of the deleted one close; the other comment's stays.
        Assert.Equal(2, h.T.Verify().PushJobs.Count(j => j.Kind == "close"));
    }

    [Fact]
    public async Task Removed_or_deleted_while_the_notification_is_being_written()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        // The broadcast (the hook) only runs for people who are online.
        h.T.Verify().Users.ExecuteUpdate(s => s.SetProperty(u => u.PresenceLastSeenAt, DateTime.UtcNow));
        var ran = 0;
        void Remove(User u) { ran++; Assert.True(Projects(h.T).RemoveMemberAsync(h.Owner.Id, h.P, u.Id, default).GetAwaiter().GetResult().Success); }

        Assert.True((await Projects(h.T, () => Remove(h.Member)).AssignUserAsync(h.Owner.Id, task, h.Member.Id, null, default)).Success);
        Assert.Empty(Inbox(h.T, h.Member));
        Assert.True((await Projects(h.T, () => Remove(h.Outsider)).AddMemberAsync(h.Owner.Id, h.P, new AddProjectMemberRequest(h.Outsider.Id, "member"), default)).Success);
        Assert.Empty(Inbox(h.T, h.Outsider));
        await CommentAsync(h, task, id => h.T.Verify().ProjectTaskComments.Where(c => c.Id == id).ExecuteUpdate(s => s.SetProperty(c => c.IsDeleted, true)), h.Manager);
        Assert.Equal([("project.task_mention", "Message deleted")], Inbox(h.T, h.Manager));
        await CommentAsync(h, task, _ => Remove(h.Viewer), h.Viewer);
        Assert.Empty(Inbox(h.T, h.Viewer));
        Assert.Equal(3, ran);
    }

    [Fact]
    public async Task Added_or_assigned_again_notifies_again()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        for (var i = 0; i < 2; i++)
        {
            await Projects(h.T).AssignUserAsync(h.Owner.Id, task, h.Member.Id, null, default);
            await Projects(h.T).UnassignUserAsync(h.Owner.Id, task, h.Member.Id, default);
        }
        Assert.Equal(["project.task_assigned", "project.task_assigned"], Types(h.T, h.Member));

        for (var i = 0; i < 2; i++)
        {
            await Projects(h.T).RemoveMemberAsync(h.Owner.Id, h.P, h.Member.Id, default);
            Assert.Empty(Inbox(h.T, h.Member));
            await Projects(h.T).AddMemberAsync(h.Owner.Id, h.P, new AddProjectMemberRequest(h.Member.Id, "member"), default);
            Assert.Equal(["project.member_added"], Types(h.T, h.Member));
        }
        Assert.All(h.T.Verify().NotificationRequests.Select(r => r.IdempotencyKey).ToList(), k => Assert.InRange(k.Length, 1, 120));
    }

    [Fact]
    public async Task A_deleted_project_takes_everyones_notifications_about_it_and_its_chat_room_with_it()
    {
        await using var h = await ProjectDHost.StartAsync();
        var room = h.T.Verify().ProjectRooms.Single(r => r.ProjectId == h.P).RoomId;
        var elsewhere = h.T.AddRoom("group", "Other").Id;
        // The outsider is only in the chat room.
        foreach (var u in new[] { h.Member, h.Manager, h.Outsider }) h.T.AddMember(room, u.Id);
        var other = (await Projects(h.T).CreateProjectAsync(h.Owner.Id, new CreateProjectRequest("Other", null, 2026, h.Member.Id, null, null, null, null), default)).Project!.Id;
        var task = await TaskAsync(h);
        await CommentAsync(h, task, null, h.Member, h.Manager, h.Viewer);
        foreach (var u in new[] { h.Owner, h.Member, h.Manager, h.Outsider }) await ChatNoticeAsync(h, room, u);
        foreach (var u in new[] { h.Member, h.Outsider }) await ChatNoticeAsync(h, elsewhere, u);

        // Refused: nothing changes.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Manager, HttpMethod.Delete, $"/api/projects/{h.P}")).StatusCode);
        Assert.Equal(["chat.message", "project.task_mention"], Types(h.T, h.Manager));

        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}")).StatusCode);

        foreach (var u in new[] { h.Owner, h.Manager, h.Viewer }) Assert.Empty(Inbox(h.T, u));
        Assert.Equal(["chat.message"], Types(h.T, h.Outsider));
        Assert.Equal(["chat.message", "project.member_added"], Types(h.T, h.Member));
        var left = h.T.Verify().NotificationDeliveries.Where(d => d.UserId == h.Member.Id).Select(d => d.Request.TargetUrl).ToList();
        Assert.Equal(new[] { $"/chat/{elsewhere}", $"/projects/{other}" }.Order(), left.Order());
    }

    private static Task<ProjectOpResult<bool>> ReassignAsync(ProjectDHost h, Guid task, User from, User to, Action? then = null)
    {
        var db = h.T.Verify();
        return new ProjectOverviewService(db, Gateway(db, then)).ReassignAsync(h.P, h.Owner.Id, new WorkloadReassignRequest(task, from.Id, to.Id), default);
    }

    [Fact]
    public async Task A_task_moved_back_and_forth_notifies_each_time_and_a_retry_does_not()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        await Projects(h.T).AssignUserAsync(h.Owner.Id, task, h.Member.Id, null, default);
        Assert.True((await ReassignAsync(h, task, h.Member, h.Manager)).Success);
        Assert.True((await ReassignAsync(h, task, h.Manager, h.Member)).Success);
        Assert.Equal(["project.task_assigned", "project.task_assigned", "project.task_unassigned"], Types(h.T, h.Member));
        Assert.Equal(["project.task_assigned", "project.task_unassigned"], Types(h.T, h.Manager));

        var now = DateTime.UtcNow;
        h.T.Verify().ProjectTasks.Where(t => t.Id == task).ExecuteUpdate(s => s.SetProperty(t => t.DueDate, now.AddHours(10)));
        var db = h.T.Verify();
        var reminder = new ProjectTaskReminder { Id = Guid.NewGuid(), TaskId = task, OffsetHours = 24, CreatedAt = now };
        db.ProjectTaskReminders.Add(reminder);
        await db.SaveChangesAsync();
        for (var i = 0; i < 2; i++)
        {
            var run = h.T.Verify();
            await TaskReminderWorker.RunOnceAsync(run, Gateway(run), now, NullLogger.Instance, default);
            // As after a crash between the notification and the mark.
            h.T.Verify().ProjectTaskReminders.Where(r => r.Id == reminder.Id).ExecuteUpdate(s => s.SetProperty(r => r.SentAt, (DateTime?)null));
        }
        Assert.Single(Types(h.T, h.Member), "project.task_due_reminder");
        Assert.All(h.T.Verify().NotificationRequests.Select(r => r.IdempotencyKey).ToList(), k => Assert.InRange(k.Length, 1, 120));
    }

    [Fact]
    public async Task Access_lost_while_a_task_is_moved_or_before_a_reminder_leaves_nothing_behind()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        h.T.Verify().Users.ExecuteUpdate(s => s.SetProperty(u => u.PresenceLastSeenAt, DateTime.UtcNow));
        await Projects(h.T).AssignUserAsync(h.Owner.Id, task, h.Member.Id, null, default);
        var ran = 0;
        void DeleteProject()
        {
            if (ran++ == 0) Assert.True(Projects(h.T).DeleteProjectAsync(h.Owner.Id, h.P, default).GetAwaiter().GetResult().Success);
        }

        Assert.True((await ReassignAsync(h, task, h.Member, h.Manager, DeleteProject)).Success);
        Assert.Equal(1, ran);   // the second person was not told about a project that is gone
        Assert.Empty(Inbox(h.T, h.Manager));
        Assert.Empty(Inbox(h.T, h.Member));

        // A reminder that was still waiting says nothing either.
        var now = DateTime.UtcNow;
        h.T.Verify().ProjectTasks.Where(t => t.Id == task).ExecuteUpdate(s => s.SetProperty(t => t.DueDate, now.AddHours(10)));
        var db = h.T.Verify();
        db.ProjectTaskReminders.Add(new ProjectTaskReminder { Id = Guid.NewGuid(), TaskId = task, OffsetHours = 24, CreatedAt = now });
        await db.SaveChangesAsync();
        var run = h.T.Verify();
        await TaskReminderWorker.RunOnceAsync(run, Gateway(run), now, NullLogger.Instance, default);
        Assert.Empty(Inbox(h.T, h.Manager));
        Assert.NotNull(h.T.Verify().ProjectTaskReminders.Single().SentAt);
    }

    [Fact]
    public async Task A_form_submitter_outside_the_project_keeps_hearing_about_the_request_one_who_is_removed_does_not()
    {
        await using var h = await ProjectDHost.StartAsync();
        h.T.Verify().Users.ExecuteUpdate(s => s.SetProperty(u => u.PresenceLastSeenAt, DateTime.UtcNow));
        async Task<Guid> RequestAsync(User by)
        {
            var id = await TaskAsync(h);
            var db = h.T.Verify();
            var form = db.ProjectForms.FirstOrDefault(f => f.ProjectId == h.P)?.Id;
            if (form is null)
            {
                await new ProjectFormService(db).SaveAsync(h.P, h.Owner.Id, new SaveProjectFormRequest(true, "Ask", "", "project", null, [new("t", "Title", "text", true, null, "title")]), default);
                form = db.ProjectForms.First(f => f.ProjectId == h.P).Id;
            }
            db.ProjectFormSubmissions.Add(new ProjectFormSubmission { Id = Guid.NewGuid(), ProjectId = h.P, FormId = form.Value, SubmitterId = by.Id, TaskId = id, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return id;
        }
        async Task StartAsync(Guid id, Action? then = null) =>
            Assert.True((await Projects(h.T, then).MoveTaskAsync(h.Owner.Id, id, new TaskMoveRequest("doing", 100), default)).Success);

        await StartAsync(await RequestAsync(h.Outsider));
        Assert.Equal(["project.form_request_update"], Types(h.T, h.Outsider));
        await StartAsync(await RequestAsync(h.Member), () => Projects(h.T).RemoveMemberAsync(h.Owner.Id, h.P, h.Member.Id, default).GetAwaiter().GetResult());
        Assert.Empty(Inbox(h.T, h.Member));

        // The project is deleted while it is written, then an old tab still moves a task of it.
        var (byManager, byViewer) = (await RequestAsync(h.Manager), await RequestAsync(h.Viewer));
        var late = await RequestAsync(h.Outsider);
        await StartAsync(byManager, () => Assert.True(Projects(h.T).DeleteProjectAsync(h.Owner.Id, h.P, default).GetAwaiter().GetResult().Success));
        Assert.Empty(Inbox(h.T, h.Manager));
        await StartAsync(byViewer);
        await StartAsync(late);
        Assert.Empty(Inbox(h.T, h.Viewer));
        Assert.Single(Inbox(h.T, h.Outsider));   // only the first one
    }

    private static Task<int> SweepAsync(ProjectDHost h, TimeSpan later) =>
        ProjectNotifications.CleanDeletedTasksAsync(h.T.Verify(), DateTime.UtcNow + later, default);

    private static List<(string Title, string Body)> Texts(TestDb t, User u) => t.Verify().NotificationDeliveries.Where(d => d.UserId == u.Id)
        .Select(d => new { d.Request.Title, d.Request.Body }).AsEnumerable().Select(x => (x.Title, x.Body)).OrderBy(x => x).ToList();

    [Fact]
    public async Task Notifications_of_a_deleted_task_read_Task_deleted_once_Undo_is_over_the_others_stay()
    {
        await using var h = await ProjectDHost.StartAsync();
        var (task, other) = (await TaskAsync(h), await TaskAsync(h));
        await Projects(h.T).AssignUserAsync(h.Owner.Id, task, h.Member.Id, null, default);
        await CommentAsync(h, task, null, h.Member, h.Manager);
        await CommentAsync(h, other, null, h.Manager);
        var before = Texts(h.T, h.Member);

        async Task<Guid> DeleteAsync() => (await Projects(h.T).DeleteTaskAsync(h.Owner.Id, task, default)).BatchId!.Value;
        // Undo in time: nothing changes, not even later.
        var batch = await DeleteAsync();
        Assert.Equal(0, await SweepAsync(h, TimeSpan.FromSeconds(100)));
        Assert.True((await Projects(h.T).RestoreTasksAsync(h.Owner.Id, h.P, batch, default)).Success);
        Assert.Equal(0, await SweepAsync(h, TimeSpan.FromHours(1)));
        Assert.Equal(before, Texts(h.T, h.Member));

        batch = await DeleteAsync();
        // The worker's own tick does it, before 07:30 too.
        var db = h.T.Verify();
        await ProjectAutomationWorker.RunOnceAsync(db, null, DateTime.Today.AddHours(3), DateTime.UtcNow.AddMinutes(3), NullLogger.Instance, default);
        Assert.Equal(new[] { ("Task Assignment", "Task deleted"), ($"{h.Owner.Name} mentioned you in a task", "Task deleted") }.Order(), Texts(h.T, h.Member));
        var manager = Texts(h.T, h.Manager);
        Assert.Equal(2, manager.Count);
        Assert.Single(manager, x => x.Body == "Task deleted");
        Assert.Single(manager, x => x.Body.Contains(Secret) && x.Title.EndsWith("Pump"));
        Assert.Equal(3, h.T.Verify().PushJobs.Count(j => j.Kind == "close"));
        Assert.Equal(0, await SweepAsync(h, TimeSpan.FromMinutes(5)));   // once

        // The API still restores for a day; the old text is gone by then.
        Assert.True((await Projects(h.T).RestoreTasksAsync(h.Owner.Id, h.P, batch, default)).Success);
        Assert.All(Texts(h.T, h.Member), x => Assert.Equal("Task deleted", x.Body));
    }

    [Fact]
    public async Task The_timer_notice_of_a_deleted_task_is_found_although_it_links_to_the_project()
    {
        await using var h = await ProjectDHost.StartAsync();
        var (task, other) = (await TaskAsync(h), await TaskAsync(h));
        foreach (var t in new[] { task, other })
        {
            var db = h.T.Verify();
            var entry = new TaskTimeEntry { Id = Guid.NewGuid(), TaskId = t, UserId = h.Member.Id, StartedAt = DateTime.UtcNow.AddHours(-11), EndedAt = DateTime.UtcNow.AddHours(-1), Minutes = 600, Source = "timer", AutoStopped = true, CreatedAt = DateTime.UtcNow };
            db.TaskTimeEntries.Add(entry);
            await db.SaveChangesAsync();
            await ProjectNotifications.PublishAsync(db, Gateway(db), h.P, h.Member.Id, "project.timer_auto_stopped", "Timer auto-stopped: Pump", Secret, ProjectNotifications.TimerKey(entry.Id), $"/projects/{h.P}", default);
        }
        await Projects(h.T).DeleteTaskAsync(h.Owner.Id, task, default);
        Assert.Equal(1, await SweepAsync(h, TimeSpan.FromMinutes(3)));
        Assert.Equal(new[] { ("Timer auto-stopped", "Task deleted"), ("Timer auto-stopped: Pump", Secret) }.Order(), Texts(h.T, h.Member));
    }

    private sealed class Browser : IWebPushTransport
    {
        public readonly List<string> Shown = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct) { Shown.Add(json); return Task.FromResult(PushSendOutcome.Accepted); }
    }

    /// The push worker was behind: what it still had to send names the task.
    [Theory]
    [InlineData("Task deleted", 0)]
    [InlineData("Message deleted", 0)]
    [InlineData("Task deleted yesterday", 1)]
    public async Task A_push_that_still_waits_is_not_sent(string body, int sent)
    {
        await using var h = await ProjectDHost.StartAsync();
        var (now, db, web) = (DateTime.UtcNow, h.T.Verify(), new Browser());
        db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = h.Member.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/x", P256dh = "k", Auth = "a", Label = "Chrome", CreatedAt = now, LastSeenAt = now });
        db.AuthSessions.Add(new AuthSession { Id = Guid.NewGuid(), UserId = h.Member.Id, RefreshTokenHash = "x", CreatedAt = now, ExpiresAt = now.AddDays(90) });
        await db.SaveChangesAsync();
        await Projects(h.T).AssignUserAsync(h.Owner.Id, await TaskAsync(h), h.Member.Id, null, default);
        h.T.Verify().NotificationRequests.ExecuteUpdate(s => s.SetProperty(r => r.Body, body));
        await new PushDispatcher(h.T.Verify(), web, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance).ProcessAsync(DateTime.UtcNow, default);
        Assert.Equal(sent, web.Shown.Count);
    }

    [Theory]
    [InlineData("Sari mentioned you in Pump: urgent", "Sari mentioned you in a task")]
    [InlineData("Task moved: Pump: urgent", "Task moved")]
    [InlineData("Your request is done", "Your request is done")]
    public void The_title_no_longer_names_the_task(string title, string expected) => Assert.Equal(expected, ProjectNotifications.TitleWithoutTask(title));
}
