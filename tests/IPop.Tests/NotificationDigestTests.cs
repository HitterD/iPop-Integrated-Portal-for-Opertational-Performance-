using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// The 08:00 and 13:00 summary (contract N4) and the first save of a person's settings.
public sealed class NotificationDigestTests : IDisposable
{
    private sealed class Live : INotificationRealtimeBroadcaster
    {
        public List<(Guid User, NotificationDigest Digest)> Sent { get; } = [];
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
        public Task DigestAsync(Guid userId, NotificationDigest digest, CancellationToken ct = default) { Sent.Add((userId, digest)); return Task.CompletedTask; }
    }

    private sealed class Transport : IWebPushTransport
    {
        public List<PushPayload> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            Sent.Add(JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!);
            return Task.FromResult(PushSendOutcome.Accepted);
        }
    }

    /// Monday 4 January 2027, 08:00 in Jakarta.
    private static readonly DateTime Monday8 = new(2027, 1, 4, 1, 0, 0, DateTimeKind.Utc);
    private readonly TestDb t = new();
    private readonly User me;
    private readonly NotificationGatewayClient client;
    private readonly Live live = new();

    public NotificationDigestTests() => (me, client) = (t.AddUser("1"), t.AddNotificationClient("x", GatewayModules.InternalSecret));
    public void Dispose() => t.Dispose();

    private void Add(string evt, DateTime at, string? reason = "important_only", User? to = null, string? url = null, Action<NotificationDelivery>? with = null)
    {
        var r = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString("N"), Priority = "normal", EventType = evt, Title = "secret title", Body = "secret body", TargetUrl = url,
            Status = "delivered", AcceptedAt = at, CreatedAt = at, UpdatedAt = at };
        var d = new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = (to ?? me).Id, Status = "delivered", Channel = "push", DeliveredAt = at, CreatedAt = at, UpdatedAt = at, QuietReason = reason };
        with?.Invoke(d);
        t.Db.AddRange(r, d);
        t.Db.SaveChanges();
    }

    private void Prefs(Action<NotificationPreference> set)
    {
        using var db = t.Verify();
        var p = NotificationPreferenceRows.GetOrAddAsync(db, me.Id, default).GetAwaiter().GetResult();
        set(p);
        db.SaveChanges();
    }

    private Task<int> Run(DateTime now) => NotificationDigestWorker.RunAsync(t.Verify(), live, new PushQueue(), now, NullLogger.Instance, default);

    [Theory]
    [InlineData("2027-01-04T00:59:59", false)]   // Monday 07:59:59
    [InlineData("2027-01-04T01:00:00", true)]
    [InlineData("2027-01-04T01:59:59", true)]    // an hour to catch up
    [InlineData("2027-01-04T02:00:00", false)]
    [InlineData("2027-01-04T06:00:00", true)]    // 13:00
    [InlineData("2027-01-04T07:00:00", false)]
    [InlineData("2027-01-08T06:30:00", true)]    // Friday
    [InlineData("2027-01-09T01:00:00", false)]   // Saturday
    [InlineData("2027-01-10T06:00:00", false)]   // Sunday
    [InlineData("2027-01-10T23:00:00", false)]   // Monday 06:00 in Jakarta
    public void Slots_AreWorkingDaysOnTheLocalClock(string utc, bool open)
    {
        var now = DateTime.SpecifyKind(DateTime.Parse(utc), DateTimeKind.Utc);
        var start = DigestSlots.Open(now, NotificationQuiet.ZoneOf(null));
        Assert.Equal(open, start is not null);
        if (start is { } s) Assert.Equal((0, 0, now.Hour), (s.Minute, s.Second, s.Hour));
    }

    [Fact]
    public async Task Summary_CountsWhatStayedQuiet_ByCategory_WithoutContent()
    {
        var at = Monday8.AddHours(-1);
        Add("mail.new", at); Add("mail.new", at, "quiet_hours"); Add("chat.message", at, "busy"); Add("ticket.sent", at);
        Add("mail.new", at, "info"); Add("project.task_due_today", at, "silent"); Add("news.published", at, "muted"); Add("ticket.sent", at, null);          // not in it
        Add("mail.new", at, with: d => d.Status = "read"); Add("mail.new", at, with: d => d.DoneAt = at); Add("mail.new", at, with: d => d.SnoozedUntil = Monday8.AddDays(1));
        Add("mail.new", Monday8.AddDays(-5));
        Assert.Equal(1, await Run(Monday8));
        var (user, d) = Assert.Single(live.Sent);
        Assert.Equal((me.Id, 4, "4 notifications while pop-ups were quiet", "Mail 2 · Chat 1 · iDesk 1"), (user, d.Total, d.Title, d.Body));
        Assert.Equal(new Dictionary<string, int> { ["mail"] = 2, ["chat"] = 1, ["tickets"] = 1 }, d.ByCategory);
        Assert.DoesNotContain("secret", (await t.Verify().PushJobs.SingleAsync()).Title);
        Assert.Equal(12, await t.Verify().NotificationDeliveries.CountAsync());   // no line in the list
        Assert.Equal("1 notification while pop-ups were quiet", (d with { Total = 1 }).Title);
    }

    [Fact]
    public async Task Summary_GoesOutOncePerSlot_AndTheNextOneCountsOnlyWhatIsNew()
    {
        Add("mail.new", Monday8.AddHours(-1));
        Assert.Equal(1, await Run(Monday8));
        Add("mail.new", Monday8.AddMinutes(10)); Add("chat.message", Monday8.AddMinutes(20));
        Assert.Equal(0, await Run(Monday8.AddMinutes(30)));                       // the same slot, also after a restart or on another server
        Assert.Equal(0, await Run(Monday8.AddHours(3)));
        Assert.Equal(1, await Run(Monday8.AddHours(5)));                          // 13:00
        Assert.Equal([1, 2], live.Sent.Select(s => s.Digest.Total));
        Assert.Equal(0, await Run(Monday8.AddDays(1)));                           // nothing new: no summary, and nothing is claimed
        Assert.Equal(2, await t.Verify().PushJobs.CountAsync());
    }

    [Fact]
    public async Task WhatIsHeldBackDuringTheSlot_WaitsForTheNextOne()
    {
        Assert.Equal(0, await Run(Monday8));
        Add("mail.new", Monday8.AddMinutes(5));
        foreach (var minute in new[] { 6, 30, 59 }) Assert.Equal(0, await Run(Monday8.AddMinutes(minute)));   // not a pop-up a minute after it was held back
        Assert.Equal(1, await Run(Monday8.AddHours(5)));
        Add("ticket.sent", Monday8.AddHours(5), url: "/tickets");       // muted: does not open the slot for the mail after it
        Prefs(p => p.MutedTypes = "tickets");
        Add("mail.new", Monday8.AddDays(1).AddMinutes(5));
        Assert.Equal(0, await Run(Monday8.AddDays(1).AddMinutes(6)));
        Assert.Equal([1], live.Sent.Select(s => s.Digest.Total));
    }

    [Fact]
    public async Task FridayAfternoon_ArrivesOnMonday()
    {
        Add("mail.new", Monday8.AddDays(-3).AddHours(6));
        Assert.Equal(0, await Run(Monday8.AddDays(-2)));
        Assert.Equal(1, await Run(Monday8));
    }

    [Fact]
    public async Task QuietHoursOrBusy_HoldIt_UntilTheyEndWithinTheHour()
    {
        Add("mail.new", Monday8.AddHours(-1), "quiet_hours");
        Prefs(p => (p.QuietHoursEnabled, p.QuietStart, p.QuietEnd) = (true, "22:00", "08:30"));
        Assert.Equal(0, await Run(Monday8));
        Assert.Equal(1, await Run(Monday8.AddMinutes(30)));

        Add("mail.new", Monday8.AddHours(1), "busy");
        var one = Monday8.AddHours(5);
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.PresenceManualStatus, "busy").SetProperty(u => u.PresenceLastSeenAt, one));
        Assert.Equal(0, await Run(one));
        await t.Verify().Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.PresenceManualStatus, (string?)null));
        Assert.Equal(1, await Run(one.AddMinutes(10)));
    }

    [Fact]
    public async Task MutedSince_IsLeftOut_AndOnlyMutedMeansNoSummary()
    {
        Add("mail.new", Monday8.AddHours(-1)); Add("ticket.sent", Monday8.AddHours(-1), url: "/tickets");
        Prefs(p => p.MutedTypes = "tickets");
        Assert.Equal(1, await Run(Monday8));
        Assert.Equal("Mail 1", Assert.Single(live.Sent).Digest.Body);
        Add("ticket.sent", Monday8.AddHours(1), url: "/tickets");
        Assert.Equal(0, await Run(Monday8.AddHours(5)));
    }

    [Fact]
    public async Task EveryoneOnTheirOwnClock_ActivePeopleOnly()
    {
        var tokyo = t.AddUser("2"); var left = t.AddUser("3", active: false); var odd = t.AddUser("4");
        await t.Verify().Users.Where(u => u.Id == tokyo.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TimeZoneId, "Tokyo Standard Time"));   // 08:00 = 23:00 UTC the day before
        await t.Verify().Users.Where(u => u.Id == odd.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.TimeZoneId, "Nowhere/Land"));             // unknown: Jakarta
        foreach (var u in new[] { me, tokyo, left, odd }) Add("mail.new", Monday8.AddHours(-3), to: u);
        Assert.Equal(1, await Run(Monday8.AddHours(-2)));
        Assert.Equal(tokyo.Id, live.Sent.Single().User);
        Assert.Equal(2, await Run(Monday8));
        Assert.Equal(new[] { me.Id, odd.Id }.Order(), live.Sent.Skip(1).Select(s => s.User).Order());
    }

    [Fact]
    public async Task Push_SaysHowManyAndWhere_AndOpensTheList()
    {
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = me.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/x", P256dh = "p", Auth = "a", Label = "Chrome · Windows", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.SaveChanges(); t.SignIn(me.Id);
        Prefs(p => p.ImportantOnly = true);   // the summary itself gets through
        Add("mail.new", Monday8.AddHours(-1));
        await Run(Monday8);
        var push = new Transport();
        await new PushDispatcher(t.Verify(), push, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance).ProcessAsync(DateTime.UtcNow, default);
        var p = Assert.Single(push.Sent);
        Assert.Equal(("notif", "1 notification while pop-ups were quiet", "Mail 1", "/notifications", "digest"), (p.Kind, p.Title, p.Body, p.Url, p.Tag));
    }

    // ── First save of somebody's settings ──

    /// Another request saves this person's first settings just before ours does.
    private sealed class SomebodyFirst(TestDb t, Guid user) : SaveChangesInterceptor
    {
        private bool done;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (done) return result;
            done = true;
            using var other = t.Verify();
            other.NotificationPreferences.Add(new NotificationPreference { Id = Guid.NewGuid(), UserId = user, MutedTypes = "news", UpdatedAt = DateTime.UtcNow });
            await other.SaveChangesAsync(ct);
            return result;
        }
    }

    [Fact]
    public async Task TwoFirstSavesAtOnce_BothCount()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(new SomebodyFirst(t, me.Id)).Options);
        Assert.Null(await NotificationGatewayEndpoints.SaveFocusCore(db, me.Id, new NotificationGatewayEndpoints.FocusRequest(ImportantOnly: true), NotificationOptions.Default, default));
        var p = await t.Verify().NotificationPreferences.SingleAsync();
        Assert.Equal((true, "news"), (p.ImportantOnly, p.MutedTypes));
    }

    [Fact]
    public async Task AFirstSaveThatReallyFails_StillThrows() =>
        await Assert.ThrowsAsync<DbUpdateException>(() => NotificationPreferenceRows.GetOrAddAsync(t.Verify(), Guid.NewGuid(), default));   // nobody by that id
}
