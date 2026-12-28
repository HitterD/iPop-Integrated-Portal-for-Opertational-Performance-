using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Tickets;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Notifier v5 (BIGIS 71): GET api/idesk/tickets/{id} (ticket facts for the Inbox reading pane) and
/// Approve / Reject from the popup (only approvals iPop can decide: News, with the News page's authorization).
public class NotifierTicketDetailAndApprovalTests
{
    private static TicketService Service(TestDb t, StubIdesk idesk) =>
        new(t.Db, idesk, new TicketModuleCache(), new NoopGateway(), new NoopRealtime(), NullLogger<TicketService>.Instance);

    private static IdeskTicket Ticket(Guid id, string requesterNik, string? assigneeNik, string? description = "Printer di lantai 2 tidak bisa mencetak") =>
        new(id.ToString("D"), "161226-ICT-0007", null, "IDESK", requesterNik, "Rina Wulandari", "IN_PROGRESS", "HIGH", "it-support", "Printer",
            "Printer Epson macet", "Agus Setiawan", DateTime.UtcNow.AddMinutes(40), DateTime.UtcNow.AddHours(-3), DateTime.UtcNow, null, null,
            "https://idesk.example/tickets/x", AssigneeNik: assigneeNik, Description: description);

    [Fact]
    public async Task Idesk_detail_gives_facts_description_and_latest_comment_to_the_assignee_only()
    {
        using var t = new TestDb();
        var agent = t.AddUser("00061058");
        var outsider = t.AddUser("00099999");
        var requester = t.AddUser("00000024");
        var dept = new Department { Id = Guid.NewGuid(), Code = "FIN", Name = "Finance" };
        t.Db.Departments.Add(dept);
        requester.DepartmentId = dept.Id;
        await t.Db.SaveChangesAsync();

        var id = Guid.NewGuid();
        var idesk = new StubIdesk { ReadsById = true };
        idesk.Tickets["161226-ICT-0007"] = new(IdeskOutcome.Ok, Ticket(id, requester.Nik, agent.Nik));
        idesk.Messages["161226-ICT-0007"] = new(IdeskOutcome.Ok, new IdeskMessages(null, [
            new IdeskMessage("m1", "Rina Wulandari", true, "Sudah dicoba restart", [], DateTime.UtcNow.AddMinutes(-30)),
            new IdeskMessage("m2", agent.Name, false, "Saya ke sana 10 menit lagi", [], DateTime.UtcNow.AddMinutes(-5)),
        ]));
        var svc = Service(t, idesk);

        var ok = await svc.GetIdeskDetailAsync(agent.Id, id);
        Assert.Equal(IdeskPreviewKind.Ok, ok.Kind);
        var d = ok.Detail!;
        Assert.Equal("In progress", d.Status);
        Assert.Equal("High", d.Priority);
        Assert.NotNull(d.SlaDue);
        Assert.Equal("Printer", d.Category);
        Assert.Equal("Finance", d.Unit);
        Assert.Equal("Rina Wulandari", d.ReporterName);
        Assert.Equal("Printer di lantai 2 tidak bisa mencetak", d.Description);
        Assert.Equal("Saya ke sana 10 menit lagi", d.LastComment!.Content);
        Assert.True(d.LastComment.Mine);

        // Anyone else (not requester, not assignee, never notified) gets NotFound: no facts leak.
        Assert.Equal(IdeskPreviewKind.NotFound, (await svc.GetIdeskDetailAsync(outsider.Id, id)).Kind);

        // The chat can't be read: facts still come, flagged.
        idesk.Messages["161226-ICT-0007"] = new(IdeskOutcome.Unreachable);
        var partial = await svc.GetIdeskDetailAsync(agent.Id, id);
        Assert.Equal(IdeskPreviewKind.Ok, partial.Kind);
        Assert.Null(partial.Detail!.LastComment);
        Assert.True(partial.Detail.CommentsUnavailable);
    }

