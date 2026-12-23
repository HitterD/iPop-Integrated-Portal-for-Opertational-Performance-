using IPop.Application.Notifications;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Needs action of tickets, with the real gateway: what ticket.message_created and ticket.resolved ask for ends by itself.
public partial class TicketTests
{
    private const string Requester = "00000024", Agent = "00061058";

    private sealed class QuietBroadcast : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoHasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    private sealed record Needy(TestDb T, FakeIdesk Idesk, TicketService Svc, User Me, User Tech, IdeskTicket Ticket)
    {
        public Task<TicketWebhookKind> Hook(string id, string evt, string status = TicketStatus.InProgress, object? message = null,
            string[]? recipients = null, string? previous = null) =>
            Svc.ApplyWebhookAsync(Webhook(id, evt, Ticket with { Status = status, UpdatedAt = DateTime.UtcNow }, previous, message, recipients: recipients));

        /// ICT writes to the requester (the assigned technician unless said otherwise); the requester writes to the technician.
        public Task Asked(string id, string sender = "Rizky Aditya") =>
            Hook(id, "ticket.message_created", message: MsgWith("Sudah dicek?", sender, false), recipients: [Requester]);
        public Task TechAsked(string id) => Hook(id, "ticket.message_created", message: MsgWith("Masih mati", "Budi", true), recipients: [Agent]);

        private async Task<int> Open(Guid user) => await T.Verify().NotificationDeliveries
            .CountAsync(d => d.UserId == user && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null);
        public async Task<bool> IWait() => await Open(Me.Id) > 0;
        public async Task<bool> TechWaits() => await Open(Tech.Id) > 0;
        public async Task<Guid> Mirror() => (await T.Verify().Tickets.SingleAsync()).Id;
    }

    private static Needy SetupNeedy()
    {
        var t = new TestDb();
        var idesk = new FakeIdesk();
        var rt = new RecordingRealtime();
        var gw = new NotificationGatewayService(t.Db, new NoHasher(), NullLogger<NotificationGatewayService>.Instance, new QuietBroadcast());
        var svc = new TicketService(t.Db, idesk, new TicketModuleCache(), gw, rt, NullLogger<TicketService>.Instance,
            needs: new NotificationNeeds(t.Db, NullLogger<NotificationNeeds>.Instance, rt));
        var ticket = Remote(null, Requester, TicketStatus.InProgress, number: "051026-SEC-0009", assignee: "Rizky Aditya")
            with { AssigneeNik = Agent };
        return new Needy(t, idesk, svc, t.AddUser(Requester), t.AddUser(Agent), ticket);
    }

    // ── Answering ────────────────────────────────────────────────────────

    [Fact]
    public async Task My_reply_from_ipop_or_the_toast_ends_my_wait_and_nobody_elses()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");
        await x.Asked("q2", "Dedi");   // a colleague of the technician asks me, so both of us still owe an answer
        Assert.True(await x.IWait());
        Assert.True(await x.TechWaits());

        x.Idesk.ReplyOutcome = IdeskOutcome.Rejected;
        await x.Svc.ReplyAsync(x.Me.Id, (await x.Mirror()).ToString(), "Sudah");
        Assert.True(await x.IWait());   // nothing reached iDesk

        x.Idesk.ReplyOutcome = IdeskOutcome.Ok;
        await x.Svc.ReplyAsync(x.Me.Id, (await x.Mirror()).ToString(), "Sudah");
        Assert.False(await x.IWait());
        Assert.True(await x.TechWaits());

