using System.Diagnostics;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Api.Notifications;
using IPop.Application.Auth;
using IPop.Application.News;
using IPop.Application.Notifications;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Search.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// A memo made through the API keeps its markup in the stored notification; every place shows the words only.
public class NotificationPlainTextTests
{
    [Theory]
    [InlineData("<p>Dear all,</p><p>The office closes at 3 pm.</p>", "Dear all,\nThe office closes at 3 pm.")]
    [InlineData("<div>One<br>Two<br/>Three</div>", "One\nTwo\nThree")]
    [InlineData("<ul><li>Helmet</li><li>Boots</li></ul>", "Helmet\nBoots")]
    [InlineData("<p>Tom &amp; Jerry&nbsp;said &quot;hi&quot; &#8211; ok</p>", "Tom & Jerry said \"hi\" – ok")]
    [InlineData("<p>pass<b>code</b> and im<span style=\"color:red\">port</span>ant</p>", "passcode and important")]
    [InlineData("<p>Write &lt;nama&gt; and a &lt; b</p>", "Write <nama> and a < b")]
    [InlineData("<p>Fill in <nama>, a < b</p>", "Fill in <nama>, a < b")]
    [InlineData("<p>A</p>\n\n<p>  B  </p>", "A\nB")]
    [InlineData("<!-- x > y --><style>p{color:red}</style><p>Hi</p><script>alert(1)</script>", "Hi")]
    [InlineData("<P CLASS=MsoNormal>Word<o:p></o:p></P>", "Word")]
    [InlineData("<table><tr><td>Day</td><td>Monday</td></tr><tr><td>Time</td><td>09.00</td></tr></table>", "Day: Monday\nTime: 09.00")]
    [InlineData("<p>Half <a href=\"https://exa...", "Half...")]
    [InlineData("<p>Half</p><stro...", "Half...")]
    [InlineData("<p>Half a&nb...", "Half a...")]
    [InlineData("<p>Join <a href=\"Meeting link now</a></p>", "Join Meeting link now")]
    [InlineData("<p></p>", "")]
    public void Markup_becomes_text(string stored, string shown) => Assert.Equal(shown, NotificationPlainText.Of("memo.published", stored));

    [Theory]
    [InlineData("a < b and c > d")]
    [InlineData("<nama> wajib diisi")]
    [InlineData("Dear <nama>, use <kode> <b and c>")]
    [InlineData("Press <b> to go on, <code> is required")]
    [InlineData("5<p && p>3")]
    [InlineData("x <- y, i <3 u, <")]
    [InlineData("Line one\n  Line two...")]
    [InlineData("R&D and Q&A...")]
    public void Text_with_a_less_than_sign_stays_whole(string text) => Assert.Equal(text, NotificationPlainText.Of("news.published", text));

    [Fact]
    public void Entities_without_markup_are_read() =>
        Assert.Equal("R&D: a < b", NotificationPlainText.Of("news.published", "R&amp;D: a &lt; b"));

    [Fact]
    public void Other_modules_keep_what_was_typed() =>
        Assert.Equal("<p>&amp;</p>", NotificationPlainText.Of("chat.message", "<p>&amp;</p>"));

    [Theory]
    [InlineData("<p>Passcode: <b>483</b><i>920</i></p>")]
    [InlineData("<p>pass<b>code</b>: 483920</p>")]
    [InlineData("<p>Pass&shy;code</p><p>483920</p>")]
    [InlineData("<p>Password:&nbsp;<span style=\"x:y\">48</span>3920</p>")]
    [InlineData("<table><tr><td>PIN</td><td>483920</td></tr></table>")]
    [InlineData("<table><tr><td>Password</td><td>4839<b>20</b></td></tr></table>")]
    [InlineData("<p>Join <a href=\"https://ipop.example/calls/j/482193706#p=483920\">here</a></p>")]
    [InlineData("<p>https://ipop.example/calls/j/48219<b>3706#p=483920</b></p>")]
    [InlineData("https://ipop.example/calls/j/482193706<b><i>#p=483920</i></b>")]
    [InlineData("<p><span>https://ipop.example/calls/j/482193706</span><span style=\"color: red\">#p=483920</span></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<b>#p=</b><i>483</i><u>920</u> now</p>")]
    [InlineData("https://ipop.example/login?returnUrl=%2Fcalls%2Fj%2F482193706<b><i>%23p%3D483920</i></b>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<font color=\"red\">#p=483920</font></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<a href=\"#\">#p=483920</a></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<code>#p=483920</code></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<small>#p=483920</small></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<s>#p=483920</s></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<sub>#p=483920</sub></p>")]
    [InlineData("<p>https://ipop.example/calls/j/482193706<sup>#p=483920</sup></p>")]
    public void Markup_never_hides_a_passcode_from_the_mask(string stored)
    {
        // As stored (links hidden first) and as rows from before that.
        foreach (var body in (string[])[stored, MeetingLinkMask.Hide(stored)])
        {
            var shown = PasscodeMask.Body(NotificationPlainText.Of("memo.published", body));
            Assert.DoesNotContain("920", shown);
            Assert.DoesNotContain("<", shown);
        }
    }

    [Fact]
    public void A_link_is_hidden_without_eating_the_words_after_it() =>
        Assert.Equal("Join here\nPasscode: 1", NotificationPlainText.Of("memo.published",
            MeetingLinkMask.Hide("<p>Join <a href=\"https://ipop.example/calls/j/482193706#p=483920\">here</a></p><p>Passcode: 1</p>")));

