using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Calls;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Tags, target key and Needs action on every notification (contract N1): stored and sent, without changing what pops up.
public sealed class NotificationFocusTests
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Recorder : INotificationRealtimeBroadcaster
    {
        public List<NotificationDeliveryState> Sent { get; } = [];
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) { Sent.AddRange(deliveries); return Task.CompletedTask; }
    }

    private sealed class Realtime(bool fails = false) : IRealtime
    {
        public List<string> Niks { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        {
            if (fails) throw new InvalidOperationException("hub down");
            if (evt == RealtimeEvents.NotificationsChanged) Niks.AddRange(niks);
            return Task.CompletedTask;
        }
    }

    private static NotificationGatewayService Gateway(TestDb t, Recorder? to = null) =>
        new(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, to ?? new Recorder());

    private static NotificationNeeds Needs(TestDb t, IRealtime? realtime = null) => new(t.Verify(), NullLogger<NotificationNeeds>.Instance, realtime);

    /// Online, so the notification is also broadcast.
    private static User Online(TestDb t, string nik)
    {
        var u = t.AddUser(nik);
        u.PresenceLastSeenAt = DateTime.UtcNow;
        t.Db.SaveChanges();
        return u;
    }

    private const string Id = "3f2504e0-4f89-41d3-9a0c-0305e82c3301", Other = "11111111-2222-3333-4444-555555555555";

    [Theory]
    [InlineData("/tickets/" + Id, "ticket:" + Id)]
    [InlineData("/tickets/" + Id + "#messages", "ticket:" + Id)]
    [InlineData("/idesk/tickets/" + Id + "#update", "idesk:" + Id)]
    [InlineData("/idesk/tickets/T-1042", "idesk:T-1042")]
    [InlineData("/projects/" + Other + "?task=" + Id, "task:" + Id)]
    [InlineData("/projects/" + Other, "project:" + Other)]
    [InlineData("/hub/" + Id + "?p=" + Other, "hub:" + Id)]
    [InlineData("/chat/" + Id + "?jump=" + Other, "chat:" + Id)]
    [InlineData("/mail?mailId=" + Id, "mail:" + Id)]
    [InlineData("/news/" + Id, "news:" + Id)]
    [InlineData("/news?post=" + Id, "news:" + Id)]
    [InlineData("/notes/" + Id + "?c=1", "note:" + Id)]
    [InlineData("/calls?tab=scheduled&meeting=" + Id, "meeting:" + Id)]
    [InlineData("/calendar?event=" + Id + "&date=2026-12-23", "event:" + Id)]
    [InlineData("/calls?tab=recents", null)]
    [InlineData("/calls?tab=rooms&join=meeting-1", null)]
    [InlineData("/calendar?date=2026-12-23", null)]
    [InlineData("/idesk/tickets/a%20b", null)]
    [InlineData("/idesk/tickets", null)]
    [InlineData("/chat", null)]
    [InlineData("/chat/not-an-id", null)]
    [InlineData("/hub", null)]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("https://elsewhere.example/tickets/" + Id, null)]
    public void TargetKey_ComesFromTheLink(string? url, string? key) => Assert.Equal(key, NotificationTargetKey.Of(url));

    [Fact]
    public void TargetKey_IsTheSameHoweverTheIdIsWritten_AndAlwaysFits()
    {
        Assert.Equal("ticket:" + Id, NotificationTargetKey.Of("/tickets/" + Id.ToUpperInvariant()));
        Assert.Equal("ticket:" + Id, NotificationTargetKey.For("ticket", Guid.Parse(Id)));
        Assert.Null(NotificationTargetKey.Of("/idesk/tickets/" + new string('9', 59)));
        Assert.Equal(64, NotificationTargetKey.Of("/idesk/tickets/" + new string('9', 58))!.Length);
    }

    [Theory]
    [InlineData("chat.emergency", "urgent")]
    [InlineData("memo.mandatory", "sign")]
    [InlineData("memo.reminder", "sign")]
    [InlineData("approval.requested", "sign")]
    [InlineData("news.published", "info")]
    [InlineData("memo.published", "info")]
    [InlineData("system.ops", "info")]
    [InlineData("files.transfer", "info")]
    [InlineData("mail.new", null)]
    [InlineData("chat.mention", null)]
    [InlineData("newsletter", null)]
    [InlineData(null, null)]
    public void Level_OfOtherModules(string? evt, string? level) => Assert.Equal(level, NotificationRules.LevelOf(evt));

    [Theory]
    [InlineData("chat.mention", null, "reply", 7)]
    [InlineData("hub.mention", null, "reply", 7)]
    [InlineData("note.mention", null, "reply", 7)]
    [InlineData("project.task_mention", null, "reply", 7)]
    [InlineData("hub.ask", null, "reply", null)]
    [InlineData("ticket.message_created", null, "reply", null)]
    [InlineData("ticket.resolved", "/tickets/" + Id, "reply", null)]
    [InlineData("ticket.resolved", "/idesk/tickets/" + Id + "#update", null, null)]
    [InlineData("meeting.invited", null, "rsvp", null)]
    [InlineData("memo.mandatory", null, "ack", null)]
    [InlineData("memo.reminder", null, "ack", null)]
    [InlineData("project.task_due_reminder", null, "task", null)]
    [InlineData("project.task_due_tomorrow", null, "task", null)]
    [InlineData("project.task_due_today", null, "task", null)]
    [InlineData("call.missed", null, "call", 2)]
    [InlineData("chat.message", null, null, null)]
    [InlineData("mail.new", null, null, null)]
    [InlineData("project.task_assigned", null, null, null)]
    [InlineData("meeting.reminder", null, null, null)]
    [InlineData("hub.remind", null, null, null)]
    public void Needs_OfEachEvent(string evt, string? url, string? needs, int? days)
    {
        var now = new DateTime(2026, 12, 23, 3, 0, 0, DateTimeKind.Utc);
        Assert.Equal((needs, days is { } d ? now.AddDays(d) : (DateTime?)null), NotificationRules.NeedsOf(evt, url, now));
    }

    [Theory]
    [InlineData(new NotificationTag[0], 0, null)]
    [InlineData(new[] { NotificationTag.Urgent }, 1, "urgent")]
    [InlineData(new[] { NotificationTag.Sign }, 2, "sign")]
    [InlineData(new[] { NotificationTag.Kpi }, 4, "kpi")]
    [InlineData(new[] { NotificationTag.Info }, 8, "info")]
    [InlineData(new[] { NotificationTag.Info, NotificationTag.Kpi, NotificationTag.Kpi }, 12, "kpi")]
    [InlineData(new[] { NotificationTag.Info, NotificationTag.Sign, NotificationTag.Urgent }, 11, "urgent")]
    [InlineData(new[] { (NotificationTag)9 }, 0, null)]
    public void Tags_AreStoredAsBits_AndTheStrongestIsTheLevel(NotificationTag[] tags, int mask, string? level)
    {
        Assert.Equal(mask, NotificationTags.MaskOf(tags));
        Assert.Equal(level, NotificationTags.LevelOf(NotificationTags.MaskOf(tags)));
    }

    [Fact]
    public async Task TaggedMail_IsStoredSentAndListed_AndNeverHigh()
    {
        using var t = new TestDb();
        var me = Online(t, "1"); var sender = t.AddUser("2");
        var to = new Recorder();
        var mail = Guid.NewGuid();
        var res = await Gateway(t, to).PublishInternalAsync("mail", "mail.new", "GO SONNY", "PR-1", new NotificationTarget(UserIds: [me.Id]),
            new NotificationMeta([NotificationTag.Kpi, NotificationTag.Urgent]), sender.Id, $"new-{mail:N}", "high", $"/mail?mailId={mail}");
        Assert.True(res.Success);

        var row = await t.Verify().NotificationDeliveries.Include(d => d.Request).SingleAsync();
        Assert.Equal((5, "urgent", $"mail:{mail:D}", "urgent"), ((int)row.Request.TagMask, row.Level, row.TargetKey, row.Needs));
        Assert.Equal(($"mail-new-{mail:N}", "high", "mail.new", sender.Id), (row.Request.IdempotencyKey, row.Request.Priority, row.Request.EventType, row.Request.ActorUserId));

        var sent = Assert.Single(to.Sent);
        Assert.Equal(["urgent", "kpi"], sent.Tags!);
        Assert.Equal(("urgent", $"mail:{mail:D}", "urgent", "normal"), (sent.Level, sent.TargetKey, sent.Needs, sent.Priority));
        Assert.Equal("long", sent.Sound); Assert.Null(sent.QuietReason); Assert.False(sent.HideContent);

        var item = Assert.Single((await NotificationGatewayEndpoints.ListInboxCore(t.Verify(), me.Id, null, null, 1, 50, default)).Items);
        Assert.Equal(["urgent", "kpi"], item.Tags!);
        Assert.Equal(("urgent", $"mail:{mail:D}", "urgent", "normal"), (item.Level, item.TargetKey, item.Needs, item.Priority));
    }

    [Fact]
    public async Task Sign_WaitsForDone_EvenWhenTheMailIsAlsoUrgentOrAnInvitation()
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        await Gateway(t).PublishInternalAsync("mail", "mail.new", "A", "b", new NotificationTarget(UserId: me.Id),
            new NotificationMeta([NotificationTag.Sign, NotificationTag.Urgent], Needs: NotificationNeed.Rsvp), targetUrl: $"/mail?mailId={Guid.NewGuid()}");
        var row = await t.Verify().NotificationDeliveries.SingleAsync();
        Assert.Equal(("urgent", "sign"), (row.Level, row.Needs));
    }

    [Fact]
    public async Task Meta_NamesTheThing_WhenTheLinkDoesNot_AndBadValuesFallBack()
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        var gateway = Gateway(t);
        async Task<NotificationDelivery> Publish(NotificationMeta meta)
        {
            var r = await gateway.PublishInternalAsync("meetings", "meeting.reminder", "R", "b", new NotificationTarget(UserId: me.Id), meta, targetUrl: $"/calendar?event={Id}");
            return await t.Verify().NotificationDeliveries.SingleAsync(d => d.RequestId == r.RequestId);
        }
        Assert.Equal("meeting:" + Other, (await Publish(new(TargetKey: "meeting:" + Other))).TargetKey);
        Assert.Equal("event:" + Id, (await Publish(new(TargetKey: new string('x', 65)))).TargetKey);
        Assert.Null((await Publish(new(Needs: "something-else-entirely"))).Needs);
    }

    [Fact]
    public async Task Invitation_StopsWaitingWhenTheMeetingEnds()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); var host = t.AddUser("2");
        var end = new DateTime(2027, 1, 4, 3, 0, 0, DateTimeKind.Utc);
        var m = new Meeting { Id = Guid.NewGuid(), OrganizerId = host.Id, Title = "Plan", StartAt = end.AddHours(-1), EndAt = end, CreatedAt = DateTime.UtcNow };
        t.Db.Meetings.Add(m); t.Db.SaveChanges();
        await Gateway(t).PublishInternalAsync("meetings", "meeting.invited", "Meeting invite: Plan", "b", new NotificationTarget(UserIds: [me.Id]), targetUrl: $"/calls?tab=scheduled&meeting={m.Id}");
        var row = await t.Verify().NotificationDeliveries.SingleAsync();
        Assert.Equal(("rsvp", end, $"meeting:{m.Id:D}"), (row.Needs, row.NeedsUntil!.Value, row.TargetKey));
    }

    [Fact]
    public async Task CalendarInvitation_StopsWaitingWhenTheEventEnds_AndADelegatesCopyWaitsForNothing()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); var host = t.AddUser("2"); var helper = t.AddUser("3");
        var end = new DateTime(2027, 1, 4, 3, 0, 0, DateTimeKind.Utc);
        var ev = new CalendarEvent { Id = Guid.NewGuid(), OwnerId = host.Id, Title = "Plan", StartAt = end.AddHours(-1), EndAt = end };
        t.Db.CalendarEvents.Add(ev); t.Db.SaveChanges();
        await Gateway(t).PublishInternalAsync("meetings", "meeting.invited", "T", "b", new NotificationTarget(UserIds: [me.Id]), targetUrl: $"/calendar?event={ev.Id}&date=2027-01-04");
        await Gateway(t).PublishInternalAsync("meetings", "meeting.invited", "T", "b", new NotificationTarget(UserIds: [helper.Id]), targetUrl: "/calendar");
        var mine = await t.Verify().NotificationDeliveries.SingleAsync(d => d.UserId == me.Id);
        Assert.Equal(("rsvp", end, $"event:{ev.Id:D}"), (mine.Needs, mine.NeedsUntil!.Value, mine.TargetKey));
        var copy = await t.Verify().NotificationDeliveries.SingleAsync(d => d.UserId == helper.Id);
        Assert.Equal((null, null, null), (copy.Needs, copy.NeedsUntil, copy.TargetKey));
    }

    [Fact]
    public async Task OutsideClient_CannotSendTagsOrNeeds()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); t.SignIn(me.Id);
        var erp = t.AddNotificationClient("erp", "x");
        // Exactly what the endpoint does with the body: bind it to NotificationEnqueueRequest.
        var req = JsonSerializer.Deserialize<NotificationEnqueueRequest>("""
            {"idempotencyKey":"k","priority":"normal","eventType":"payroll.ready","title":"T","body":"B","targetUrl":"/dashboard","target":{"all":true},
             "meta":{"tags":["Urgent"],"needs":"sign"},"tags":["urgent"],"tagMask":1,"level":"urgent","needs":"sign","targetKey":"chat:x"}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True((await Gateway(t).EnqueueAsync(erp.Id, req, default)).Success);
        var row = await t.Verify().NotificationDeliveries.Include(d => d.Request).SingleAsync(d => d.UserId == me.Id);
        Assert.Equal((0, null, null, null), ((int)row.Request.TagMask, row.Level, row.Needs, row.TargetKey));
    }

    [Fact]
    public async Task ChatWriters_FillTheSameFacts()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); var sender = t.AddUser("2");
        var room = t.AddRoom("group", "Plant");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, sender.Id);
        var to = new Recorder();
        var bridge = new NotificationGateway(NullLogger<NotificationGateway>.Instance, t.Verify(), to);
        await bridge.SendMentionNotificationAsync(me.Id, "S", "Plant", "hi", true, default, Guid.NewGuid(), room.Id, sender.Id);
        await bridge.SendEmergencyNotificationAsync([me.Id], "S", "Plant", "fire", default, room.Id, sender.Id, Guid.NewGuid());
        t.AddMessage(room.Id, sender.Id);
        await ChatHistoryNotifications.UpsertAsync(t.Verify(), room.Id, sender.Id, "Plant", "S: hi", [me.Id], DateTime.UtcNow, default);

        var rows = await t.Verify().NotificationDeliveries.Include(d => d.Request).ToDictionaryAsync(d => d.Request.EventType);
        Assert.All(rows.Values, r => Assert.Equal($"chat:{room.Id:D}", r.TargetKey));
        Assert.Equal((null, "reply"), (rows["chat.mention"].Level, rows["chat.mention"].Needs));
        Assert.NotNull(rows["chat.mention"].NeedsUntil);
        Assert.Equal(("urgent", null), (rows["chat.emergency"].Level, rows["chat.emergency"].Needs));
        Assert.Equal((null, null), (rows["chat.message"].Level, rows["chat.message"].Needs));
        Assert.Equal([("reply", (string?)null), (null, "urgent")], to.Sent.Select(s => (s.Needs, s.Level)));
        Assert.All(to.Sent, s => Assert.Equal($"chat:{room.Id:D}", s.TargetKey));
    }

    [Fact]
    public async Task ChatHistoryRow_FromBeforeGrouping_GetsItsKeyWithTheNextMessage()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); var sender = t.AddUser("2");
        var room = t.AddRoom();
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, sender.Id);
        t.AddMessage(room.Id, sender.Id);
        Task Next() => ChatHistoryNotifications.UpsertAsync(t.Verify(), room.Id, sender.Id, "S", "hi", [me.Id], DateTime.UtcNow, default);
        await Next();
        await t.Verify().NotificationDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.TargetKey, (string?)null));
        await Next();
        Assert.Equal($"chat:{room.Id:D}", (await t.Verify().NotificationDeliveries.SingleAsync()).TargetKey);
    }

    [Fact]
    public async Task MissedCall_NamesTheCall_AndWaitsTwoDays()
    {
        using var t = new TestDb();
        var dia = t.AddUser("1"); var me = t.AddUser("2");
        var (callId, at) = (Guid.NewGuid(), DateTime.UtcNow);
        t.Db.CallRooms.Add(new CallRoom { Id = callId, Kind = "user", Status = CallStatus.Missed, CreatorId = dia.Id, StartedAt = at, EndedAt = at, Version = 1 });
        t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = callId, PerformerId = me.Id, Direction = "incoming", Result = "missed", StartedAt = at });
        t.Db.SaveChanges();
        await MissedCallNotifications.SyncAsync(t.Verify(), new CallRoomDto(callId, "user", CallStatus.Missed, null, dia.Id, at, null, at, null, []), default);
        var row = await t.Verify().NotificationDeliveries.SingleAsync();
        Assert.Equal(($"call:{callId:D}", "call", at.AddDays(2)), (row.TargetKey, row.Needs, row.NeedsUntil!.Value));
    }

    // ── INotificationNeeds ──

    private static async Task<string> AskAsync(TestDb t, string evt, string url, params User[] people)
    {
        await Gateway(t).PublishInternalAsync("x", evt, "T", "b", new NotificationTarget(UserIds: people.Select(p => p.Id).ToList()), targetUrl: url);
        return NotificationTargetKey.Of(url)!;
    }

    [Fact]
    public async Task Resolve_ClosesOnlyThatActionOfThosePeople_AndLeavesItUnread()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); var other = t.AddUser("2");
        t.SignIn(me.Id); t.SignIn(other.Id);
        var key = await AskAsync(t, "memo.mandatory", $"/news/{Id}", me, other);
        await AskAsync(t, "memo.mandatory", $"/news/{Other}", me);
        var rt = new Realtime();

        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Reply, default);   // another action: nothing happens
        Assert.Empty(rt.Niks);
        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Ack, default);
        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Ack, default);     // again: nothing left to do
        Assert.Equal(["1"], rt.Niks);

        var rows = await t.Verify().NotificationDeliveries.ToListAsync();
        var done = Assert.Single(rows, r => r.NeedsResolvedAt is not null);
        Assert.Equal((me.Id, key, "ack"), (done.UserId, done.TargetKey, done.Needs));
        Assert.Null(done.ReadAt); Assert.Null(done.DoneAt); Assert.Equal(NotificationStatus.Delivered, done.Status);
    }

    [Fact]
    public async Task Resolve_UpToATime_LeavesNewsThatArrivedAfterwards()
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        var key = await AskAsync(t, "hub.ask", $"/hub/{Id}", me);
        var seen = (await t.Verify().NotificationDeliveries.SingleAsync()).CreatedAt;
        await AskAsync(t, "hub.ask", $"/hub/{Id}?p={Other}", me);   // between looking and closing
        await t.Verify().NotificationDeliveries.Where(d => d.Request.TargetUrl!.Contains("?p=")).ExecuteUpdateAsync(s => s.SetProperty(d => d.CreatedAt, seen.AddMilliseconds(1)));
        var rt = new Realtime();
        async Task<List<bool>> Closed() => await t.Verify().NotificationDeliveries.OrderBy(d => d.CreatedAt).Select(d => d.NeedsResolvedAt != null).ToListAsync();

        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Reply, seen.AddMilliseconds(-1), default);
        Assert.Equal([false, false], await Closed());
        Assert.Empty(rt.Niks);
        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Reply, DateTime.SpecifyKind(seen, DateTimeKind.Utc).ToLocalTime(), default);   // inclusive, any kind of time
        Assert.Equal([true, false], await Closed());
        Assert.Equal(["1"], rt.Niks);
        await Needs(t, rt).ResolveAsync([me.Id], key, NotificationNeed.Reply, default);   // the call without a limit still closes everything
        Assert.Equal([true, true], await Closed());
    }

    [Fact]
    public async Task Require_TurnsASentMailIntoAnInvitation_ButNeverReopensAnAnsweredOne()
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        var key = await AskAsync(t, "mail.new", $"/mail?mailId={Id}", me);
        var (end, later) = (new DateTime(2027, 1, 4, 3, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 5, 3, 0, 0, DateTimeKind.Utc));
        var rt = new Realtime();
        Task<NotificationDelivery> Row() => t.Verify().NotificationDeliveries.SingleAsync();

        await Needs(t, rt).RequireAsync([me.Id], key, NotificationNeed.Rsvp, end, default);
        await Needs(t, rt).RequireAsync([me.Id], key, NotificationNeed.Rsvp, end, default);
        Assert.Equal(("rsvp", end), ((await Row()).Needs, (await Row()).NeedsUntil!.Value));
        Assert.Equal(["1"], rt.Niks);   // the repeat changed nothing
        await Needs(t).RequireAsync([me.Id], key, NotificationNeed.Rsvp, later, default);
        Assert.Equal(later, (await Row()).NeedsUntil);

        await Needs(t).ResolveAsync([me.Id], key, NotificationNeed.Rsvp, default);
        await Needs(t).RequireAsync([me.Id], key, NotificationNeed.Rsvp, end, default);
        Assert.NotNull((await Row()).NeedsResolvedAt);
        Assert.Equal(later, (await Row()).NeedsUntil);
    }

    [Theory]
    [InlineData(NotificationTag.Urgent, "rsvp")]
    [InlineData(NotificationTag.Sign, "sign")]
    public async Task Require_ReplacesUrgent_ButKeepsASignature(NotificationTag tag, string needs)
    {
        using var t = new TestDb();
        var me = t.AddUser("1");
        await Gateway(t).PublishInternalAsync("mail", "mail.new", "A", "b", new NotificationTarget(UserId: me.Id), new NotificationMeta([tag]), targetUrl: $"/mail?mailId={Id}");
        await Needs(t).RequireAsync([me.Id], "mail:" + Id, NotificationNeed.Rsvp, null, default);
        Assert.Equal(needs, (await t.Verify().NotificationDeliveries.SingleAsync()).Needs);
    }

    [Fact]
    public async Task Needs_NeverFailTheCaller()
    {
        using var t = new TestDb();
        var me = t.AddUser("1"); t.SignIn(me.Id);
        var key = await AskAsync(t, "memo.mandatory", $"/news/{Id}", me);
        await Needs(t).ResolveAsync([me.Id], key, "nonsense", default);
        await Needs(t).ResolveAsync([], key, NotificationNeed.Ack, default);
        await Needs(t).ResolveAsync([me.Id], key, NotificationNeed.Ack, new CancellationToken(canceled: true));
        Assert.Null((await t.Verify().NotificationDeliveries.SingleAsync()).NeedsResolvedAt);
        await Needs(t, new Realtime(fails: true)).ResolveAsync([me.Id], key, NotificationNeed.Ack, default);
        Assert.NotNull((await t.Verify().NotificationDeliveries.SingleAsync()).NeedsResolvedAt);
    }

    // ── iPop Notifier 1.9.6: its own records (src/IPop.Notifier/Core/Models.cs at ca522ada) and JSON options ──

    private sealed record Delivery196(Guid RequestId, Guid UserId, string Status, string? Channel, int AttemptCount,
        DateTime? DeliveredAt, DateTime? ReadAt, DateTime? AcknowledgedAt,
        string? Title, string? Body, string? EventType, string? Priority, string? TargetUrl, Guid? ActorId = null);
    private sealed record InboxItem196(Guid Id, string Type, string Title, string Body, string Source, DateTime At, bool IsRead,
        string Priority, string? TargetUrl = null, DateTime? SnoozedUntil = null, Guid? ActorId = null, string? ActorName = null, string? EventType = null);
    private sealed record InboxPage196(List<InboxItem196> Items, int TotalCount, int UnreadCount, int Page, int PageSize);

    [Fact]
    public void Notifier196_ReadsTheNewPayloads_AsIfNothingWasAdded()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var (id, user, at) = (Guid.NewGuid(), Guid.NewGuid(), new DateTime(2026, 12, 23, 1, 0, 0, DateTimeKind.Utc));
        var plain = new NotificationDeliveryState(id, user, "delivered", "signalr", 1, at, null, null, "T", "B", "mail.new", "normal", "/mail?mailId=" + Id, user);
        var full = plain with { Tags = ["urgent", "sign"], Level = "urgent", TargetKey = "mail:" + Id, Needs = "sign", NeedsUntil = at, NeedsResolvedAt = at, DoneAt = at,
            Sound = "long", QuietReason = "important_only", HideContent = true };
        Delivery196? Read(NotificationDeliveryState s) => JsonSerializer.Deserialize<Delivery196>(JsonSerializer.Serialize(s, web), web);
        Assert.Equal(new Delivery196(id, user, "delivered", "signalr", 1, at, null, null, "T", "B", "mail.new", "normal", "/mail?mailId=" + Id, user), Read(full));
        Assert.Equal(Read(plain), Read(full));

        var row = new NotificationGatewayEndpoints.InboxItemRow(id, "mail", "T", "B", "mail", at, false, "normal", "/mail?mailId=" + Id, null, user, "S", "mail.new", "mail",
            ["urgent"], "urgent", "mail:" + Id, "urgent", at, at, at, "long", "info", true);
        var page = JsonSerializer.Deserialize<InboxPage196>(JsonSerializer.Serialize(new NotificationGatewayEndpoints.InboxListResult([row], 1, 1, 1, 100), web), web)!;
        Assert.Equal(new InboxItem196(id, "mail", "T", "B", "mail", at, false, "normal", "/mail?mailId=" + Id, null, user, "S", "mail.new"), Assert.Single(page.Items));
    }
}
