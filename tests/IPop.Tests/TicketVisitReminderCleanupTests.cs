using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// The calendar reminder of an ICT visit follows the visit (audit S2): a cancelled visit leaves "Message deleted".
public partial class TicketTests
{
    private sealed class PlainHasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    private sealed class SilentBroadcaster : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// The real gateway, so reminders and ticket notices land in the database as they do live.
    private static (Rig Rig, NotificationGatewayService Gateway) SetupWithInbox()
    {
        var x = Setup();
        var gateway = new NotificationGatewayService(x.T.Db, new PlainHasher(), NullLogger<NotificationGatewayService>.Instance,
            new SilentBroadcaster(), new PushQueue());
        var cal = new IdeskCalendarSync(x.T.Db, x.Idesk, gateway, x.Rt);
        var svc = new TicketService(x.T.Db, x.Idesk, new TicketModuleCache(), gateway, x.Rt, NullLogger<TicketService>.Instance, cal);
        return (x with { Svc = svc, Cal = cal }, gateway);
    }

    /// A visit that starts soon enough for its reminder to be due.
    private static object VisitSoon(int minutes) => new
    {
        start = DateTime.UtcNow.AddMinutes(minutes).ToString("O"),
        end = DateTime.UtcNow.AddMinutes(minutes + 60).ToString("O"), hardwareType = "PRINTER",
    };

    private static List<(string Type, string Body)> Inbox(Rig x, User u)
    {
        using var db = x.T.Verify();
        return db.NotificationDeliveries.AsNoTracking().Where(d => d.UserId == u.Id)
            .Select(d => new { d.Request.EventType, d.Request.Body }).AsEnumerable().Select(r => (r.EventType, r.Body)).ToList();
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("gone")]
    public async Task A_cancelled_visit_leaves_Message_deleted_in_its_reminder_only(string how)
    {
        var (x, gateway) = SetupWithInbox(); using var _ = x.T;
        var u = x.T.AddUser("U1");
        var other = x.T.AddUser("U2");
        var cancelled = Remote(null, "U1") with { Category = "HARDWARE_INSTALLATION" };
        var kept = Remote(null, "U1") with { Category = "HARDWARE_INSTALLATION", Title = "Second printer" };
        var theirs = Remote(null, "U2") with { Category = "HARDWARE_INSTALLATION" };
        await x.Svc.ApplyWebhookAsync(Webhook("r1", "ticket.created", cancelled, visit: VisitSoon(8)));
        var slot = DateTime.UtcNow.Date.AddMinutes((int)DateTime.UtcNow.TimeOfDay.TotalMinutes + 10);
        await x.Svc.ApplyWebhookAsync(Webhook("r2", "ticket.created", kept,
            visit: new { start = slot.ToString("O"), end = slot.AddHours(1).ToString("O"), hardwareType = "PRINTER" }));
        await x.Svc.ApplyWebhookAsync(Webhook("r3", "ticket.created", theirs, visit: VisitSoon(12)));
        Assert.Equal(3, await MeetingReminderWorker.ProcessDueEventRemindersAsync(x.T.Db, gateway, default));

        if (how == "cancelled")
            await x.Svc.ApplyWebhookAsync(Webhook("r4", "ticket.status_changed",
                cancelled with { Status = TicketStatus.Cancelled, UpdatedAt = DateTime.UtcNow.AddSeconds(1) }, visit: VisitSoon(8)));
        else   // no longer listed by iDesk
        {
            x.Idesk.ListResult = new(IdeskOutcome.Ok,
                [kept with { Visit = new IdeskVisit(slot, slot.AddHours(1), "PRINTER") }]);
            await x.Svc.SyncAsync(u.Id, openOnly: false);
        }

        var reminders = Inbox(x, u).Where(n => n.Type == "calendar.reminder").Select(n => n.Body).ToList();
        Assert.Equal(2, reminders.Count);
        Assert.Single(reminders, NotificationCleanup.DeletedText);
        Assert.DoesNotContain(Inbox(x, other), n => n.Body == NotificationCleanup.DeletedText);
        Assert.All(Inbox(x, u).Where(n => n.Type != "calendar.reminder"), n => Assert.NotEqual(NotificationCleanup.DeletedText, n.Body));
        if (how == "cancelled") Assert.Contains(Inbox(x, u), n => n.Type == "ticket.status_changed");   // the notice itself
    }

    [Fact]
    public async Task A_moved_visit_retracts_the_old_reminder_and_reminds_again_even_back_at_the_first_time()
    {
        var (x, gateway) = SetupWithInbox(); using var _ = x.T;
        var u = x.T.AddUser("U1");
        var remote = Remote(null, "U1") with { Category = "HARDWARE_INSTALLATION" };
        var now = DateTime.UtcNow;
        // whole seconds: the same slot must come back with the same ticks
        var first = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(8);
        object At(DateTime s) => new { start = s.ToString("O"), end = s.AddHours(1).ToString("O"), hardwareType = "PRINTER" };
        var step = 0;
        async Task<List<string>> MoveAndRemindAsync(DateTime start)
        {
            step++;
            await x.Svc.ApplyWebhookAsync(Webhook($"m{step}", step == 1 ? "ticket.created" : "ticket.visit_changed",
                remote with { UpdatedAt = DateTime.UtcNow.AddSeconds(step) }, visit: At(start)));
            Assert.Equal(1, await MeetingReminderWorker.ProcessDueEventRemindersAsync(x.T.Db, gateway, default));
            return Inbox(x, u).Where(n => n.Type == "calendar.reminder").Select(n => n.Body).ToList();
        }

        Assert.DoesNotContain(NotificationCleanup.DeletedText, await MoveAndRemindAsync(first));

        var moved = await MoveAndRemindAsync(first.AddMinutes(3));
        Assert.Equal(2, moved.Count);
        Assert.Single(moved, NotificationCleanup.DeletedText);

        var back = await MoveAndRemindAsync(first);
        Assert.Equal(3, back.Count);
        Assert.Equal(2, back.Count(b => b == NotificationCleanup.DeletedText));
        Assert.Contains(Inbox(x, u), n => n.Type == "ticket.visit_changed" && n.Body != NotificationCleanup.DeletedText);
    }
}
