using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Auth;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Snooze on the popup of a LIVE chat toast, against the real endpoint map (loopback) and the real chat push job:
/// the toast carries no request id, so the id the Notifier makes up is unknown to the server (404); the popup has to
/// use the conversation's inbox row (tests/notifier-popup-live-snooze.test.cjs covers that lookup).
public class NotifierLiveChatSnoozeTests
{
    private sealed class NoTransport : IWebPushTransport
    {
        public bool IsConfigured => false;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
            => Task.FromResult(PushSendOutcome.Accepted);
    }

    private sealed class Sink : IDesktopToastSink
    {
        public List<PushPayload> Sent { get; } = [];
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) { Sent.Add(payload); return Task.CompletedTask; }
    }

    [Fact]
    public async Task MadeUpCardId_Is404_AndTheConversationsInboxRowCanBeSnoozed()
    {
        using var t = new TestDb();
        var sender = t.AddUser("1"); var me = t.AddUser("2");
        var room = t.AddRoom("dm");
        t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, me.Id);
        t.Db.NotifierDevices.Add(new NotifierDevice
        {
            Id = Guid.NewGuid(), UserId = me.Id, DeviceKey = "pc-live-snooze", MachineName = "PC",
            FirstSeenAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow,
        });
        t.Db.SaveChanges();

        var sink = new Sink();
        async Task Chat(string text)
        {
            var id = t.AddMessage(room.Id, sender.Id, text).Id;
            await using (var db = t.Verify()) await new PushQueue().EnqueueAsync(db, "chat", id, default);
            await using var db2 = t.Verify();
            await new PushDispatcher(db2, new NoTransport(), new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, sink)
                .ProcessAsync(DateTime.UtcNow, default);
        }

        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(t.Options));
        b.Services.AddSingleton<IPop.Application.Auth.IPasswordHasher, Argon2PasswordHasher>();
        foreach (var type in new[] { typeof(INotificationGatewayService), typeof(IRealtime) })
            b.Services.AddSingleton(type, RemoteAuthHost.Noop.For(type));
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, RemoteAuthHost.TestAuth>("test", _ => { });
        b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));
        await using var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapNotificationGateway();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        http.DefaultRequestHeaders.Add("X-Test-Nik", "2");

        Task<HttpResponseMessage> Snooze(Guid id) =>
            http.PostAsJsonAsync($"/api/notifications/v1/notifications/{id}/snooze", new { until = DateTime.UtcNow.AddHours(1) });
        async Task<List<JsonElement>> Rows(string status) =>
            (await http.GetFromJsonAsync<JsonElement>($"/api/notifications/v1/inbox?page=1&pageSize=100&type=chat&status={status}&summary=false"))
                .GetProperty("items").EnumerateArray().ToList();

        await Chat("Bisa cek sekarang?");
        var toast = Assert.Single(sink.Sent);

        // The id NotifierApp.ChatNoticeId gives the card: no notification has it.
        var card = new Guid(MD5.HashData(Encoding.UTF8.GetBytes("chat|" + toast.Tag + "|" + toast.Url)));
        Assert.Equal(HttpStatusCode.NotFound, (await Snooze(card)).StatusCode);

        // What the popup looks for: the row of the same kind that opens the same conversation.
        var row = Assert.Single(await Rows("unread"), r => r.GetProperty("eventType").GetString() == "chat.message"
            && r.GetProperty("targetUrl").GetString() == toast.Url);
        var rowId = row.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Snooze(rowId)).StatusCode);
        Assert.Empty(await Rows("unread"));

        // A new message doesn't end the snooze of that row: the popup of that message finds it among the snoozed.
        await Chat("Halo?");
        Assert.Empty(await Rows("unread"));
        Assert.Equal(rowId, Assert.Single(await Rows("snoozed")).GetProperty("id").GetGuid());

        await app.StopAsync();
    }
}