        await x.Svc.ReplyAsync(x.Tech.Id, x.Ticket.TicketId, "Siap");
        Assert.False(await x.TechWaits());
    }

    [Fact]
    public async Task Reading_the_chat_keeps_waiting_for_my_reply()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");
        await x.Asked("q2", "Dedi");

        await x.Svc.GetMessagesAsync(x.Me.Id, await x.Mirror());
        await x.Svc.ApplyWebhookAsync(Webhook("r1", "ticket.read", x.Ticket, reader: Agent));

        Assert.True(await x.IWait());
        Assert.True(await x.TechWaits());
    }

    [Fact]
    public async Task My_reply_typed_in_idesk_ends_my_wait()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Asked("q1");

        // Somebody else on the requester side (a participant) is not me answering.
        await x.Hook("p1", "ticket.message_created", message: MsgWith("ikut", "Sari", true), recipients: [Agent]);
        Assert.True(await x.IWait());

        await x.Hook("a1", "ticket.message_created", message: MsgWith("Sudah", "Budi", true), recipients: [Agent]);
        Assert.False(await x.IWait());
        Assert.True(await x.TechWaits());
    }

    [Fact]
    public async Task The_technicians_reply_typed_in_idesk_ends_the_technicians_wait()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");

        await x.Asked("a1");

        Assert.False(await x.TechWaits());
        Assert.True(await x.IWait());   // the answer is the new question to me
    }

    [Fact]
    public async Task A_redelivered_answer_does_not_end_a_newer_question()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Asked("q1");
        await x.Hook("a1", "ticket.message_created", message: MsgWith("Sudah", "Budi", true), recipients: [Agent]);
        await x.Asked("q2");

        await x.Hook("a1", "ticket.message_created", message: MsgWith("Sudah", "Budi", true), recipients: [Agent]);

        Assert.True(await x.IWait());
    }

    [Fact]
    public async Task A_redelivered_technician_answer_is_ignored_also_when_the_requester_has_no_ipop_account()
    {
        var x = SetupNeedy(); using var _ = x.T;
        var theirs = x.Ticket with { RequesterNik = "99999999" };
        Task Asks(string id) => x.Svc.ApplyWebhookAsync(Webhook(id, "ticket.message_created", theirs, message: MsgWith("Halo", "Budi", true), recipients: [Agent]));
        Task Answers() => x.Svc.ApplyWebhookAsync(Webhook("a1", "ticket.message_created", theirs, message: MsgWith("Cek", "Rizky Aditya", false), recipients: ["99999999"]));

        await Asks("q1");
        await Answers();
        Assert.False(await x.TechWaits());
        await Asks("q2");
        await Answers();

        Assert.True(await x.TechWaits());
    }

    [Fact]
    public async Task A_ticket_handed_over_stops_waiting_for_the_previous_technician()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");
        await x.Asked("q2", "Dedi");
        var next = x.Ticket with { AssigneeName = "Dedi", AssigneeNik = "00070000", UpdatedAt = DateTime.UtcNow };

        await x.Svc.ApplyWebhookAsync(Webhook("h1", "ticket.assigned", next, previousAssigneeNik: Agent));

        Assert.False(await x.TechWaits());
        Assert.True(await x.IWait());   // the question to me is still unanswered
    }

    // ── Resolved, waiting for confirmation ───────────────────────────────

    [Theory]
    [InlineData("ticket.closed", TicketStatus.Closed)]           // confirmed, or closed by ICT or by itself
    [InlineData("ticket.status_changed", TicketStatus.Todo)]     // reopened
    [InlineData("ticket.status_changed", TicketStatus.InProgress)]
    [InlineData("ticket.status_changed", TicketStatus.Cancelled)]
    public async Task A_resolved_ticket_waits_until_it_is_confirmed_reopened_or_closed(string evt, string status)
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Hook("s1", "ticket.resolved", TicketStatus.Resolved, previous: TicketStatus.InProgress);
        Assert.True(await x.IWait());

        await x.Hook("s2", evt, status, previous: TicketStatus.Resolved);

        Assert.False(await x.IWait());
    }

    [Fact]
    public async Task Replying_to_a_resolved_ticket_does_not_confirm_it()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Hook("s1", "ticket.resolved", TicketStatus.Resolved, previous: TicketStatus.InProgress);

        await x.Svc.ReplyAsync(x.Me.Id, (await x.Mirror()).ToString(), "Saya cek dulu");
        await x.Hook("a1", "ticket.message_created", TicketStatus.Resolved, MsgWith("Saya cek dulu", "Budi", true), [Agent]);

        Assert.True(await x.IWait());
    }

    [Theory]
    [InlineData("ticket.closed", TicketStatus.Closed)]
    [InlineData("ticket.status_changed", TicketStatus.Cancelled)]
    public async Task A_closed_ticket_stops_waiting_for_the_technician_too(string evt, string status)
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");

        await x.Hook("c1", evt, status, previous: TicketStatus.InProgress);

        Assert.False(await x.TechWaits());
    }

    [Fact]
    public async Task A_closed_ticket_of_a_requester_without_ipop_stops_waiting_for_the_technician()
    {
        var x = SetupNeedy(); using var _ = x.T;
        var theirs = x.Ticket with { RequesterNik = "99999999" };
        await x.Svc.ApplyWebhookAsync(Webhook("q1", "ticket.message_created", theirs, message: MsgWith("Halo", "Budi", true), recipients: [Agent]));
        Assert.True(await x.TechWaits());

        await x.Svc.ApplyWebhookAsync(Webhook("c1", "ticket.closed", theirs with { Status = TicketStatus.Closed }, TicketStatus.InProgress));

        Assert.False(await x.TechWaits());
    }

    // ── Reconcile and sync (a webhook that never came) ───────────────────

    private static async Task Reread(Needy x, string status)
    {
        x.Idesk.ByNumber[x.Ticket.TicketNumber!] = new(IdeskOutcome.Ok, x.Ticket with { Status = status, UpdatedAt = DateTime.UtcNow });
        await x.T.Db.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.RefreshedAt, (DateTime?)null));
        x.T.Db.ChangeTracker.Clear();
        await x.Svc.ReconcileAsync();
    }

    [Fact]
    public async Task Reconcile_makes_a_missed_resolve_wait_and_ends_it_after_a_missed_close_without_notifying()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Hook("g1", "ticket.assigned");
        var sent = await x.T.Verify().NotificationRequests.CountAsync();
        Assert.False(await x.IWait());

        await Reread(x, TicketStatus.Resolved);
        Assert.True(await x.IWait());

        await Reread(x, TicketStatus.Closed);
        Assert.False(await x.IWait());
        Assert.Equal(sent, await x.T.Verify().NotificationRequests.CountAsync());
    }

    [Fact]
    public async Task Sync_ends_the_wait_of_a_ticket_reopened_or_removed_in_idesk()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Hook("s1", "ticket.resolved", TicketStatus.Resolved, previous: TicketStatus.InProgress);
        x.Idesk.ListResult = new(IdeskOutcome.Ok, [x.Ticket with { UpdatedAt = DateTime.UtcNow }]);
        await x.Svc.SyncAsync(x.Me.Id, false);
        Assert.False(await x.IWait());

        await x.Asked("q1");
        x.Idesk.ListResult = new(IdeskOutcome.Ok, []);
        await x.Svc.SyncAsync(x.Me.Id, false);
        Assert.False(await x.IWait());
    }

    [Fact]
    public async Task Reconcile_ends_waits_left_on_tickets_that_are_already_closed()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.Hook("s1", "ticket.resolved", TicketStatus.Resolved, previous: TicketStatus.InProgress);
        // Closed before this server ended Needs action by itself.
        await x.T.Db.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TicketStatus.Closed));

        await x.Svc.ReconcileAsync();

        Assert.False(await x.IWait());
    }
}