    [Fact]
    public async Task Idesk_detail_for_my_own_ticket_comes_from_the_mirror_and_is_mine_only()
    {
        using var t = new TestDb();
        var me = t.AddUser("00011111");
        var other = t.AddUser("00022222");
        var row = new Ticket
        {
            Id = Guid.NewGuid(), UserId = me.Id, Provider = "idesk", Origin = "IPOP", Status = "TODO", Priority = "MEDIUM",
            Module = "it-support", ModuleName = "ICT Support", Category = "Email", Title = "Outlook tidak sinkron",
            Description = "Sejak pagi email tidak masuk", IdeskTicketId = Guid.NewGuid().ToString("D"),
            LastMessagePreview = "Sudah kami cek", LastMessageSender = "ICT", LastMessageAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow,
        };
        t.Db.Tickets.Add(row);
        await t.Db.SaveChangesAsync();
        var svc = Service(t, new StubIdesk());

        // By iPop id and by iDesk id. No ticket number yet: the last preview from the webhook stands in.
        foreach (var id in new[] { row.Id, Guid.Parse(row.IdeskTicketId) })
        {
            var r = await svc.GetIdeskDetailAsync(me.Id, id);
            Assert.Equal(IdeskPreviewKind.Ok, r.Kind);
            Assert.Equal("Todo", r.Detail!.Status);
            Assert.Equal("Email", r.Detail.Category);
            Assert.Equal("Sejak pagi email tidak masuk", r.Detail.Description);
            Assert.Equal("Sudah kami cek", r.Detail.LastComment!.Content);
            Assert.Equal(me.Name, r.Detail.ReporterName);
        }
        // Someone else's ticket id is not a shortcut into the mirror (the iDesk stub knows nothing → NotFound).
        Assert.Equal(IdeskPreviewKind.NotFound, (await svc.GetIdeskDetailAsync(other.Id, row.Id)).Kind);
    }

