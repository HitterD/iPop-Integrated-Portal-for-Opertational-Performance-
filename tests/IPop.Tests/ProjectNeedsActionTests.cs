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

/// A task reminder leaves Needs action when the task is done, due later or no longer that person's, on every way to do so;
/// a mention when the task is opened or replied to (notification contract section 4).
public sealed class ProjectNeedsActionTests
{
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

    /// The same for a silent notification, which only refreshes the bell.
    private sealed class AfterQuiet(Action? then) : IPop.Application.Realtime.IRealtime
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) { then?.Invoke(); return Task.CompletedTask; }
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Broken : INotificationNeeds
    {
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct) => throw new InvalidOperationException("notifications down");
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => throw new InvalidOperationException();
    }

    private static readonly DateTime Due = DateTime.UtcNow.Date.AddDays(2);

    private static NotificationGatewayService Gateway(IPopDbContext db, Action? then = null) =>
        new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new AfterSave(then), new PushQueue());

    private static NotificationNeeds Needs(IPopDbContext db) => new(db, NullLogger<NotificationNeeds>.Instance);

    /// A task due in two days, assigned to the member and the manager.
    private static async Task<Guid> TaskAsync(ProjectDHost h)
    {
        var svc = new ProjectService(h.T.Verify());
        var made = await svc.CreateTaskAsync(h.Owner.Id, new CreateTaskRequest(h.P, null, "Pump", null, "todo", null, Due.AddDays(-1), Due, null, null, null), default);
        Assert.True(made.Success, made.Error);
        foreach (var u in new[] { h.Member, h.Manager })
            Assert.True((await svc.AssignUserAsync(h.Owner.Id, made.Task!.Id, u.Id, null, default)).Success);
        return made.Task!.Id;
    }

    private static async Task RemindAsync(ProjectDHost h, Guid task, Action? then = null)
    {
        await using var db = h.T.Verify();
        db.ProjectTaskReminders.Add(new ProjectTaskReminder { Id = Guid.NewGuid(), TaskId = task, OffsetHours = 72, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await using var run = h.T.Verify();
        await TaskReminderWorker.RunOnceAsync(run, Gateway(run, then), DateTime.UtcNow, NullLogger.Instance, default, Needs(run));
    }

    private static async Task MentionAsync(ProjectDHost h, Guid task, params User[] people)
    {
        await using var db = h.T.Verify();
        var c = new ProjectTaskComment { Id = Guid.NewGuid(), TaskId = task, AuthorId = h.Owner.Id, CreatedAt = DateTime.UtcNow, Content = string.Join(" ", people.Select(p => "@" + p.Name)) };
        db.ProjectTaskComments.Add(c);
        await db.SaveChangesAsync();
        Assert.Equal(people.Length, await ProjectCommentMentions.NotifyAsync(db, Gateway(db), task, c.Id, h.Owner.Id, c.Content, default));
    }

    /// What still waits for this person about the task, as Needs action shows it.
    private static List<string> Waiting(ProjectDHost h, User u, Guid task)
    {
        using var db = h.T.Verify();
        var key = NotificationTargetKey.For("task", task);
        return db.NotificationDeliveries.Where(d => d.UserId == u.Id && d.TargetKey == key).Where(NotificationViews.NeedsOpen(DateTime.UtcNow)).Select(d => d.Needs!).ToList();
    }

    private static async Task Ok(Task<HttpResponseMessage> send)
    {
        var res = await send;
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
    }

    private static Task<HttpResponseMessage> Bulk(ProjectDHost h, Guid task, string action, string value) =>
        h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/tasks/bulk", new BulkTaskRequest([task], action, value));

    private static async Task DoAsync(ProjectDHost h, string how, Guid task)
    {
        var url = $"/api/projects/tasks/{task}";
        var later = Due.AddDays(5);
        switch (how)
        {
            case "move done": await Ok(h.Send(h.Member, HttpMethod.Post, url + "/move", new TaskMoveRequest("done", null))); break;
            case "edit done": await Ok(h.Send(h.Member, HttpMethod.Put, url, new { status = "done" })); break;
            case "bulk done": await Ok(Bulk(h, task, "status", "done")); break;
            case "status becomes done":
            {
                // The label the task has is moved to the Done stage.
                await using var db = h.T.Verify();
                await new ProjectStatusService(db).EnsureStatusesAsync(h.P, default);
                var list = await db.ProjectStatusOptions.Where(o => o.ProjectId == h.P).OrderBy(o => o.SortOrder).ToListAsync();
                var mine = list.First(o => o.Stage == "doing");
                await db.ProjectTasks.Where(t => t.Id == task).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "doing").SetProperty(t => t.StatusOptionId, mine.Id));
                await Ok(h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}/statuses", new SaveStatusOptionsRequest(
                    [.. list.Select(o => new SaveStatusOptionRequest(o.Id, o.Label, o.Color, o.Id == mine.Id ? "done" : o.Stage))])));
                break;
            }
            case "edit later": await Ok(h.Send(h.Member, HttpMethod.Put, url, new { dueDate = later })); break;
            case "edit no date": await Ok(h.Send(h.Member, HttpMethod.Put, url, new { clearDueDate = true })); break;
            case "bulk later": await Ok(Bulk(h, task, "due", later.ToString("yyyy-MM-dd"))); break;
            case "gantt later": await Ok(h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/gantt/reschedule/apply", new RescheduleRequest(task, later.AddDays(-1), "single", later))); break;
            case "gantt undo later": await Ok(h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/gantt/reschedule/revert", new RescheduleRevertRequest([new(task, later.AddDays(-1), later)]))); break;
            case "unassign": await Ok(h.Send(h.Owner, HttpMethod.Delete, $"{url}/assignees/{h.Member.Id}")); break;
            case "bulk unassign": await Ok(Bulk(h, task, "unassign", h.Member.Id.ToString())); break;
            case "reassign": await Ok(h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/workload/reassign", new WorkloadReassignRequest(task, h.Member.Id, h.Owner.Id))); break;
            case "remove member": await Ok(h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}/members/{h.Member.Id}")); break;
            case "edit earlier": await Ok(h.Send(h.Member, HttpMethod.Put, url, new { dueDate = Due.AddDays(-1) })); break;
            case "edit title": await Ok(h.Send(h.Member, HttpMethod.Put, url, new { title = "Pump 2", dueDate = Due })); break;
            case "in progress": await Ok(h.Send(h.Member, HttpMethod.Post, url + "/move", new TaskMoveRequest("doing", null))); break;
            case "bulk earlier": await Ok(Bulk(h, task, "due", Due.AddDays(-1).ToString("yyyy-MM-dd"))); break;
            case "open": await Ok(h.Send(h.Member, HttpMethod.Get, url + "/comments")); break;
            default: throw new ArgumentException(how);
        }
    }

    [Theory]
    [InlineData("move done", false, false)]
    [InlineData("edit done", false, false)]
    [InlineData("bulk done", false, false)]
    [InlineData("status becomes done", false, false)]
    [InlineData("edit later", false, false)]
    [InlineData("edit no date", false, false)]
    [InlineData("bulk later", false, false)]
    [InlineData("gantt later", false, false)]
    [InlineData("gantt undo later", false, false)]
    [InlineData("unassign", false, true)]
    [InlineData("bulk unassign", false, true)]
    [InlineData("reassign", false, true)]
    [InlineData("remove member", false, true)]
    // Still something to do.
    [InlineData("edit earlier", true, true)]
    [InlineData("bulk earlier", true, true)]
    [InlineData("edit title", true, true)]
    [InlineData("in progress", true, true)]
    [InlineData("open", true, true)]
    public async Task A_due_reminder_waits_until_the_task_is_done_postponed_or_someone_elses(string how, bool member, bool manager)
    {
        await using var h = await ProjectDHost.StartAsync();
        var (task, other) = (await TaskAsync(h), await TaskAsync(h));
        await RemindAsync(h, task);
        await RemindAsync(h, other);
        Assert.Equal(["task"], Waiting(h, h.Member, task));
        Assert.Equal(["task"], Waiting(h, h.Manager, task));

        await DoAsync(h, how, task);

        Assert.Equal(member, Waiting(h, h.Member, task).Count > 0);
        Assert.Equal(manager, Waiting(h, h.Manager, task).Count > 0);
        Assert.Equal(["task"], Waiting(h, h.Manager, other));
    }

    [Fact]
    public async Task Due_tomorrow_waits_too_and_a_refused_change_settles_nothing()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        await using (var db = h.T.Verify())
        {
            Assert.Equal(1, await db.ProjectAutomations.Where(a => a.ProjectId == h.P && a.Kind == ProjectAutomationCatalogue.DueTomorrowRemind)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, true)));
            await ProjectAutomationWorker.RunOnceAsync(db, Gateway(db), Due.AddDays(-1).AddHours(9), DateTime.UtcNow, NullLogger.Instance, default, Needs(db));
        }
        Assert.Equal(["task"], Waiting(h, h.Member, task));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Viewer, HttpMethod.Post, $"/api/projects/tasks/{task}/move", new TaskMoveRequest("done", null))).StatusCode);
        Assert.Equal(["task"], Waiting(h, h.Member, task));
        await DoAsync(h, "move done", task);
        Assert.Empty(Waiting(h, h.Member, task));
    }

    [Theory]
    [InlineData("move done", false, false)]
    [InlineData("edit later", false, false)]
    [InlineData("unassign", false, true)]
    [InlineData("in progress", true, true)]
    public async Task A_change_while_the_reminder_is_being_sent_counts(string how, bool member, bool manager)
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        h.T.Verify().Users.ExecuteUpdate(s => s.SetProperty(u => u.PresenceLastSeenAt, DateTime.UtcNow));   // the hook only runs for people who are online
        var ran = 0;
        // The change is over before the second person's reminder is written.
        await RemindAsync(h, task, () => { if (ran++ == 0) DoAsync(h, how, task).GetAwaiter().GetResult(); });
        Assert.True(ran > 0);
        Assert.Equal(member, Waiting(h, h.Member, task).Count > 0);
        Assert.Equal(manager, Waiting(h, h.Manager, task).Count > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_mention_waits_until_that_person_opens_the_task_or_replies(bool reply)
    {
        await using var h = await ProjectDHost.StartAsync();
        var (task, other) = (await TaskAsync(h), await TaskAsync(h));
        await RemindAsync(h, task);
        await MentionAsync(h, task, h.Member, h.Manager);
        await MentionAsync(h, other, h.Member);
        Assert.Equal(["reply", "task"], Waiting(h, h.Member, task).Order());

        // Someone who may not see the task settles nothing, and neither does the task list.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Get, $"/api/projects/tasks/{task}/comments")).StatusCode);
        await Ok(h.Send(h.Member, HttpMethod.Get, $"/api/projects/{h.P}/tasks"));
        Assert.Equal(2, Waiting(h, h.Member, task).Count);

        var url = $"/api/projects/tasks/{task}/comments";
        await Ok(reply ? h.Send(h.Member, HttpMethod.Post, url, new { content = "On it" }) : h.Send(h.Member, HttpMethod.Get, url));

        Assert.Equal(["task"], Waiting(h, h.Member, task));   // reading does not finish the task
        Assert.Equal(["reply", "task"], Waiting(h, h.Manager, task).Order());
        Assert.Equal(["reply"], Waiting(h, h.Member, other));
        await MentionAsync(h, task, h.Member);
        Assert.Equal(["reply", "task"], Waiting(h, h.Member, task).Order());   // mentioned again
    }

    [Fact]
    public async Task A_deleted_task_leaves_Needs_action_once_Undo_is_over()
    {
        await using var h = await ProjectDHost.StartAsync();
        var (task, other) = (await TaskAsync(h), await TaskAsync(h));
        await RemindAsync(h, task);
        await RemindAsync(h, other);
        await MentionAsync(h, task, h.Member);
        async Task<List<string>> NeedsViewAsync()
        {
            await using var db = h.T.Verify();
            var (items, _) = await NotificationGroupQuery.PageAsync(db, h.Member.Id, new GroupFilter("needs"), DateTime.UtcNow, default);
            Assert.Equal(items.Count, (await NotificationGroupQuery.CountsAsync(db, h.Member.Id, DateTime.UtcNow, default)).Needs);
            return items.Select(i => i.Key).Order().ToList();
        }
        var (gone, stays) = (NotificationTargetKey.For("task", task), NotificationTargetKey.For("task", other));
        Assert.Equal(new[] { gone, stays }.Order(), await NeedsViewAsync());

        await Ok(h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/tasks/{task}"));
        Assert.Equal(2, (await NeedsViewAsync()).Count);   // Undo brings it back as it was
        await using (var db = h.T.Verify())
            await ProjectAutomationWorker.RunOnceAsync(db, null, DateTime.Today.AddHours(3), DateTime.UtcNow.AddMinutes(3), NullLogger.Instance, default);

        Assert.Equal([stays], await NeedsViewAsync());
    }

    /// One tick on the task's due day (or another), local time.
    private static async Task TickAsync(ProjectDHost h, int hour = 9, int days = 0, Action? then = null)
    {
        await using var db = h.T.Verify();
        var gateway = new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new AfterSave(null), new PushQueue(), new AfterQuiet(then));
        await ProjectAutomationWorker.RunOnceAsync(db, gateway, Due.AddDays(days).AddHours(hour), DateTime.UtcNow, NullLogger.Instance, default, Needs(db));
    }

    private static List<NotificationDelivery> DueToday(ProjectDHost h, User u) => h.T.Verify().NotificationDeliveries.Include(d => d.Request)
        .Where(d => d.UserId == u.Id && d.Request.EventType == "project.task_due_today").ToList();

    [Fact]
    public async Task Due_today_without_a_reminder_gives_each_person_one_quiet_line()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        // A new project reminds people the day before; without that rule nobody was told yet.
        await h.T.Verify().ProjectAutomations.Where(a => a.ProjectId == h.P).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, false));
        await TickAsync(h, hour: 7);
        await TickAsync(h, days: -1);
        await TickAsync(h, days: 1);
        Assert.Empty(DueToday(h, h.Member));

        int Popups() => h.T.Verify().PushJobs.Count(j => j.Kind == "notif");
        var popups = Popups();
        await TickAsync(h);
        await TickAsync(h, hour: 10);
        Assert.Equal(popups, Popups());
        foreach (var u in new[] { h.Member, h.Manager })
        {
            var line = Assert.Single(DueToday(h, u));
            Assert.Equal(("silent", "task", NotificationTargetKey.For("task", task), "Due today: Pump"), (line.QuietReason, line.Needs, line.TargetKey, line.Request.Title));
        }
        Assert.Equal(["task"], Waiting(h, h.Member, task));
        Assert.Empty(DueToday(h, h.Owner));

        // Someone who gets the task during the day hears of it once; the others are not told again.
        Assert.True((await new ProjectService(h.T.Verify()).AssignUserAsync(h.Owner.Id, task, h.Owner.Id, null, default)).Success);
        await TickAsync(h, hour: 11);
        await TickAsync(h, hour: 12);
        Assert.Single(DueToday(h, h.Owner));
        Assert.Single(DueToday(h, h.Member));

        await DoAsync(h, "move done", task);
        await TickAsync(h, hour: 13);
        Assert.Empty(Waiting(h, h.Member, task));
    }

    [Fact]
    public async Task Due_today_of_a_task_with_a_very_long_title_fits_the_column()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        var title = new string('a', 187) + "😀" + new string('b', 100);   // the cut falls inside the emoji
        await h.T.Verify().ProjectTasks.Where(t => t.Id == task).ExecuteUpdateAsync(s => s.SetProperty(t => t.Title, title));
        await TickAsync(h);
        // SQLite does not enforce the length, PostgreSQL does.
        await using var db = h.T.Verify();
        var max = db.Model.FindEntityType(typeof(NotificationRequest))!.FindProperty(nameof(NotificationRequest.Title))!.GetMaxLength();
        Assert.Equal(200, max);
        Assert.Equal("Due today: " + new string('a', 187) + "…", Assert.Single(DueToday(h, h.Member)).Request.Title);
        Assert.Equal(new string('x', 200), ProjectNotifications.Fit(new string('x', 200)));
    }

    [Theory]
    [InlineData("reminder")]
    [InlineData("done")]
    [InlineData("no assignee")]
    [InlineData("template")]
    [InlineData("deleted task")]
    [InlineData("closed")]
    [InlineData("cancelled")]
    [InlineData("deleted project")]
    [InlineData("told yesterday")]
    public async Task Due_today_is_not_sent(string why)
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        await using (var db = h.T.Verify())
        {
            var (tasks, project) = (db.ProjectTasks.Where(t => t.Id == task), db.Projects.Where(p => p.Id == h.P));
            switch (why)
            {
                case "reminder": db.ProjectTaskReminders.Add(new ProjectTaskReminder { Id = Guid.NewGuid(), TaskId = task, OffsetHours = 1, CreatedAt = DateTime.UtcNow }); await db.SaveChangesAsync(); break;
                case "done": await DoAsync(h, "move done", task); break;
                case "no assignee": await db.ProjectTaskAssignees.Where(a => a.TaskId == task).ExecuteDeleteAsync(); break;
                case "template": await tasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.IsTemplate, true)); break;
                case "deleted task": await Ok(h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/tasks/{task}")); break;
                case "closed": await Ok(h.Send(h.Owner, HttpMethod.Post, $"/api/projects/{h.P}/close", new { })); break;
                case "cancelled": await project.ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "cancelled")); break;
                case "deleted project": await Ok(h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/{h.P}")); break;
                case "told yesterday":
                    await db.ProjectAutomations.Where(a => a.ProjectId == h.P && a.Kind == ProjectAutomationCatalogue.DueTomorrowRemind).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, true));
                    await TickAsync(h, days: -1);
                    Assert.Equal(["task"], Waiting(h, h.Member, task));
                    break;
            }
        }
        await TickAsync(h);
        Assert.Empty(DueToday(h, h.Member));
        Assert.Empty(DueToday(h, h.Manager));
    }

    [Fact]
    public async Task Due_today_follows_its_task_finished_while_sending_or_deleted()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        var ran = 0;
        await TickAsync(h, then: () => { if (ran++ == 0) DoAsync(h, "move done", task).GetAwaiter().GetResult(); });
        Assert.True(ran > 0);
        Assert.Empty(Waiting(h, h.Member, task));
        Assert.Empty(Waiting(h, h.Manager, task));

        var gone = await TaskAsync(h);
        await TickAsync(h, hour: 10);
        Assert.Equal(["task"], Waiting(h, h.Member, gone));
        await Ok(h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/tasks/{gone}"));
        await ProjectNotifications.CleanDeletedTasksAsync(h.T.Verify(), DateTime.UtcNow.AddMinutes(3), default);
        Assert.Empty(Waiting(h, h.Member, gone));
        Assert.Contains(DueToday(h, h.Member), d => d.Request is { Title: "Due today", Body: "Task deleted" });
    }

    [Fact]
    public async Task Notifications_that_fail_do_not_stop_the_change()
    {
        await using var h = await ProjectDHost.StartAsync();
        var task = await TaskAsync(h);
        await RemindAsync(h, task);
        Assert.True((await new ProjectService(h.T.Verify(), needs: new Broken()).MoveTaskAsync(h.Member.Id, task, new TaskMoveRequest("done", null), default)).Success);
        await ProjectNeeds.MentionSeenAsync(new Broken(), task, h.Member.Id);
        Assert.Equal("done", h.T.Verify().ProjectTasks.Single(t => t.Id == task).Status);
        Assert.Equal(["task"], Waiting(h, h.Member, task));
    }
}
