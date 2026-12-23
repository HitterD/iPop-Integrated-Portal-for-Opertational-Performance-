using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Meetings;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Installation tickets (item 543/544): no visit reminders once the ticket is resolved, and the page shows the
/// visit iDesk has rather than the slot first picked.
public partial class TicketTests
{
    [Theory]
    [InlineData(TicketStatus.Resolved)]
    [InlineData(TicketStatus.Closed)]
    public async Task A_resolved_or_closed_installation_is_not_reminded_until_it_is_reopened(string done)
    {
        var (x, gateway) = SetupWithInbox(); using var _ = x.T;
        x.T.AddUser("U1");
        var remote = Remote("IPOP-2026-901", "U1") with { Category = "HARDWARE_INSTALLATION" };
        var start = DateTime.UtcNow.AddMinutes(8);
        object visit = new { start = start.ToString("O"), end = start.AddHours(1).ToString("O"), hardwareType = "PRINTER" };
        await x.Svc.ApplyWebhookAsync(Webhook("d1", "ticket.created", remote, visit: visit));

        await x.Svc.ApplyWebhookAsync(Webhook("d2", "ticket.status_changed",
            remote with { Status = done, UpdatedAt = DateTime.UtcNow.AddSeconds(1) }, visit: visit));

        Assert.Equal(0, await MeetingReminderWorker.ProcessDueEventRemindersAsync(x.T.Db, gateway, default));
        Assert.Single(await x.T.Verify().CalendarEvents.ToListAsync());   // kept as history

        await x.Svc.ApplyWebhookAsync(Webhook("d3", "ticket.status_changed",
            remote with { Status = TicketStatus.InProgress, UpdatedAt = DateTime.UtcNow.AddSeconds(2) }, visit: visit));

        Assert.Equal(1, await MeetingReminderWorker.ProcessDueEventRemindersAsync(x.T.Db, gateway, default));
    }

    [Fact]
    public void The_ticket_page_calls_the_time_requested_and_shows_the_visit_over_the_picked_slot()
    {
        var start = new DateTime(2026, 10, 14, 7, 0, 0, DateTimeKind.Utc);
        var visit = new TicketVisitDto(start, start.AddHours(1));
        var at = TicketUi.Local(start).ToString("ddd d MMM, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

        TicketDetailDto Page(TicketVisitDto? seen, string? date, string? time) => new(Guid.NewGuid(), "N1", null, "IPOP",
            TicketStatus.Todo, "MEDIUM", "it-support", "IT", "HARDWARE_INSTALLATION", "x", null, null, null, null, "PC", date, time,
            null, null, start, start, null, null, null, null, [], [], seen);

        Assert.Equal(at, TicketUi.RequestedTime(Page(visit, "2026-10-13", "09:00")));
        Assert.Equal("Tue 13 Oct, 09:00", TicketUi.RequestedTime(Page(null, "2026-10-13", "09:00")));
        Assert.Null(TicketUi.RequestedTime(Page(null, null, null)));
    }

    /// The webhook of an older iDesk: no "visit" field at all.
    private static string WithoutVisitField(string webhook) => webhook.Replace(",\"visit\":null", "");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_picked_slot_is_used_only_when_iDesk_sends_no_visit_field(bool olderIdesk)
    {
        var x = Setup(); using var _ = x.T;
        var u = x.T.AddUser("U1");
        var day = DateOnly.FromDateTime(DateTime.Today.AddDays(1));
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
        await x.Svc.CreateAsync(u.Id, Req(category: "HARDWARE_INSTALLATION", hardwareType: "PC", date: day.ToString("yyyy-MM-dd"), time: "09:00"));
        var row = await x.T.Verify().Tickets.SingleAsync();
        var remote = Remote(row.ExternalRef, "U1", id: row.IdeskTicketId, number: row.TicketNumber) with
        { Category = "HARDWARE_INSTALLATION", UpdatedAt = DateTime.UtcNow.AddSeconds(1) };
        var hook = Webhook("n1", "ticket.status_changed", remote);
        Assert.Contains("\"visit\":null", hook);

        await x.Svc.ApplyWebhookAsync(olderIdesk ? WithoutVisitField(hook) : hook);

        var detail = await x.Svc.GetAsync(u.Id, row.Id);
        var events = await x.T.Verify().CalendarEvents.ToListAsync();
        if (olderIdesk)
        {
            Assert.NotNull(detail!.Visit);
            Assert.Equal("PC installation (requested time)", Assert.Single(events).Title);
        }
        else
        {
            Assert.Null(detail!.Visit);
            Assert.Null(detail.ScheduledDate);
            Assert.Empty(events);
        }
    }
}
