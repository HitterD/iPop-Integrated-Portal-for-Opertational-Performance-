using System.Text.Json;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71: Web Push pauses a Windows browser only when the Notifier runs on the same PC (the browser registered
/// from the PC's own address), not on every Windows PC of the user; unknown addresses keep the old, safe behaviour.
public class NotifierSamePcTests
{
    private static NotifierPc Pc(string? remote, string? locals = null) => new(remote, locals);

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5", null, true)]               // the address the server saw for both
    [InlineData("10.0.0.5", "203.0.113.9", "192.168.1.5, 10.0.0.5", true)] // one of the PC's own LAN IPs
    [InlineData("::ffff:10.0.0.5", "10.0.0.5", null, true)]        // IPv4-mapped form
    [InlineData("10.0.0.9", "10.0.0.5", "192.168.1.5", false)]     // another PC of the same user
    [InlineData(null, "10.0.0.5", null, true)]                     // browser address unknown (old row): old behaviour
    [InlineData("10.0.0.9", null, null, true)]                     // PC address unknown: can't tell them apart
    public void IsSamePc(string? browser, string? remote, string? locals, bool same) =>
        Assert.Equal(same, NotifierPresence.IsSamePc(browser, Pc(remote, locals)));

    [Fact]
    public void Only_a_windows_browser_on_an_online_pc_is_covered()
    {
        var pcs = new[] { Pc("10.0.0.5") };
        Assert.True(NotifierPresence.CoversBrowser("Edge · Windows", "10.0.0.5", pcs));
        Assert.False(NotifierPresence.CoversBrowser("Edge · Windows", "10.0.0.9", pcs));
        Assert.False(NotifierPresence.CoversBrowser("Chrome · Android", "10.0.0.5", pcs));
        Assert.False(NotifierPresence.CoversBrowser("Edge · Windows", "10.0.0.5", Array.Empty<NotifierPc>())); // Notifier off / not installed
    }

    private sealed class Transport : IWebPushTransport
    {
        public List<PushSubscription> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            Sent.Add(sub);
            return Task.FromResult(PushSendOutcome.Accepted);
        }
    }

    private sealed class Sink : IDesktopToastSink
    {
        public List<PushPayload> Sent { get; } = [];
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) { Sent.Add(payload); return Task.CompletedTask; }
    }

    private static PushSubscription Subscribe(TestDb t, Guid userId, string label, string? ip)
    {
        t.SignIn(userId);
        var s = new PushSubscription
        {
            Id = Guid.NewGuid(), UserId = userId, Endpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}",
            P256dh = "p", Auth = "a", Label = label, ClientIp = ip, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        };
        t.Db.PushSubscriptions.Add(s);
        t.Db.SaveChanges();
        return s;
    }

    private static void Desktop(TestDb t, Guid userId, string remote, string locals, DateTime lastSeen)
    {
        t.Db.NotifierDevices.Add(new NotifierDevice
        {
            Id = Guid.NewGuid(), UserId = userId, DeviceKey = "pc-" + Guid.NewGuid().ToString("N")[..12], MachineName = "LOGISTIC33",
            RemoteIp = remote, LocalIps = locals, FirstSeenAt = lastSeen, LastSeenAt = lastSeen,
        });
        t.Db.SaveChanges();
    }

    private static async Task<(Transport Tr, Sink Sink)> Chat(TestDb t, Guid refId)
    {
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "chat", refId, default, null);
        var tr = new Transport();
        var sink = new Sink();
        await new PushDispatcher(t.Verify(), tr, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, sink)
            .ProcessAsync(DateTime.UtcNow, default);
        return (tr, sink);
    }

    [Fact]
    public async Task Browser_on_the_notifier_pc_is_paused_but_the_users_other_windows_pc_still_gets_the_push()
    {
        using var t = new TestDb();
        var sender = t.AddUser("S"); var user = t.AddUser("A");
        var room = t.AddRoom("group", "Tim IT");
        t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, user.Id);
        var samePc = Subscribe(t, user.Id, "Edge · Windows", "10.0.0.5");
        var otherPc = Subscribe(t, user.Id, "Chrome · Windows", "10.0.0.9");
        var oldRow = Subscribe(t, user.Id, "Edge · Windows", null);
        Desktop(t, user.Id, "10.0.0.5", "192.168.1.5", DateTime.UtcNow.AddSeconds(-30));
        var msg = t.AddMessage(room.Id, sender.Id, "Halo");

        var (tr, sink) = await Chat(t, msg.Id);

        var sent = tr.Sent.Select(s => s.Id).ToHashSet();
        Assert.DoesNotContain(samePc.Id, sent);   // the Notifier shows it on that PC
        Assert.Contains(otherPc.Id, sent);        // a different PC: normal push
        Assert.DoesNotContain(oldRow.Id, sent);   // address unknown: stays paused, as before
        var toast = Assert.Single(sink.Sent);
        Assert.Equal(msg.Id, toast.MessageId);    // lets the Notifier tell this toast from the same message's @mention
    }

    [Fact]
    public async Task Notifier_stopped_means_normal_push_everywhere()
    {
        using var t = new TestDb();
        var sender = t.AddUser("S"); var user = t.AddUser("A");
        var room = t.AddRoom();
        t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, user.Id);
        var browser = Subscribe(t, user.Id, "Edge · Windows", "10.0.0.5");
        Desktop(t, user.Id, "10.0.0.5", "192.168.1.5", DateTime.UtcNow - NotifierDevice.OnlineWindow - TimeSpan.FromMinutes(1));
        var msg = t.AddMessage(room.Id, sender.Id, "x");

        var (tr, sink) = await Chat(t, msg.Id);

        Assert.Empty(sink.Sent);
        Assert.Contains(tr.Sent, s => s.Id == browser.Id);
    }
}