    private static Guid Approval(TestDb t, Guid userId, string eventType, string? targetUrl)
    {
        var client = t.Db.NotificationGatewayClients.FirstOrDefault() ?? t.AddNotificationClient("news-app", "hash");
        var reqId = Guid.NewGuid();
        t.Db.NotificationRequests.Add(new NotificationRequest
        {
            Id = reqId, ClientId = client.Id, IdempotencyKey = reqId.ToString(), Priority = "high", EventType = eventType,
            Title = "Approve this post", Body = "Waiting for you", TargetUrl = targetUrl, Status = NotificationStatus.Delivered,
            AcceptedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        t.Db.NotificationDeliveries.Add(new NotificationDelivery
        {
            Id = Guid.NewGuid(), RequestId = reqId, UserId = userId, Status = NotificationStatus.Delivered, Channel = "signalr",
            DeliveredAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        t.Db.SaveChanges();
        return reqId;
    }

    private static Guid PendingPost(TestDb t, Guid authorId)
    {
        var id = Guid.NewGuid();
        t.Db.NewsPosts.Add(new NewsPost { Id = id, Type = "news", Title = "Town hall", Body = "Friday", Status = "pending", AuthorId = authorId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task Only_a_pending_news_approval_for_a_news_manager_can_be_decided_from_the_popup()
    {
        using var t = new TestDb();
        var author = t.AddUser("00030000");
        var hr = t.AddHr("00040000");
        var plain = t.AddUser("00050000");
        var post = PendingPost(t, author.Id);
        var news = new NewsService(t.Verify());

        var mine = Approval(t, hr.Id, "approval.requested", $"/news/{post}");
        Assert.Equal(post, await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), news, hr.Id, mine, default));

        // Not a news manager (same rule as the News page): no buttons.
        var plainOne = Approval(t, plain.Id, "approval.requested", $"/news/{post}");
        Assert.Null(await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), new NewsService(t.Verify()), plain.Id, plainOne, default));
        // Someone else's notification id.
        Assert.Null(await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), news, hr.Id, plainOne, default));
        // An iDesk e-Form approval (or anything not /news/{id}) is decided in its own system.
        var eform = Approval(t, hr.Id, "approval.requested", $"/idesk/tickets/{Guid.NewGuid()}");
        Assert.Null(await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), news, hr.Id, eform, default));
        // Not an approval at all.
        var published = Approval(t, hr.Id, "news.published", $"/news/{post}");
        Assert.Null(await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), news, hr.Id, published, default));

        // Rejecting needs no typed reason from the popup; the post is rejected with the fixed one.
        var r = await new NewsService(t.Verify()).RejectAsync(hr.Id, post, NotifierApprovalEndpoints.RejectReason, default);
        Assert.True(r.Success);
        // Decided: no longer decidable.
        Assert.Null(await NotifierApprovalEndpoints.DecidableNewsAsync(t.Verify(), new NewsService(t.Verify()), hr.Id, mine, default));
    }

    private sealed class StubIdesk : IIdeskClient
    {
        public bool IsConfigured => true;
        public Dictionary<string, IdeskResult<IdeskTicket>> Tickets { get; } = [];
        public Dictionary<string, IdeskResult<IdeskMessages>> Messages { get; } = [];
        public Task<IdeskResult<IReadOnlyList<TicketModuleDto>>> GetModulesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdeskResult<IdeskTicket>> CreateTicketAsync(string jsonBody, CancellationToken ct = default) => throw new NotImplementedException();
        /// iDesk with item 809 (GET tickets/{id}); what today's iDesk answers is in TicketAgentPreviewContractTests.
        public bool ReadsById { get; set; }
        public Task<IdeskResult<IdeskTicket>> GetTicketAsync(string ticketNumber, CancellationToken ct = default) =>
            Task.FromResult(IdeskContract.Read(Tickets, ticketNumber, ReadsById));
        public Task<IdeskResult<IReadOnlyList<IdeskTicket>>> ListByNikAsync(string nik, string state, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdeskResult<IdeskMessages>> GetMessagesAsync(string ticketNumber, CancellationToken ct = default) =>
            Task.FromResult(Messages.TryGetValue(ticketNumber, out var r) ? r : new IdeskResult<IdeskMessages>(IdeskOutcome.NotFound));
        public Task<IdeskResult<bool>> ReplyAsync(string ticketRef, string nik, string content, Guid? clientRequestId = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdeskResult<IdeskTicket>> ConfirmResolutionAsync(string ideskTicketId, string nik, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IdeskResult<IReadOnlyList<IdeskBooking>>> ListZoomBookingsAsync(string nik, DateOnly from, DateOnly to, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoopRealtime : IRealtime
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopGateway : INotificationGatewayService
    {
        public Task<NotificationGatewayClientInfo?> AuthenticateClientAsync(string clientId, string secret, string? remoteIp, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationEnqueueResult> EnqueueAsync(Guid clientId, NotificationEnqueueRequest req, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> MarkReadAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> MarkAllReadAsync(Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> MarkAcknowledgedAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationDeliveryState?> RetryDeliveryAsync(Guid requestId, Guid userId, CancellationToken ct) => throw new NotImplementedException();
        public Task<NotificationEnqueueResult> PublishInternalAsync(string clientSlug, string eventType, string title, string message, NotificationTarget target, string priority = "normal", string? targetUrl = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<NotificationEnqueueResult> PublishInternalAsync(string clientSlug, string eventType, string title, string message, NotificationTarget target, string idempotencyKey, string priority = "normal", string? targetUrl = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<NotificationEnqueueResult> PublishInternalAsync(string clientSlug, string eventType, string title, string message, NotificationTarget target, Guid? actorUserId, string? idempotencyKey, string priority = "normal", string? targetUrl = null, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
