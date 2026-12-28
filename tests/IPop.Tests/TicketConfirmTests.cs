using System.Net;
using System.Text.Json;
using IPop.Application.Tickets;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Confirming a resolved ticket from iPop (BIGIS 417): who may, what iDesk is told, and every answer it can give.
public partial class TicketTests
{
    private static async Task<(Rig X, Guid Me, Guid Id, IdeskTicket Remote)> ResolvedTicket(string status = TicketStatus.Resolved)
    {
        var x = Setup();
        var u = x.T.AddUser("U1");
        var remote = Remote(null, "U1", status);
        await x.Svc.ApplyWebhookAsync(Webhook("c1", "ticket.created", remote));
        x.Rt.Sent.Clear();
        return (x, u.Id, (await x.T.Verify().Tickets.SingleAsync()).Id, remote);
    }

    private static IdeskTicket Closed(IdeskTicket t) => t with { Status = TicketStatus.Closed, ClosedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };

    [Fact]
    public async Task Confirming_closes_my_ticket_at_iDesk_with_my_own_NIK_and_empties_the_waiting_count()
    {
        var (x, me, id, remote) = await ResolvedTicket(); using var _ = x.T;
        x.Idesk.Confirm = _ => new(IdeskOutcome.Ok, Closed(remote));

        var r = await x.Svc.ConfirmAsync(me, id);

        Assert.Equal((TicketConfirmKind.Confirmed, TicketStatus.Closed), (r.Kind, r.Ticket!.Status));
        Assert.Equal([(remote.TicketId, "U1")], x.Idesk.Confirms);
        Assert.Equal(TicketStatus.Closed, (await x.T.Verify().Tickets.SingleAsync()).Status);
        Assert.Contains(("U1", TicketEvents.Changed), x.Rt.Sent);
        Assert.Contains(x.Rt.Sent, s => s.Evt == IPop.Application.Realtime.RealtimeEvents.BadgeChanged);
    }

    [Fact]
    public async Task Confirming_ends_my_Needs_action_and_the_technicians_without_waiting_for_the_webhook()
    {
        var x = SetupNeedy(); using var _ = x.T;
        await x.TechAsked("q1");
        await x.Hook("r1", "ticket.resolved", TicketStatus.Resolved, previous: TicketStatus.InProgress);
        Assert.True(await x.IWait());
        Assert.True(await x.TechWaits());
        x.Idesk.Confirm = _ => new(IdeskOutcome.Ok, Closed(x.Ticket));

        Assert.Equal(TicketConfirmKind.Confirmed, (await x.Svc.ConfirmAsync(x.Me.Id, await x.Mirror())).Kind);

        Assert.False(await x.IWait());
        Assert.False(await x.TechWaits());
    }

    [Fact]
    public async Task Someone_elses_ticket_is_not_found_and_iDesk_is_not_asked()
    {
        var (x, _, id, _) = await ResolvedTicket(); using var __ = x.T;
        var other = x.T.AddUser("U2");

        Assert.Equal(TicketConfirmKind.NotFound, (await x.Svc.ConfirmAsync(other.Id, id)).Kind);
        Assert.Empty(x.Idesk.Confirms);
    }

    [Theory]
    [InlineData(TicketStatus.InProgress)]
    [InlineData(TicketStatus.Closed)]
    [InlineData(TicketStatus.Cancelled)]
    public async Task Only_a_resolved_ticket_can_be_confirmed(string status)
    {
        var (x, me, id, _) = await ResolvedTicket(status); using var __ = x.T;

        Assert.Equal(TicketConfirmKind.NotResolved, (await x.Svc.ConfirmAsync(me, id)).Kind);
        Assert.Empty(x.Idesk.Confirms);
    }

    [Theory]
    [InlineData(IdeskOutcome.Forbidden, TicketConfirmKind.NotRequester)]
    [InlineData(IdeskOutcome.Conflict, TicketConfirmKind.StillRunning)]
    [InlineData(IdeskOutcome.NotRegistered, TicketConfirmKind.NotRegistered)]
    [InlineData(IdeskOutcome.NotConfigured, TicketConfirmKind.NotConfigured)]
    public async Task A_no_from_iDesk_leaves_the_ticket_waiting(IdeskOutcome answer, TicketConfirmKind kind)
    {
        var (x, me, id, _) = await ResolvedTicket(); using var __ = x.T;
        x.Idesk.Confirm = _ => new(answer);

        Assert.Equal(kind, (await x.Svc.ConfirmAsync(me, id)).Kind);
        Assert.Equal(TicketStatus.Resolved, (await x.T.Verify().Tickets.SingleAsync()).Status);
    }

