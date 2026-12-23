using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// A meeting link carries its passcode in the fragment (/calls/j/{id}#p={passcode}). Notifications leave iPop through outside
/// push services, so every text on its way to Web Push, the Android app or the Notifier says "Meeting link" instead.
public class PushMeetingPasscodeTests
{
    private const string Passcode = "483920";
    private const string Link = "https://ipop.example/calls/j/482193706#p=" + Passcode;

    private sealed class Outlets : IWebPushTransport, INativePushTransport, IDesktopToastSink, INotificationRealtimeBroadcaster
    {
        public List<string> Web { get; } = [];
        public List<PushPayload> Native { get; } = [];
        public List<PushPayload> Desktop { get; } = [];
        public List<NotificationDeliveryState> Hub { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Web.Add(json); return Task.FromResult(PushSendOutcome.Accepted); }
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, PushPayload payload, TimeSpan ttl, bool urgent, CancellationToken ct)
        { Native.Add(payload); return Task.FromResult(PushSendOutcome.Accepted); }
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) { Desktop.Add(payload); return Task.CompletedTask; }
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default)
        { Hub.AddRange(deliveries); return Task.CompletedTask; }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    /// A sender and a recipient with a PC browser, the Android app and the Notifier online.
    private static (User Sender, User To, ChatRoom Room) World(TestDb t)
    {
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var room = t.AddRoom("group", "Team");
        t.AddMember(room.Id, a.Id); t.AddMember(room.Id, b.Id);
        t.SignIn(b.Id);
        var now = DateTime.UtcNow;
        foreach (var (endpoint, label) in new[] { ("https://fcm.googleapis.com/fcm/send/pc", "Chrome · macOS"), (NativePush.EndpointOf("tok"), NativePush.Label) })
            t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = b.Id, Endpoint = endpoint, P256dh = "p", Auth = "a",
                Label = label, CreatedAt = now, LastSeenAt = now });
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = b.Id, DeviceKey = "pc-1", MachineName = "PC", FirstSeenAt = now, LastSeenAt = now });
        t.Db.SaveChanges();
        return (a, b, room);
    }

    private static Task Dispatch(TestDb t, Outlets o) =>
        new PushDispatcher(t.Verify(), o, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, o, o)
            .ProcessAsync(DateTime.UtcNow, default);

    private static string WebBody(Outlets o) => JsonSerializer.Deserialize<PushPayload>(Assert.Single(o.Web), PushDispatcher.Json)!.Body;

    [Theory]
    [InlineData("Join " + Link + " now", "Join Meeting link now")]
    [InlineData("Join /calls/j/482193706#p=483920", "Join Meeting link")]
    [InlineData("HTTPS://IPOP.EXAMPLE/Calls/J/482193706/?x=1#a=1&p=483920", "Meeting link")]
    [InlineData("ipop.example:8443/calls/j/482193706#p=483920", "Meeting link")]
    [InlineData("(" + Link + "), then lunch.", "(Meeting link), then lunch.")]
    [InlineData(Link + "\n" + Link, "Meeting link\nMeeting link")]
    [InlineData("see https://ipop.example/calls/j/482193706#p=48", "see Meeting link")]     // cut by the caller, inside the passcode
    [InlineData("see https://ipop.example/calls/j/482193706#p=48…", "see Meeting link…")]
    [InlineData("https://ipop.example/calls?tab=rooms and /notes#p=1", "https://ipop.example/calls?tab=rooms and /notes#p=1")]
    [InlineData("open /login?returnUrl=%2Fcalls%2Fj%2F1%23p%3D483920 now", "open Meeting link now")]
    [InlineData("(https://ipop.example/login?returnUrl=%2fcalls%2fj%2f482193706%23p%3d483920).", "(Meeting link).")]
    [InlineData("/login?returnUrl=%252Fcalls%252Fj%252F1%2523p%253D48", "Meeting link")]                 // encoded twice, cut
    [InlineData("/login?returnUrl=%2Fcalls%3Ftab%3Drooms and 50%2Fcalls", "/login?returnUrl=%2Fcalls%3Ftab%3Drooms and 50%2Fcalls")]
    [InlineData("Halo semua", "Halo semua")]
    [InlineData(null, "")]
    public void Hide_replaces_the_whole_meeting_link(string? text, string expected) => Assert.Equal(expected, MeetingLinkMask.Hide(text));

    [Theory]
    [InlineData("text")]
    [InlineData("emergency")]
    public async Task Chat_message_reaches_every_outlet_without_the_passcode_and_stays_as_typed(string type)
    {
        using var t = new TestDb();
        var (a, _, room) = World(t);
        var msg = t.AddMessage(room.Id, a.Id, "Join " + Link);
        t.Db.ChatMessages.Single(m => m.Id == msg.Id).Type = type;
        t.Db.SaveChanges();
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "chat", msg.Id, default);
        var o = new Outlets();

        await Dispatch(t, o);

        Assert.Equal("Join Meeting link", WebBody(o));
        Assert.Equal("Join Meeting link", Assert.Single(o.Native).Body);
        Assert.Equal("Join Meeting link", Assert.Single(o.Desktop).Body);
        if (type == "text") Assert.Equal("User A: Join Meeting link", t.Verify().NotificationRequests.Single(r => r.EventType == "chat.message").Body);
        Assert.Equal("Join " + Link, t.Verify().ChatMessages.Single().Content);
    }

    [Fact]
    public void Chat_preview_hides_the_link_before_cutting_the_text()
    {
        // The 120-character cut would land inside the passcode.
        var lead = new string('x', 120 - Link.Length + 2) + " ";
        Assert.Equal(lead + "Meeting link", PushDispatcher.ChatPreview(lead + Link, 0));
        Assert.Equal(120, PushDispatcher.ChatPreview(new string('y', 300), 0).Length);
    }

    [Fact]
    public async Task Mention_and_emergency_alerts_have_no_passcode()
    {
        using var t = new TestDb();
        var (a, b, room) = World(t);
        var o = new Outlets();
        var gateway = new NotificationGateway(NullLogger<NotificationGateway>.Instance, t.Verify(), o, new PushQueue());

        await gateway.SendMentionNotificationAsync(b.Id, a.Name, "Team", "@B " + Link, true, default, Guid.NewGuid(), room.Id, a.Id);
        await gateway.SendEmergencyNotificationAsync([b.Id], a.Name, "Team", "Now " + Link, default, room.Id, a.Id);
        await Dispatch(t, o);

        Assert.Equal(["@B Meeting link", "Now Meeting link"], o.Hub.Select(h => h.Body));
        Assert.Equal(["@B Meeting link", "Now Meeting link"], t.Verify().NotificationRequests.Select(r => r.Body).ToList().Order());
        Assert.Equal("@B Meeting link", WebBody(o));
        Assert.Equal("@B Meeting link", Assert.Single(o.Native).Body);
    }

    [Fact]
    public async Task Module_notifications_have_no_passcode()
    {
        using var t = new TestDb();
        var (_, b, _) = World(t);
        var o = new Outlets();
        var svc = new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, o, new PushQueue());

        await svc.PublishInternalAsync("tickets", "ticket.message_created", "Re: " + Link, "Ann: " + Link, new NotificationTarget(UserId: b.Id));
        await Dispatch(t, o);

        var hub = Assert.Single(o.Hub);
        Assert.Equal(("Re: Meeting link", "Ann: Meeting link"), (hub.Title, hub.Body));
        Assert.DoesNotContain(Passcode, Assert.Single(o.Web));
        Assert.Equal("Ann: Meeting link", Assert.Single(o.Native).Body);
    }

    /// Rows written before this change still hold the link: a push retry and the Notifier's inbox sync must hide it too.
    [Fact]
    public async Task Rows_stored_earlier_are_hidden_when_pushed_or_listed()
    {
        using var t = new TestDb();
        var (_, b, _) = World(t);
        var now = DateTime.UtcNow;
        var client = new NotificationGatewayClient { Id = Guid.NewGuid(), ClientId = "tickets", SecretHash = "x", IsActive = true, CreatedAt = now };
        var req = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = "old", Priority = "normal",
            EventType = "ticket.message_created", Title = "Old " + Link, Body = "Old " + Link, Status = "delivered", AcceptedAt = now, CreatedAt = now, UpdatedAt = now };
        t.Db.AddRange(client, req, new NotificationDelivery { Id = Guid.NewGuid(), RequestId = req.Id, UserId = b.Id, Status = "delivered",
            Channel = "signalr", DeliveredAt = now, CreatedAt = now, UpdatedAt = now });
        t.Db.SaveChanges();
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "notif", req.Id, default, [b.Id]);
        var o = new Outlets();

        await Dispatch(t, o);
        var row = Assert.Single((await NotificationGatewayEndpoints.ListInboxCore(t.Verify(), b.Id, null, null, 1, 20, default)).Items);

        Assert.DoesNotContain(Passcode, Assert.Single(o.Web));
        Assert.Equal(("Old Meeting link", "Old Meeting link"), (Assert.Single(o.Native).Title, o.Native[0].Body));
        Assert.Equal(("Old Meeting link", "Old Meeting link"), (row.Title, row.Body));
    }
}
