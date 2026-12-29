using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Api.Notifications;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Meeting invites, reminders and "New passcode" write the passcode for invitees. Inside iPop they keep it; Web Push, the
/// Android app and the Notifier never carry it, in the text or in the link. Real hub and inbox endpoint on a loopback port.
public class PushMeetingNoticeTests
{
    private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/143.0";
    private const string Notifier = "iPopNotifier/1.9.0";

    private sealed class Outlets : IWebPushTransport, INativePushTransport
    {
        public List<string> Web { get; } = [];
        public List<PushPayload> Native { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Web.Add(json); return Task.FromResult(PushSendOutcome.Accepted); }
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, PushPayload payload, TimeSpan ttl, bool urgent, CancellationToken ct)
        { Native.Add(payload); return Task.FromResult(PushSendOutcome.Accepted); }
    }

    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    /// Signs every request in as the user in ?u= (id) and &n= (nik).
    private sealed class QueryAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var id = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, Request.Query["u"].ToString()), new("nik", Request.Query["n"].ToString())], "q");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "q")));
        }
    }

    private static async Task<WebApplication> HostAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddSignalR();
        b.Services.AddSingleton<INotificationRealtimeBroadcaster, NotificationBroadcaster>();
        foreach (var type in new[] { typeof(INotificationGatewayService), typeof(IPop.Application.Realtime.IRealtime), typeof(IPasswordHasher) })
            b.Services.AddSingleton(type, RemoteAuthHost.Noop.For(type));
        b.Services.AddAuthentication("q").AddScheme<AuthenticationSchemeOptions, QueryAuth>("q", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapNotificationGateway();
        app.MapHub<NotificationHub>("/hubs/notification").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private static async Task<(HubConnection Hub, Task<NotificationDeliveryState> First)> ConnectAsync(WebApplication app, User u, string? agent)
    {
        var hub = new HubConnectionBuilder().WithUrl($"{app.Urls.First()}/hubs/notification?u={u.Id}&n={u.Nik}", o =>
        {
            if (agent is not null) o.Headers["User-Agent"] = agent;
        }).Build();
        var got = new TaskCompletionSource<NotificationDeliveryState>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<NotificationDeliveryState>("notificationReceived", d => got.TrySetResult(d));
        await hub.StartAsync();
        return (hub, got.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("meeting.invited", "Meeting invite: Sync", "Sari invited you to \"Sync\" on 22 Dec, 10:00. Passcode: 483 920",
        "Sari invited you to \"Sync\" on 22 Dec, 10:00. No passcode needed to join.", "/calls?tab=scheduled&meeting=1")]
    [InlineData("meeting.reminder", "Meeting Reminder: Sync", "Meeting \"Sync\" starts at 22 Dec 2026 10:00. Passcode: 483 920",
        "Meeting \"Sync\" starts at 22 Dec 2026 10:00. No passcode needed to join.", "/calls?tab=scheduled&meeting=1&join=1")]
    [InlineData("meeting.updated", "New passcode: Sync", "Sari changed the passcode of \"Sync\". The old link no longer works. Passcode: 483 920",
        "Sari changed the passcode of \"Sync\". The old link no longer works. No passcode needed to join.", "/calls?tab=scheduled&meeting=1")]
    public async Task Invitees_see_the_passcode_in_iPop_but_no_push_carries_it(string type, string title, string stored, string pushed, string url)
    {
        using var t = new TestDb();
        var u = t.AddUser("B");
        t.SignIn(u.Id);
        var now = DateTime.UtcNow;
        foreach (var (endpoint, label) in new[] { ("https://fcm.googleapis.com/fcm/send/pc", "Chrome · macOS"), (NativePush.EndpointOf("tok"), NativePush.Label) })
            t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = u.Id, Endpoint = endpoint, P256dh = "p", Auth = "a",
                Label = label, CreatedAt = now, LastSeenAt = now });
        t.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = u.Id, DeviceKey = "pc-1", MachineName = "PC", FirstSeenAt = now, LastSeenAt = now });
        t.Db.SaveChanges();
        await using var app = await HostAsync(t);
        var (web, webGot) = await ConnectAsync(app, u, Browser);
        var (tray, trayGot) = await ConnectAsync(app, u, null);   // the installed app's hub client sends SignalR's own agent
        await using var _ = web; await using var __ = tray;

        var svc = new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance,
            app.Services.GetRequiredService<INotificationRealtimeBroadcaster>(), new PushQueue());
        await svc.PublishInternalAsync("meetings", type, title, stored, new NotificationTarget(UserId: u.Id), priority: "normal", targetUrl: url);
        var (inApp, desktop) = (await webGot, await trayGot);
        var o = new Outlets();
        await new PushDispatcher(t.Verify(), o, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, null, o)
            .ProcessAsync(DateTime.UtcNow, default);

        var push = JsonSerializer.Deserialize<PushPayload>(Assert.Single(o.Web), PushDispatcher.Json)!;
        Assert.Equal((title, pushed, url), (push.Title, push.Body, push.Url));
        Assert.Equal((title, pushed, url), (Assert.Single(o.Native).Title, o.Native[0].Body, o.Native[0].Url));
        Assert.Equal((title, pushed, url), (desktop.Title, desktop.Body, desktop.TargetUrl));
        Assert.Equal((title, stored, url), (inApp.Title, inApp.Body, inApp.TargetUrl));
        Assert.Equal(pushed, await InboxBodyAsync(app, u, Notifier));
        Assert.Equal(pushed, await InboxBodyAsync(app, u, null));
        Assert.Equal(stored, await InboxBodyAsync(app, u, Browser));
    }

    private static async Task<string> InboxBodyAsync(WebApplication app, User u, string? agent)
    {
        using var http = new HttpClient();
        if (agent is not null) http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", agent);
        var page = await http.GetFromJsonAsync<JsonElement>($"{app.Urls.First()}/api/notifications/v1/inbox?u={u.Id}&n={u.Nik}");
        return Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("body").GetString()!;
    }

    [Theory]
    [InlineData("passcode 483920", "passcode hidden")]
    [InlineData("Line capacity for January. Passcode: 483 920", "Line capacity for January. Passcode hidden")]   // a person's own, not our notice
    [InlineData("Sari invited you to \"Sync\" on 22 Dec, 10:00. No passcode needed to join.", "Sari invited you to \"Sync\" on 22 Dec, 10:00. No passcode needed to join.")]   // masked twice: server, then page
    [InlineData("The passcode is 483-920.", "The passcode hidden.")]
    [InlineData("Sync — Join us. Passcode: 48...", "Sync — Join us. Passcode hidden...")]   // cut by the caller
    [InlineData("Passcode: 483 9", "Passcode hidden")]
    [InlineData("*Passcode:* 483920", "Passcode hidden")]
    [InlineData("Passcode: *483 920*, see you", "Passcode hidden, see you")]
    [InlineData("_Passcode_: 483920", "Passcode hidden")]
    [InlineData("passcode (483920) ok", "passcode hidden ok")]
    [InlineData("(passcode 483920)", "(passcode hidden)")]
    [InlineData("Passcode: 483  920", "Passcode hidden")]
    [InlineData("passcode nya 483920 ya", "passcode hidden ya")]
    [InlineData("passcodenya 483920", "passcode hidden")]
    [InlineData("Join: Passcode: *48…", "Join: Passcode hidden…")]
    [InlineData("passcode (48", "passcode hidden")]
    [InlineData("passcode nya sudah diganti, 120 orang", "passcode nya sudah diganti, 120 orang")]
    [InlineData("Passcode is required. Call 483 920", "Passcode is required. Call 483 920")]
    [InlineData("The *passcode* (new) works for 20 people", "The *passcode* (new) works for 20 people")]
    [InlineData("Passcode 4839201 is not six digits", "Passcode 4839201 is not six digits")]
    [InlineData("*Total:* 483  920 (483920)", "*Total:* 483  920 (483920)")]
    [InlineData("Passcode changed by 3 people", "Passcode changed by 3 people")]
    [InlineData("Passcode: 5 tries left", "Passcode: 5 tries left")]
    [InlineData("Invoice 483 920", "Invoice 483 920")]
    public void Body_hides_a_written_passcode(string text, string expected) => Assert.Equal(expected, PasscodeMask.Body(text));

    [Theory]
    [InlineData("New passcode: 2026", "New passcode: 2026")]
    [InlineData("New passcode: Sync", "New passcode: Sync")]
    [InlineData("Zoom passcode: 483 920", "Zoom passcode hidden")]
    public void Title_hides_only_a_whole_passcode(string text, string expected) => Assert.Equal(expected, PasscodeMask.Title(text));

    [Theory]
    [InlineData("/calls/j/482193706#p=483920", "/calls/j/482193706")]
    [InlineData("https://ipop.example/Calls/J/482193706?x=1#p=483920", "https://ipop.example/Calls/J/482193706?x=1")]
    [InlineData("/login?returnUrl=%2Fcalls%2Fj%2F1%23p%3D483920", "/login?returnUrl=%2Fcalls%2Fj%2F1")]
    [InlineData("/login?returnUrl=%2Fnotes%23p%3D1", "/login?returnUrl=%2Fnotes%23p%3D1")]
    [InlineData("/tickets/1#messages", "/tickets/1#messages")]
    [InlineData(null, null)]
    public void Url_never_keeps_a_meeting_passcode(string? url, string? expected) => Assert.Equal(expected, PasscodeMask.Url(url));
}
