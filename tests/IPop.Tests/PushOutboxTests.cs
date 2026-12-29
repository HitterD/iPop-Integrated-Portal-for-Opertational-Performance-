using System.Data.Common;
using System.Text.Json;
using IPop.Core.Entities;
using IPop.Application.Calls;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using S = IPop.Infrastructure.Notifications.Push.PushDispatcher.Status;

namespace IPop.Tests;

/// The push outbox under trouble: service down, restart while sending, a backlog, two APIs, and no flood of old toasts afterwards.
public class PushOutboxTests
{
    private sealed class Service : IWebPushTransport
    {
        public List<(Guid Device, PushPayload Payload)> Sent { get; } = [];
        public Func<PushSubscription, PushPayload, Task<PushSendOutcome>> Answer { get; set; } = (_, _) => Task.FromResult(PushSendOutcome.Accepted);
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            var p = JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!;
            lock (Sent) Sent.Add((sub.Id, p));
            return Answer(sub, p);
        }
        public void AlwaysAnswers(PushSendOutcome o) => Answer = (_, _) => Task.FromResult(o);
    }

    private static readonly PushSendOutcome Down = PushSendOutcome.FromStatus(503);
    private static readonly IDataProtectionProvider Dp = new EphemeralDataProtectionProvider();
    private static readonly DateTime Now = DateTime.UtcNow.AddSeconds(1);

    private static PushDispatcher Api(TestDb t, Service s, PushGate? gate = null, PushOptions? options = null) =>
        new(t.Verify(), s, Dp, NullLogger<PushDispatcher>.Instance, settings: options, services: gate);

    private static PushSubscription Device(TestDb t, Guid user)
    {
        t.SignIn(user);
        var s = new PushSubscription
        {
            Id = Guid.NewGuid(), UserId = user, Endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}", P256dh = "p", Auth = "a",
            Label = "Chrome · Windows", CreatedAt = Now, LastSeenAt = Now,
        };
        t.Db.PushSubscriptions.Add(s); t.Db.SaveChanges();
        return s;
    }

    private static PushJob Job(TestDb t, string kind, Guid? refId, DateTime at, IEnumerable<Guid>? users = null, string? type = null, string? priority = null)
    {
        var j = PushQueue.Add(t.Db, kind, refId, users, type, priority);
        j.CreatedAt = j.NextAttemptAt = at;
        t.Db.SaveChanges();
        return j;
    }

    private static PushJob Test(TestDb t, Guid user) => Job(t, "test", null, Now.AddSeconds(-1), [user]);

    private static (Guid Room, Guid From) Chat(TestDb t, Guid to)
    {
        var from = t.AddUser($"f{Guid.NewGuid():N}"[..10]);
        var room = t.AddRoom();
        t.AddMember(room.Id, from.Id); t.AddMember(room.Id, to);
        return (room.Id, from.Id);
    }

    private static PushJob Message(TestDb t, (Guid Room, Guid From) chat, string text, DateTime at)
    {
        var m = t.AddMessage(chat.Room, chat.From, text);
        m.CreatedAt = at; t.Db.SaveChanges();
        return Job(t, "chat", m.Id, at);
    }

    private static PushJob Notice(TestDb t, Guid user, string title, DateTime at, string priority = "normal")
    {
        var client = t.AddNotificationClient($"c{Guid.NewGuid():N}", "x");
        var r = new NotificationRequest
        {
            Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString(), Priority = priority, EventType = "mail.new",
            Title = title, Body = "body", TargetUrl = "/mail", Status = "delivered", AcceptedAt = at, CreatedAt = at, UpdatedAt = at,
        };
        t.Db.NotificationRequests.Add(r);
        t.Db.NotificationDeliveries.Add(new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = user, Status = "delivered", CreatedAt = at, UpdatedAt = at });
        return Job(t, "notif", r.Id, at, [user], r.EventType, priority);
    }

    private static List<PushDelivery> Rows(TestDb t) => t.Verify().PushDeliveries.AsNoTracking().Include(d => d.Job).ToList();
    private static PushDelivery RowOf(TestDb t, PushJob j) => Rows(t).Single(d => d.JobId == j.Id);

    // ── Service down ──────────────────────────────────────────────────────────

    [Fact]
    public async Task HalfAnHourDown_EveryPushStillArrives_Once()
    {
        using var t = new TestDb();
        var devices = Enumerable.Range(0, 8).Select(i => { var u = t.AddUser($"U{i}"); Notice(t, u.Id, "T", Now.AddSeconds(-1)); return Device(t, u.Id).Id; }).ToList();
        var (service, gate) = (new Service(), new PushGate());
        service.AlwaysAnswers(Down);
        var at = Now;
        for (; at < Now.AddMinutes(30); at = at.AddSeconds(5)) await Api(t, service, gate).ProcessAsync(at, default);
        Assert.All(Rows(t), d => Assert.True(S.IsPending(d.Status)));
        var tries = service.Sent.Count;
        Assert.InRange(tries, 8, 80);   // left alone while down, not hammered

        service.AlwaysAnswers(PushSendOutcome.Accepted);
        for (var end = at.AddMinutes(6); at < end; at = at.AddSeconds(5)) await Api(t, service, gate).ProcessAsync(at, default);

        Assert.All(Rows(t), d => Assert.Equal(S.Accepted, d.Status));
        Assert.Equal(devices.Order(), service.Sent.Skip(tries).Select(x => x.Device).Order());
    }

    [Fact]
    public async Task ServiceDown_RowsNotTriedKeepTheirAttempts_AndOneTryBringsThemAllBack()
    {
        using var t = new TestDb();
        for (var i = 0; i < 6; i++) { var u = t.AddUser($"U{i}"); Device(t, u.Id); Test(t, u.Id); }
        var (service, gate) = (new Service(), new PushGate());
        service.AlwaysAnswers(Down);

        await Api(t, service, gate).ProcessAsync(Now, default);

        Assert.Equal(3, service.Sent.Count);   // three devices in a row: the service itself is down
        Assert.Equal(3, Rows(t).Count(d => d is { Status: S.Queued, Attempts: 0 }));
        await Api(t, service, gate).ProcessAsync(Now.AddSeconds(1), default);
        Assert.Equal(3, service.Sent.Count);

        service.AlwaysAnswers(PushSendOutcome.Accepted);
        for (var i = 6; i < 20; i++) await Api(t, service, gate).ProcessAsync(Now.AddSeconds(i), default);
        Assert.All(Rows(t), d => Assert.Equal(S.Accepted, d.Status));
        Assert.Equal(9, service.Sent.Count);
    }

    [Fact]
    public void Gate_PausesOnlyThatService_ForAsLongAsItAsks_ThenLetsOneTry()
    {
        var gate = new PushGate();
        var busy = PushSendOutcome.FromStatus(429, TimeSpan.FromSeconds(90));
        gate.Report("fcm", Guid.NewGuid(), busy, Now); gate.Report("fcm", Guid.NewGuid(), busy, Now);
        Assert.True(gate.TryEnter("fcm", Now));
        gate.Report("fcm", Guid.NewGuid(), busy, Now);

        Assert.Equal(["fcm"], gate.Paused(Now.AddSeconds(89)));
        Assert.False(gate.TryEnter("fcm", Now.AddSeconds(89)));
        Assert.True(gate.TryEnter("wns", Now));
        Assert.True(gate.TryEnter("fcm", Now.AddSeconds(91)));
        Assert.False(gate.TryEnter("fcm", Now.AddSeconds(91)));   // one at a time
        gate.Report("fcm", Guid.NewGuid(), PushSendOutcome.Accepted, Now.AddSeconds(92));
        Assert.True(gate.TryEnter("fcm", Now.AddSeconds(92)));
        Assert.Empty(gate.Paused(Now.AddSeconds(92)));
    }

    [Fact]
    public void Gate_OneBrokenDevice_NeverPausesTheService()
    {
        var (gate, broken) = (new PushGate(), Guid.NewGuid());
        for (var i = 0; i < 20; i++) gate.Report("fcm", broken, Down, Now);
        Assert.True(gate.TryEnter("fcm", Now));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// Says when that many push results are in the database.
    private sealed class Saves(int results) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource done = Signal();
        private int n;
        public Task Done => done.Task;
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData e, int rows, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("\"AcceptedAt\" =") && Interlocked.Increment(ref n) == results) done.SetResult();
            return new(rows);
        }
    }

    // ── Restart, two APIs ─────────────────────────────────────────────────────

    /// The stop comes exactly when the given push has started, with four under way. A timer cannot say when that is: on a busy
    /// machine it fires late, and the next pushes have rightly started by then.
    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public async Task ApiStopsWhileSending_WhatWasAcceptedIsSaved_TheRestGoesOutAfterTheRestart_NothingTwice(int started)
    {
        using var t = new TestDb();
        for (var i = 0; i < 10; i++) { var u = t.AddUser($"U{i}"); Device(t, u.Id); Test(t, u.Id); }
        using var stop = new CancellationTokenSource();
        var (service, n, stopped) = (new Service(), 0, Signal());
        service.Answer = async (_, _) =>
        {
            var mine = Interlocked.Increment(ref n);
            if (mine == started) { stop.Cancel(); stopped.SetResult(); }
            if (mine > started - 4) await stopped.Task;
            return PushSendOutcome.Accepted;
        };

        var api = Api(t, service, options: new() { Parallel = 4 });
        await api.ExpandDueJobsAsync(Now, default);
        await api.SendDueAsync(Now, stop.Token);

        Assert.Equal(started, service.Sent.Count);   // nothing new after the stop
        Assert.Equal(started, Rows(t).Count(d => d.Status == S.Accepted));
        Assert.Equal(10 - started, Rows(t).Count(d => d is { Status: S.Queued, Attempts: 0 }));

        service.Answer = (_, _) => Task.FromResult(PushSendOutcome.Accepted);
        await Api(t, service).ProcessAsync(Now, default);   // at once, not after the claim has run out
        Assert.Equal(10, service.Sent.Count);
        Assert.Equal(10, service.Sent.Select(s => s.Device).Distinct().Count());
    }

    [Fact]
    public async Task EachResultIsSaved_WhileOthersAreStillUnderWay_AndAnotherApiTakesNoneOfThem()
    {
        using var t = new TestDb();
        for (var i = 0; i < 5; i++) { var u = t.AddUser($"U{i}"); Device(t, u.Id); Test(t, u.Id); }
        var (service, other, n) = (new Service(), new Service(), 0);
        List<string> seen = [];
        var saves = new Saves(4);
        service.Answer = async (_, _) =>
        {
            if (Interlocked.Increment(ref n) != 5) return PushSendOutcome.Accepted;
            await saves.Done.WaitAsync(TimeSpan.FromSeconds(30));   // the first API is only waiting now, so the one test connection is free
            seen = Rows(t).ConvertAll(d => d.Status);
            await Api(t, other).ProcessAsync(Now, default);
            return PushSendOutcome.Accepted;
        };

        await new PushDispatcher(new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(saves).Options), service, Dp,
            NullLogger<PushDispatcher>.Instance).ProcessAsync(Now, default);

        Assert.Equal((4, 1), (seen.Count(s => s == S.Accepted), seen.Count(s => s == S.Sending)));
        Assert.Empty(other.Sent);
        Assert.Equal(5, service.Sent.Count);
    }

    // ── Several at once, what matters first ───────────────────────────────────

    [Fact]
    public async Task SeveralDevicesAtOnce_UpToTheLimit_ButOneAfterTheOtherPerDevice()
    {
        using var t = new TestDb();
        for (var i = 0; i < 8; i++) { var u = t.AddUser($"U{i}"); Device(t, u.Id); Test(t, u.Id); Test(t, u.Id); }
        var (service, busy, most, twice, together) = (new Service(), new Dictionary<Guid, int>(), 0, false, Signal());
        service.Answer = async (s, _) =>
        {
            lock (busy) { busy[s.Id] = busy.GetValueOrDefault(s.Id) + 1; twice |= busy[s.Id] > 1; most = Math.Max(most, busy.Values.Sum()); if (most == 3) together.TrySetResult(); }
            await together.Task.WaitAsync(TimeSpan.FromSeconds(30));   // the first ones answer only when three are under way
            await Task.Yield();
            lock (busy) busy[s.Id]--;
            return PushSendOutcome.Accepted;
        };
        await Api(t, service, options: new() { Parallel = 3 }).ProcessAsync(Now, default);

        Assert.Equal(16, service.Sent.Count);
        Assert.Equal(3, most);
        Assert.False(twice);
    }

    [Fact]
    public async Task Lanes_CallsAndNewMessagesDoNotWaitForTheBacklog()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var chat = Chat(t, u.Id);
        var old = Message(t, chat, "old", Now.AddMinutes(-5));
        var mail = Notice(t, u.Id, "mail", Now.AddSeconds(-20));
        var fresh = Message(t, chat, "new", Now.AddSeconds(-2));
        var urgent = Notice(t, u.Id, "urgent", Now.AddMinutes(-5), "high");
        var service = new Service();

        await Api(t, service).ProcessAsync(PushLane.Expand, Now, default);
        Assert.Equal(new[] { mail.Id, fresh.Id, urgent.Id }.Order(), Rows(t).Select(d => d.JobId).Order());
        await Api(t, service).ProcessAsync(PushLane.ExpandBacklog, Now, default);
        Assert.Equal(S.Queued, RowOf(t, old).Status);

        await Api(t, service).ProcessAsync(PushLane.SendUrgent, Now, default);
        Assert.Equal("urgent", Assert.Single(service.Sent).Payload.Title);
        await Api(t, service).ProcessAsync(PushLane.SendNew, Now, default);
        Assert.Equal(["mail", "User " + t.Db.Users.Single(x => x.Id == chat.From).Nik], service.Sent.Skip(1).Select(s => s.Payload.Title));
        Assert.Equal(S.Queued, RowOf(t, old).Status);
    }

    private static PushJob Ring(TestDb t, Guid callee, DateTime at)
    {
        var caller = t.AddUser($"r{Guid.NewGuid():N}"[..10]).Id;
        var room = new CallRoom
        {
            Id = Guid.NewGuid(), CreatorId = caller, Kind = CallKind.User, Status = CallStatus.Ringing, StartedAt = at, CreatedAt = at, UpdatedAt = at,
            Participants =
            [
                new CallParticipant { Id = Guid.NewGuid(), UserId = caller, Status = CallParticipantStatus.Accepted, JoinedAt = at },
                new CallParticipant { Id = Guid.NewGuid(), UserId = callee, Status = CallParticipantStatus.Invited, JoinedAt = at },
            ],
        };
        t.Db.CallRooms.Add(room);
        return Job(t, "call", room.Id, at);
    }

    [Fact]
    public async Task Ring_GoesFirstOnItsDevice_AndIsTriedThoughTheOthersFail()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var old = Notice(t, u.Id, "old urgent", Now.AddMinutes(-5), "high");
        var first = Ring(t, u.Id, Now.AddSeconds(-4));
        var second = Ring(t, u.Id, Now.AddSeconds(-2));
        var service = new Service();
        // The device fails for everything but the second ring.
        service.Answer = (_, p) => Task.FromResult(service.Sent.Count == 2 ? PushSendOutcome.Accepted : PushSendOutcome.FromStatus(429, TimeSpan.FromMinutes(2)));

        await Api(t, service).ProcessAsync(Now, default);

        Assert.Equal(["call", "call", "notif"], service.Sent.Select(s => s.Payload.Kind));
        Assert.Equal(S.Accepted, RowOf(t, second).Status);
        Assert.Equal(S.Expired, RowOf(t, first).Status);   // asked to wait longer than a ring lasts
        Assert.Equal(S.Retrying, RowOf(t, old).Status);
    }

    [Fact]
    public async Task Ring_GoesBeforeTheUrgentPushesOfOtherDevices()
    {
        using var t = new TestDb();
        for (var i = 0; i < 6; i++) { var u = t.AddUser($"U{i}"); Device(t, u.Id); Notice(t, u.Id, $"n{i}", Now.AddMinutes(-9 + i), "high"); }
        var callee = t.AddUser("C"); Device(t, callee.Id);
        Ring(t, callee.Id, Now.AddSeconds(-2));
        var service = new Service();

        await Api(t, service, options: new() { Parallel = 1 }).ProcessAsync(Now, default);

        Assert.Equal(new[] { "call:", "n0", "n1", "n2", "n3", "n4", "n5" }, service.Sent.Select(s => s.Payload.Kind == "call" ? "call:" : s.Payload.Title));
    }

    [Fact]
    public async Task Ring_HasItsOwnLoop_SoADeviceThatHangsDoesNotHoldIt()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var urgent = Notice(t, u.Id, "urgent", Now.AddSeconds(-5), "high");
        var ring = Ring(t, u.Id, Now.AddSeconds(-2));
        var service = new Service();
        await Api(t, service).ProcessAsync(PushLane.Expand, Now, default);

        await Api(t, service).ProcessAsync(PushLane.SendUrgent, Now, default);
        Assert.Equal((S.Accepted, S.Queued), (RowOf(t, urgent).Status, RowOf(t, ring).Status));
        await Api(t, service).ProcessAsync(PushLane.SendCall, Now, default);
        Assert.Equal(S.Accepted, RowOf(t, ring).Status);
    }

    [Fact]
    public async Task OldMessage_DoesNotReplaceTheToastOfANewerOne()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var (chat, other) = (Chat(t, u.Id), Chat(t, u.Id));
        var old = Message(t, chat, "old", Now.AddMinutes(-5));
        var elsewhere = Message(t, other, "elsewhere", Now.AddMinutes(-5));
        Message(t, chat, "new", Now.AddSeconds(-2));
        var service = new Service();
        foreach (var lane in new[] { PushLane.Expand, PushLane.SendNew, PushLane.ExpandBacklog, PushLane.SendBacklog }) await Api(t, service).ProcessAsync(lane, Now, default);

        Assert.Equal(["new", "elsewhere"], service.Sent.Select(s => s.Payload.Body));
        Assert.Equal((S.Suppressed, PushDispatcher.NewerShown), (RowOf(t, old).Status, RowOf(t, old).Code));
        Assert.Equal(S.Accepted, RowOf(t, elsewhere).Status);
        // The line in the inbox keeps the newest message too, though the old one was handled last.
        Assert.Equal("new", t.Verify().NotificationRequests.Single(r => r.TargetUrl == $"/chat/{chat.Room}").Body);
    }

    [Fact]
    public async Task Close_WaitsForAToastOnItsWayToThatDevice()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var message = Message(t, Chat(t, u.Id), "secret", Now.AddSeconds(-5));
        var service = new Service();
        await Api(t, service).ExpandDueJobsAsync(Now, default);
        using (var db = t.Verify())   // another loop is sending it right now
            await db.PushDeliveries.ExecuteUpdateAsync(x => x.SetProperty(d => d.Status, S.Sending).SetProperty(d => d.NextAttemptAt, Now.AddMinutes(2)));
        var close = PushQueue.Add(t.Db, "close", message.RefId, [u.Id], "message", title: "chat:" + t.Db.ChatMessages.Single(m => m.Id == message.RefId).RoomId);
        close.NextAttemptAt = Now; t.Db.SaveChanges();

        await Api(t, service).ProcessAsync(Now, default);
        Assert.Empty(service.Sent);
        Assert.Equal(S.Queued, RowOf(t, close).Status);

        using (var db = t.Verify()) await db.PushDeliveries.Where(d => d.JobId == message.Id).ExecuteUpdateAsync(x => x.SetProperty(d => d.Status, S.Accepted));
        await Api(t, service).ProcessAsync(Now, default);
        Assert.Equal("close", Assert.Single(service.Sent).Payload.Kind);
    }

    // ── After an outage: no flood ─────────────────────────────────────────────

    [Fact]
    public async Task LatePushes_OneToastPerConversation_AndOneSummary_UrgentOnesOnTheirOwn()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        var chat = Chat(t, u.Id);
        for (var i = 1; i <= 4; i++) Message(t, chat, $"m{i}", Now.AddMinutes(-40 + i));
        for (var i = 1; i <= 5; i++) Notice(t, u.Id, $"n{i}", Now.AddMinutes(-30 + i));
        Notice(t, u.Id, "urgent", Now.AddMinutes(-30), "high");
        var recent = Notice(t, u.Id, "recent", Now.AddMinutes(-2));
        var service = new Service();

        await Api(t, service).ProcessAsync(Now, default);

        Assert.Equal(4, service.Sent.Count);
        var bodies = service.Sent.ToDictionary(s => s.Payload.Title, s => s.Payload);
        Assert.Contains(bodies.Values, p => p.Body == "m4\n(3 earlier messages)");
        Assert.Equal("n5: body\nn4: body\nn3: body\nand 2 more", bodies["5 notifications"].Body);
        Assert.Equal("/notifications", bodies["5 notifications"].Url);
        Assert.True(bodies.ContainsKey("urgent") && bodies.ContainsKey("recent"));
        Assert.Equal(7, Rows(t).Count(d => d is { Status: S.Suppressed, Code: PushDispatcher.Summarized }));
        Assert.Equal(S.Accepted, RowOf(t, recent).Status);
        await Api(t, service).ProcessAsync(Now.AddHours(1), default);
        Assert.Equal(4, service.Sent.Count);
    }

    [Fact]
    public async Task LateSummary_NotAccepted_LosesNothing_AndComesLater()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        for (var i = 1; i <= 3; i++) Notice(t, u.Id, $"n{i}", Now.AddMinutes(-30 + i));
        var service = new Service();
        service.AlwaysAnswers(Down);
        await Api(t, service).ProcessAsync(Now, default);
        Assert.Single(service.Sent);
        Assert.All(Rows(t), d => Assert.True(S.IsPending(d.Status) && d.NextAttemptAt > Now && d.NextAttemptAt < Now.AddSeconds(10)));

        service.AlwaysAnswers(PushSendOutcome.Accepted);
        await Api(t, service).ProcessAsync(Now.AddSeconds(10), default);
        Assert.Equal("3 notifications", service.Sent[^1].Payload.Title);
        Assert.Equal(2, service.Sent.Count);
        Assert.DoesNotContain(Rows(t), d => S.IsPending(d.Status));
    }

    [Fact]
    public async Task LatePushes_WaitUntilTheLateJobsAreExpanded_AndCanBeSwitchedOff()
    {
        using var t = new TestDb();
        var u = t.AddUser("U"); Device(t, u.Id);
        for (var i = 1; i <= 3; i++) Notice(t, u.Id, $"n{i}", Now.AddMinutes(-30 + i));
        var service = new Service();
        await Api(t, service).ExpandDueJobsAsync(Now, default);
        var last = Notice(t, u.Id, "n4", Now.AddMinutes(-20));
        await Api(t, service).ProcessAsync(PushLane.SendBacklog, Now, default);
        Assert.Empty(service.Sent);
        await Api(t, service).ProcessAsync(PushLane.ExpandBacklog, Now, default);
        Assert.Equal(S.Queued, RowOf(t, last).Status);

        await Api(t, service, options: new() { SummarizeAfterMinutes = 0 }).ProcessAsync(PushLane.SendBacklog, Now, default);
        Assert.Equal(["n1", "n2", "n3", "n4"], service.Sent.Select(s => s.Payload.Title));
    }
}
