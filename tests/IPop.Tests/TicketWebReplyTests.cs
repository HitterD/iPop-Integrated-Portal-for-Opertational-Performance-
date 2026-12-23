using System.Net;
using IPop.Application.Tickets;
using IPop.Infrastructure.Tickets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Server side of replying from the web: closed and cancelled tickets, category helper text, and no automatic resend.
public partial class TicketTests
{
    [Theory]
    [InlineData(TicketStatus.Closed, "This ticket is closed.")]
    [InlineData(TicketStatus.Cancelled, "This ticket was cancelled.")]
    public async Task A_finished_ticket_takes_no_reply(string status, string message)
    {
        var x = Setup(); using var _ = x.T;
        var u = x.T.AddUser("U1");
        var agent = x.T.AddUser("A1");
        var remote = Remote(null, "U1", status);
        await x.Svc.ApplyWebhookAsync(Webhook("f1", "ticket.created", remote));
        var mine = (await x.T.Verify().Tickets.SingleAsync()).Id;

        var own = await x.Svc.ReplyAsync(u.Id, mine.ToString(), "Masih rusak");
        var asAgent = await x.Svc.ReplyAsync(agent.Id, remote.TicketId, "Cek");

        Assert.Equal((TicketReplyKind.Rejected, message), (own.Kind, own.Message));
        Assert.Equal((TicketReplyKind.Rejected, message), (asAgent.Kind, asAgent.Message));
        Assert.Empty(x.Idesk.Replies);
    }

    [Theory]
    [InlineData("\"categoryDescriptions\":{\"HARDWARE_INSTALLATION\":\"Set up a new device.\",\"X\":5},", "Set up a new device.")]
    [InlineData("", null)]
    public async Task Modules_carry_the_category_helper_text_idesk_sends(string field, string? expected)
    {
        var (c, _) = Client(HttpStatusCode.OK,
            "[{\"slug\":\"it-support\",\"name\":\"IT\"," + field + "\"categories\":[\"HARDWARE_INSTALLATION\"],\"priorities\":[\"LOW\"]}]");

        var module = Assert.Single((await c.GetModulesAsync()).Value!);

        Assert.Equal(expected, module.CategoryDescriptions?.GetValueOrDefault("HARDWARE_INSTALLATION"));
        Assert.False(module.CategoryDescriptions?.ContainsKey("X") ?? false);
    }

    private sealed class DroppingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new HttpRequestException("The response ended prematurely.");
        }
    }

    [Fact]
    public async Task A_reply_whose_answer_was_lost_is_not_sent_again_by_itself()
    {
        // iPop sends iDesk no idempotency key, so a second POST could post the message twice.
        var handler = new DroppingHandler();
        var options = new IdeskOptions { BaseUrl = "https://idesk.test/api/", ClientId = "ipop", ClientSecret = Secret };
        var client = new HttpIdeskClient(new HttpClient(handler), options, NullLogger<HttpIdeskClient>.Instance);

        var r = await client.ReplyAsync("041026-INS-0001", "U1", "halo");

        Assert.Equal((IdeskOutcome.Unreachable, 1), (r.Outcome, handler.Calls));
    }
}
