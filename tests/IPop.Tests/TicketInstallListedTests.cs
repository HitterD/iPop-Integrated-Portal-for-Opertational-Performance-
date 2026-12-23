using System.Net;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Meetings;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// iDesk's per-person list leaves out installation tickets filed in iPop, so being absent from it proves nothing:
/// only iDesk answering "no such ticket" for that ticket removes it.
public partial class TicketTests
{
    /// An installation filed in iPop with its visit on the calendar and the reminder already sent.
    private static async Task<(Rig Rig, User User, IdeskTicket Remote)> ListedWithoutInstallAsync()
    {
        var (x, gateway) = SetupWithInbox();
        var u = x.T.AddUser("U1");
        var remote = Remote("IPOP-2026-900", "U1", number: "231226-INS-0900") with { Category = "HARDWARE_INSTALLATION" };
        await x.Svc.ApplyWebhookAsync(Webhook("i1", "ticket.created", remote, visit: VisitSoon(8)));
        Assert.Equal(1, await MeetingReminderWorker.ProcessDueEventRemindersAsync(x.T.Db, gateway, default));
        x.Idesk.ListResult = new(IdeskOutcome.Ok, []);
        return (x, u, remote);
    }

    private static async Task AssertVisitKeptAsync(Rig x, User u)
    {
        using var db = x.T.Verify();
        Assert.Null((await db.Tickets.SingleAsync()).RemovedAt);
        Assert.Single(await db.CalendarEvents.ToListAsync());
        Assert.DoesNotContain(Inbox(x, u), n => n.Body == NotificationCleanup.DeletedText);
    }

    [Fact]
    public async Task An_installation_missing_from_the_list_stays_when_iDesk_still_has_it()
    {
        var (x, u, remote) = await ListedWithoutInstallAsync(); using var _ = x.T;
        x.Idesk.ByNumber[remote.TicketNumber!] = new(IdeskOutcome.Ok,
            remote with { Visit = null, Status = TicketStatus.InProgress, UpdatedAt = DateTime.UtcNow.AddSeconds(1) });
        var kept = await x.T.Verify().CalendarEvents.SingleAsync();
        x.Idesk.ByNumber[remote.TicketNumber!] = new(IdeskOutcome.Ok, x.Idesk.ByNumber[remote.TicketNumber!].Value! with
        { Visit = new IdeskVisit(kept.StartAt, kept.EndAt, "PRINTER") });

        var list = await x.Svc.SyncAsync(u.Id, openOnly: false);

        Assert.Equal(TicketStatus.InProgress, Assert.Single(list.Tickets).Status);
        await AssertVisitKeptAsync(x, u);
    }

    [Fact]
    public async Task An_installation_whose_category_was_changed_in_iDesk_is_still_checked()
    {
        var (x, u, remote) = await ListedWithoutInstallAsync(); using var _ = x.T;
        var kept = await x.T.Verify().CalendarEvents.SingleAsync();
        var recategorised = remote with
        {
            Category = "NETWORK", UpdatedAt = DateTime.UtcNow.AddSeconds(1),
            Visit = new IdeskVisit(kept.StartAt, kept.EndAt, "PRINTER"),
        };
        x.Idesk.ByNumber[remote.TicketNumber!] = new(IdeskOutcome.Ok, recategorised);
        await x.Svc.RefreshAsync((await x.T.Verify().Tickets.SingleAsync()).Id);   // the mirror takes the new category

        var list = await x.Svc.SyncAsync(u.Id, openOnly: false);

        Assert.Single(list.Tickets);
        await AssertVisitKeptAsync(x, u);
    }

    [Fact]
    public async Task An_installation_iDesk_says_it_does_not_have_is_removed()
    {
        var (x, u, _) = await ListedWithoutInstallAsync(); using var __ = x.T;   // GET by number: NotFound

        var list = await x.Svc.SyncAsync(u.Id, openOnly: false);

        Assert.Empty(list.Tickets);
        using var db = x.T.Verify();
        Assert.NotNull((await db.Tickets.SingleAsync()).RemovedAt);
        Assert.Empty(await db.CalendarEvents.ToListAsync());
        Assert.Contains(Inbox(x, u), n => n.Type == "calendar.reminder" && n.Body == NotificationCleanup.DeletedText);
    }

    [Theory]
    [InlineData(IdeskOutcome.Unreachable)]
    [InlineData(IdeskOutcome.Rejected)]
    [InlineData(IdeskOutcome.NotConfigured)]
    public async Task An_error_from_iDesk_removes_nothing(IdeskOutcome outcome)
    {
        var (x, u, remote) = await ListedWithoutInstallAsync(); using var _ = x.T;
        x.Idesk.ByNumber[remote.TicketNumber!] = new(outcome);

        var list = await x.Svc.SyncAsync(u.Id, openOnly: false);

        Assert.Single(list.Tickets);
        await AssertVisitKeptAsync(x, u);
    }

    [Theory]
    [InlineData("404 page not found")]
    [InlineData("<html>Not Found</html>")]
    [InlineData("{\"message\":\"no route\"}")]
    [InlineData("")]
    public async Task A_404_that_is_not_iDesks_own_does_not_mean_the_ticket_is_gone(string body)
    {
        var (c, _) = Client(HttpStatusCode.NotFound, body);
        Assert.Equal(IdeskOutcome.Unreachable, (await c.GetTicketAsync("231226-INS-0900")).Outcome);
    }
}
