using System.Net;
using System.Text;
using System.Text.Json;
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

    private static HttpIdeskClient ReplyClient(HttpMessageHandler handler) => new(new HttpClient(handler),
        new IdeskOptions { BaseUrl = "https://idesk.test/api/", ClientId = "ipop", ClientSecret = Secret }, NullLogger<HttpIdeskClient>.Instance);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reply_whose_answer_was_lost_is_not_sent_again_by_itself(bool keyed)
    {
        // An older Notifier sends no key, and an older iDesk ignores none: a second POST could post the message twice.
        var handler = new DroppingHandler();

        var r = await ReplyClient(handler).ReplyAsync("041026-INS-0001", "U1", "halo", keyed ? Guid.NewGuid() : null);

        Assert.Equal((IdeskOutcome.Unreachable, 1), (r.Outcome, handler.Calls));
    }

    /// iDesk as a reply sees it. Current: one message per ticket, person and clientRequestId (iDesk PR #226).
    /// Before that: the unknown field is refused by its ValidationPipe.
    private sealed class FakeIdeskChat : HttpMessageHandler
    {
        public string? UnknownKey;       // set = an iDesk without the field; its 400 body
        public string? Refusal;          // a 400 for something else
        public bool LoseNextAnswer;
        public List<string> Bodies { get; } = [];
        public List<string> Chat { get; } = [];
        private readonly HashSet<string> keys = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Bodies.Add(body);
            using var doc = JsonDocument.Parse(body);
            var keyed = doc.RootElement.TryGetProperty("clientRequestId", out var key);
            if (keyed && UnknownKey is not null) return Answer(400, UnknownKey);
            if (Refusal is not null) return Answer(400, Refusal);
            if (!keyed || keys.Add($"{request.RequestUri!.AbsolutePath}|{key.GetString()}")) Chat.Add(doc.RootElement.GetProperty("content").GetString()!);
            if (LoseNextAnswer) { LoseNextAnswer = false; throw new HttpRequestException("The response ended prematurely."); }
            return Answer(201, "{\"id\":\"m1\"}");
        }

        private static HttpResponseMessage Answer(int status, string body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private const string Unknown = "property clientRequestId should not exist";
    private const string ClosedRefusal = "{\"statusCode\":400,\"message\":\"This ticket is closed. Create a new ticket if the problem comes back.\",\"error\":\"Bad Request\"}";

    private const string AsSent = "{\"statusCode\":400,\"error\":\"Validation Error\",\"message\":\"Validation failed for property: " + Unknown + "\",\"errors\":{\"property\":[\"" + Unknown + "\"]}}";

    /// iDesk's ValidationExceptionFilter, then the same refusal with a second invalid field (the summary hides it),
    /// then Nest's own shape.
    public static TheoryData<string> OldIdeskRefusals => new()
    {
        AsSent,
        "{\"statusCode\":400,\"error\":\"Validation Error\",\"message\":\"Validation failed for 2 fields\",\"errors\":{\"property\":[\"" + Unknown + "\"],\"content\":[\"content must be a string\"]}}",
        "{\"statusCode\":400,\"message\":[\"" + Unknown + "\"],\"error\":\"Bad Request\"}",
    };

    [Fact]
    public async Task A_retried_reply_carries_the_same_key_so_idesk_keeps_one_message()
    {
        var idesk = new FakeIdeskChat { LoseNextAnswer = true };
        var client = ReplyClient(idesk);
        var key = Guid.NewGuid();

        var lost = await client.ReplyAsync("041026-INS-0001", "U1", "halo", key);
        var again = await client.ReplyAsync("041026-INS-0001", "U1", "halo", key);

        Assert.Equal((IdeskOutcome.Unreachable, IdeskOutcome.Ok), (lost.Outcome, again.Outcome));
        Assert.Equal(["halo"], idesk.Chat);
        Assert.All(idesk.Bodies, b => Assert.Contains($"\"clientRequestId\":\"{key:D}\"", b));

        await client.ReplyAsync("041026-INS-0001", "U1", "halo lagi", Guid.NewGuid());
        Assert.Equal(["halo", "halo lagi"], idesk.Chat);
    }

    [Fact]
    public async Task A_reply_without_a_key_sends_no_such_field()
    {
        var idesk = new FakeIdeskChat();

        var r = await ReplyClient(idesk).ReplyAsync("041026-INS-0001", "U1", "halo");

        Assert.True(r.Ok);
        Assert.DoesNotContain("clientRequestId", Assert.Single(idesk.Bodies));
    }

    [Theory]
    [MemberData(nameof(OldIdeskRefusals))]
    public async Task An_idesk_that_does_not_know_the_key_gets_the_reply_once_more_without_it(string refusal)
    {
        var idesk = new FakeIdeskChat { UnknownKey = refusal };

        var r = await ReplyClient(idesk).ReplyAsync("041026-INS-0001", "U1", "halo", Guid.NewGuid());

        Assert.Equal(IdeskOutcome.Ok, r.Outcome);
        Assert.Equal(["halo"], idesk.Chat);
        Assert.Equal(2, idesk.Bodies.Count);
        Assert.DoesNotContain("clientRequestId", idesk.Bodies[1]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]   // the resend without the key is refused for its own reason: passed on, not sent a third time
    public async Task Any_other_400_is_passed_on(bool oldIdesk, int calls)
    {
        var idesk = new FakeIdeskChat { Refusal = ClosedRefusal, UnknownKey = oldIdesk ? AsSent : null };

        var r = await ReplyClient(idesk).ReplyAsync("041026-INS-0001", "U1", "halo", Guid.NewGuid());

        Assert.Equal((IdeskOutcome.Rejected, "This ticket is closed. Create a new ticket if the problem comes back."), (r.Outcome, r.Message));
        Assert.Equal((calls, 0), (idesk.Bodies.Count, idesk.Chat.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_reply_key_goes_from_the_ticket_service_to_idesk(bool keyed)
    {
        var x = Setup(); using var _ = x.T;
        var u = x.T.AddUser("U1");
        var remote = Remote(null, "U1", TicketStatus.InProgress);
        await x.Svc.ApplyWebhookAsync(Webhook("k1", "ticket.created", remote));
        var mine = (await x.T.Verify().Tickets.SingleAsync()).Id;
        var key = keyed ? Guid.NewGuid() : (Guid?)null;

        await x.Svc.ReplyAsync(u.Id, mine.ToString(), "halo", key);
        await x.Svc.ReplyAsync(u.Id, mine.ToString(), "halo", Guid.Empty);   // not a key: iDesk would merge every message that sent it

        Assert.Equal([key, null], x.Idesk.ReplyKeys);
    }
}