    [Theory]
    // iDesk said no: its current status explains why, and the mirror takes it.
    [InlineData(IdeskOutcome.Rejected, TicketStatus.Closed, TicketConfirmKind.NotResolved)]
    [InlineData(IdeskOutcome.Rejected, TicketStatus.InProgress, TicketConfirmKind.NotResolved)]
    [InlineData(IdeskOutcome.Rejected, TicketStatus.Resolved, TicketConfirmKind.Rejected)]
    // The answer was lost: closed means the confirmation went through.
    [InlineData(IdeskOutcome.Unreachable, TicketStatus.Closed, TicketConfirmKind.Confirmed)]
    [InlineData(IdeskOutcome.Unreachable, TicketStatus.Resolved, TicketConfirmKind.Unreachable)]
    public async Task An_unclear_answer_is_settled_by_reading_the_ticket(IdeskOutcome answer, string now, TicketConfirmKind kind)
    {
        var (x, me, id, remote) = await ResolvedTicket(); using var __ = x.T;
        x.Idesk.Confirm = _ => new(answer);
        x.Idesk.ByNumber[remote.TicketNumber!] = new(IdeskOutcome.Ok, remote with { Status = now, UpdatedAt = DateTime.UtcNow });

        Assert.Equal(kind, (await x.Svc.ConfirmAsync(me, id)).Kind);
        Assert.Equal(now, (await x.T.Verify().Tickets.SingleAsync()).Status);
        Assert.Single(x.Idesk.Confirms);
    }

    [Fact]
    public async Task With_iDesk_down_the_ticket_keeps_waiting_and_a_removed_one_goes()
    {
        var (x, me, id, remote) = await ResolvedTicket(); using var __ = x.T;
        x.Idesk.ByNumber[remote.TicketNumber!] = new(IdeskOutcome.Unreachable);
        Assert.Equal(TicketConfirmKind.Unreachable, (await x.Svc.ConfirmAsync(me, id)).Kind);
        Assert.Equal(TicketStatus.Resolved, (await x.T.Verify().Tickets.SingleAsync()).Status);

        x.Idesk.Confirm = _ => new(IdeskOutcome.NotFound);
        x.Idesk.ByNumber.Clear();
        Assert.Equal(TicketConfirmKind.NotFound, (await x.Svc.ConfirmAsync(me, id)).Kind);
        Assert.NotNull((await x.T.Verify().Tickets.SingleAsync()).RemovedAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"ticketId\":\"t1\",\"status\":\"CLOSED\",\"title\":\"x\"}", IdeskOutcome.Ok)]
    [InlineData(HttpStatusCode.BadRequest, "{\"statusCode\":400,\"message\":\"no\"}", IdeskOutcome.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "{\"statusCode\":401}", IdeskOutcome.Unreachable)]
    [InlineData(HttpStatusCode.Forbidden, "{\"statusCode\":403,\"message\":\"no\"}", IdeskOutcome.Forbidden)]
    [InlineData(HttpStatusCode.Forbidden, "<html>blocked by the proxy</html>", IdeskOutcome.Unreachable)]
    [InlineData(HttpStatusCode.Conflict, "{\"statusCode\":409,\"message\":\"running\"}", IdeskOutcome.Conflict)]
    [InlineData(HttpStatusCode.Conflict, "<html>blocked by the proxy</html>", IdeskOutcome.Rejected)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "{\"statusCode\":422}", IdeskOutcome.NotRegistered)]
    [InlineData(HttpStatusCode.TooManyRequests, "", IdeskOutcome.Unreachable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", IdeskOutcome.Unreachable)]
    public async Task The_confirm_call_names_the_ticket_in_the_signed_body_and_is_sent_once(HttpStatusCode status, string answer, IdeskOutcome outcome)
    {
        const string ticket = "bb4ed960-03e1-4428-8f64-136f60340381";
        var (c, h) = Client(status, answer);

        Assert.Equal(outcome, (await c.ConfirmResolutionAsync(ticket, "00000024")).Outcome);

        var (req, body) = Assert.Single(h.Seen);
        Assert.Equal((HttpMethod.Post, $"https://idesk.test/api/v1/integrations/ipop/tickets/{ticket}/confirm-resolution"), (req.Method, req.RequestUri!.ToString()));
        using var sent = JsonDocument.Parse(body);
        Assert.Equal(("00000024", ticket), (sent.RootElement.GetProperty("nik").GetString(), sent.RootElement.GetProperty("ticketId").GetString()));
        Assert.Equal(IdeskSignature.Sign(Secret, req.Headers.GetValues("x-ipop-timestamp").Single(), body), req.Headers.GetValues("x-ipop-signature").Single());
    }
}