    [Theory]
    [InlineData("<")]
    [InlineData("<!--")]
    [InlineData("<p a=\"")]
    [InlineData("<style>")]
    [InlineData("<p a=b ")]
    [InlineData("<a href=\"Meeting link")]
    [InlineData("<b>")]
    [InlineData("/calls/j/<b><i>")]
    [InlineData("/calls/j/123<b><i>")]
    [InlineData("%2Fcalls%2Fj%2F1<b><i>")]
    public void Broken_markup_costs_no_more_than_its_length(string part)
    {
        var text = "<p>" + string.Concat(Enumerable.Repeat(part, 100_000 / part.Length));
        var watch = Stopwatch.StartNew();
        NotificationPlainText.Of("memo.published", MeetingLinkMask.Hide(text));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
    }

    private sealed class Outlets : IWebPushTransport, INativePushTransport, IDesktopToastSink
    {
        public List<PushPayload> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Sent.Add(JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!); return Task.FromResult(PushSendOutcome.Accepted); }
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, PushPayload payload, TimeSpan ttl, bool urgent, CancellationToken ct)
        { Sent.Add(payload); return Task.FromResult(PushSendOutcome.Accepted); }
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) { Sent.Add(payload); return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_row_stored_earlier_reads_as_text_everywhere_and_is_not_changed()
    {
        const string stored = "<p>Dear all &amp; guests,</p><p>pass<b>code</b>: 483920</p>";
        using var t = new TestDb();
        var me = t.AddUser("B");
        t.SignIn(me.Id);
        var now = DateTime.UtcNow;
        foreach (var (endpoint, label) in new[] { ("https://fcm.googleapis.com/fcm/send/pc", "Chrome · macOS"), (NativePush.EndpointOf("tok"), NativePush.Label) })
            t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = me.Id, Endpoint = endpoint, P256dh = "p", Auth = "a", Label = label, CreatedAt = now, LastSeenAt = now });
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = me.Id, DeviceKey = "pc-1", MachineName = "PC", FirstSeenAt = now, LastSeenAt = now });
        var client = new NotificationGatewayClient { Id = Guid.NewGuid(), ClientId = "news", SecretHash = "x", IsActive = true, CreatedAt = now };
        var req = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = "old", Priority = "normal", EventType = "memo.published",
            Title = "[Memo] R&amp;D", Body = stored, TargetUrl = $"/news/{Guid.NewGuid()}", Status = "delivered", AcceptedAt = now, CreatedAt = now, UpdatedAt = now };
        t.Db.AddRange(client, req, new NotificationDelivery { Id = Guid.NewGuid(), RequestId = req.Id, UserId = me.Id, Status = "delivered",
            Channel = "signalr", DeliveredAt = now, CreatedAt = now, UpdatedAt = now });
        t.Db.SaveChanges();
        using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "notif", req.Id, default, [me.Id]);
        var o = new Outlets();

        await new PushDispatcher(t.Verify(), o, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, o, o).ProcessAsync(DateTime.UtcNow, default);
        var row = Assert.Single((await NotificationGatewayEndpoints.ListInboxCore(t.Verify(), me.Id, null, null, 1, 20, default)).Items);
        var group = Assert.Single((await NotificationGatewayEndpoints.ListGroupsCore(t.Verify(), me.Id, null, null, null, null, null, null, null, default)).Result!.Items);
        var found = Assert.Single((await new NotificationsSearchProvider(t.Verify()).SearchAsync(new SearchQuery(me.Id, "guests", 1, 10), default)).Items);

        Assert.Equal(("[Memo] R&D", "Dear all & guests,\npasscode: 483920"), (row.Title, row.Body));
        Assert.Equal((row.Title, row.Body), (group.Latest.Title, group.Latest.Body));
        Assert.Equal(2, o.Sent.Count);   // Web Push and the Android app; the Notifier hears the hub (next test)
        Assert.All(o.Sent, p => Assert.Equal(("[Memo] R&D", "Dear all & guests,\npasscode hidden"), (p.Title, p.Body)));
        Assert.Equal("[Memo] R&D", found.Title);
        Assert.DoesNotContain("<", found.Snippet);
        Assert.Equal(stored, t.Verify().NotificationRequests.Single().Body);
    }

    private sealed class Hub : INotificationRealtimeBroadcaster
    {
        public List<NotificationDeliveryState> Sent { get; } = [];
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) { Sent.AddRange(deliveries); return Task.CompletedTask; }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    /// The pop-up in an open web tab and in the Notifier.
    [Fact]
    public async Task The_live_message_carries_text()
    {
        using var t = new TestDb();
        var me = t.AddUser("B");
        t.SignIn(me.Id);
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = me.Id, DeviceKey = "pc-1", MachineName = "PC", FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.SaveChanges();   // online: only then is there a live message
        var hub = new Hub();
        await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, hub)
            .PublishInternalAsync("news", "memo.published", "[Memo] R&amp;D", "<p>Fill in &lt;nama&gt;</p><p>today</p>", new NotificationTarget(UserIds: [me.Id]));
        var sent = Assert.Single(hub.Sent);
        Assert.Equal(("[Memo] R&D", "Fill in <nama>\ntoday"), (sent.Title, sent.Body));
    }

    [Fact]
    public void The_Notifier_reads_a_plain_memo_without_its_markup()
    {
        var memo = new NewsDetailDto(Guid.NewGuid(), "memo", "T", "<p>pass<b>code</b>: 483920</p><p>a &lt; b</p>", "published", Guid.NewGuid(), "HC", "", null, null, null,
            null, DateTime.UtcNow, false, null, false, [], [], false, 0, 1, DateTime.UtcNow, DateTime.UtcNow, null, BodyFormat: "plain");
        Assert.Equal("passcode hidden\na < b", OutsideNewsFilter.Hide(memo).Body);
    }
}
