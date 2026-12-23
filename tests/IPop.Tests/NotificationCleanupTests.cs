using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S1 + S2: a deleted message leaves "Message deleted" in the notifications, someone who may no longer open
/// the chat loses theirs, and toasts already on a screen close.
public class NotificationCleanupTests
{
    private const string Secret = "gaji Sari 12.500.000";

    private sealed class Transport : IWebPushTransport
    {
        public readonly List<(Guid User, PushPayload P, string? Topic)> Sent = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        { Sent.Add((sub.UserId, JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!, topic)); return Task.FromResult(PushSendOutcome.Accepted); }
        public IEnumerable<(Guid User, string Tag, Guid? Message)> Closes => Sent.Where(s => s.P.Kind == "close").Select(s => (s.User, s.P.Tag, s.P.MessageId));
    }

    private sealed class Desktop : IDesktopToastSink
    {
        public readonly List<(Guid User, Guid Room)> Read = [];
        public Task SendAsync(Guid userId, PushPayload payload, CancellationToken ct) => Task.CompletedTask;
        public Task ChatReadAsync(Guid userId, Guid roomId, CancellationToken ct) { Read.Add((userId, roomId)); return Task.CompletedTask; }
    }

    private sealed class NoBroadcast : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// Sam writes in "Line 2" to Bea and Cal, each with a browser and the Notifier online.
    private sealed class World : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Sam, Bea, Cal;
        public readonly ChatRoom Room;
        public readonly Transport Web = new();
        public readonly Desktop Pc = new();

        public World()
        {
            (Sam, Bea, Cal) = (T.AddUser("SAM"), T.AddUser("BEA"), T.AddUser("CAL"));
            Room = T.AddRoom("group", "Line 2");
            T.AddMember(Room.Id, Sam.Id, "owner"); T.AddMember(Room.Id, Bea.Id); T.AddMember(Room.Id, Cal.Id);
            var now = DateTime.UtcNow;
            foreach (var u in new[] { Bea, Cal })
            {
                T.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = u.Id, Endpoint = $"https://fcm.googleapis.com/fcm/send/{u.Nik}", P256dh = "k", Auth = "a", Label = "Chrome · macOS", CreatedAt = now, LastSeenAt = now });
                T.Db.AuthSessions.Add(new AuthSession { Id = Guid.NewGuid(), UserId = u.Id, RefreshTokenHash = u.Nik, CreatedAt = now, ExpiresAt = now.AddDays(90) });
                T.Db.NotifierDevices.Add(new NotifierDevice { Id = Guid.NewGuid(), UserId = u.Id, DeviceKey = u.Nik, MachineName = "PC", FirstSeenAt = now, LastSeenAt = now });
            }
            T.Db.SaveChanges();
        }

        public ChatService Chat => new(T.Verify());
        public Task Deliver() => new PushDispatcher(T.Verify(), Web, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, Pc).ProcessAsync(DateTime.UtcNow, default);

        /// A message with its push intent, like ChatNotifier; delivered unless told otherwise.
        public async Task<ChatMessage> Say(string text, bool deliver = true, DateTime? at = null)
        {
            var m = T.AddMessage(Room.Id, Sam.Id, text, at: at);
            await new PushQueue().EnqueueAsync(T.Verify(), "chat", m.Id, default);
            if (deliver) await Deliver();
            return m;
        }

        public Task Mention(ChatMessage m, User who) => new NotificationGateway(NullLogger<NotificationGateway>.Instance, T.Verify(), new NoBroadcast(), new PushQueue())
            .SendMentionNotificationAsync(who.Id, "Sam", "Line 2", m.Content, true, default, m.Id, Room.Id, Sam.Id);

        public List<(string Type, string Body)> Inbox(User u) => T.Verify().NotificationDeliveries.Where(d => d.UserId == u.Id)
            .Select(d => new { d.Request.EventType, d.Request.Body }).AsEnumerable().Select(x => (x.EventType, x.Body)).OrderBy(x => x).ToList();

        public void Dispose() => T.Dispose();
    }

    [Fact]
    public async Task Deleting_a_message_replaces_its_text_everywhere_and_closes_the_toasts()
    {
        using var w = new World();
        var m = await w.Say(Secret);
        await w.Mention(m, w.Bea);
        await w.Deliver();
        Assert.All(w.Inbox(w.Bea).Concat(w.Inbox(w.Cal)), n => Assert.Contains(Secret, n.Body));

        Assert.True((await w.Chat.DeleteMessageAsync(w.Sam.Id, m.Id, false, default)).Success);
        await w.Deliver();

        Assert.Equal([("chat.mention", "Message deleted"), ("chat.message", "Message deleted")], w.Inbox(w.Bea));
        Assert.Equal([("chat.message", "Message deleted")], w.Inbox(w.Cal));
        Assert.Equal(new[] { w.Bea.Id, w.Cal.Id }.Order(), w.Web.Closes.Select(c => c.User).Order());
        Assert.All(w.Web.Closes, c => Assert.Equal(($"chat:{w.Room.Id}", (Guid?)m.Id), (c.Tag, c.Message)));
        Assert.All(w.Web.Sent.Where(s => s.P.Kind == "close"), s => Assert.Null(s.Topic));    // must not replace a newer message still waiting
        Assert.Equal(new[] { w.Bea.Id, w.Cal.Id }.Order(), w.Pc.Read.Select(r => r.User).Order());
        // The mention's toast carries the message, so the worker can tell it from a newer one.
        Assert.Contains(w.Web.Sent, s => s.P.Title.Contains("mentioned") && s.P.MessageId == m.Id);
    }

    /// A device whose sign-in ended gets no new push (PushSessions), but what it still shows must go.
    [Fact]
    public async Task A_toast_on_a_signed_out_device_is_closed_too()
    {
        using var w = new World();
        var m = await w.Say(Secret);
        await w.T.Verify().AuthSessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow));
        var shown = w.Web.Sent.Count;
        await w.Chat.DeleteMessageAsync(w.Sam.Id, m.Id, false, default);
        await w.Say("after sign-out");
        Assert.Equal(["close", "close"], w.Web.Sent.Skip(shown).Select(s => s.P.Kind));
    }

    [Fact]
    public async Task A_newer_message_keeps_its_text_and_its_toast()
    {
        using var w = new World();
        var old = await w.Say(Secret, at: DateTime.UtcNow.AddMinutes(-30));
        await w.Say("newer");
        await w.Chat.DeleteMessageAsync(w.Sam.Id, old.Id, false, default);
        await w.Deliver();
        Assert.Equal([("chat.message", "Sam: newer".Replace("Sam", w.Sam.Name))], w.Inbox(w.Cal));
        Assert.All(w.Web.Closes, c => Assert.Equal(old.Id, c.Message));                      // sw.js closes only that message's toast
        Assert.Empty(w.Pc.Read);                                                               // the Notifier could only close the whole chat
    }

    [Fact]
    public async Task Pushes_still_waiting_are_never_sent_after_the_delete()
    {
        using var w = new World();
        var m = await w.Say(Secret, deliver: false);
        await w.Mention(m, w.Bea);
        await w.Chat.DeleteMessageAsync(w.Sam.Id, m.Id, false, default);
        await w.Deliver();
        Assert.Empty(w.Web.Sent);                                                              // nothing shown, so nothing to close either
        Assert.Equal([("chat.mention", "Message deleted")], w.Inbox(w.Bea));
        Assert.Empty(w.Inbox(w.Cal));
    }

    [Fact]
    public async Task An_emergency_is_found_by_its_message()
    {
        using var w = new World();
        var m = w.T.AddMessage(w.Room.Id, w.Sam.Id, Secret, type: "emergency");
        await new NotificationGateway(NullLogger<NotificationGateway>.Instance, w.T.Verify(), new NoBroadcast())
            .SendEmergencyNotificationAsync([w.Bea.Id, w.Cal.Id], "Sam", "Line 2", m.Content, default, w.Room.Id, w.Sam.Id, m.Id);
        await new PushQueue().EnqueueAsync(w.T.Verify(), "chat", m.Id, default);
        await w.Deliver();
        await w.Chat.DeleteMessageAsync(w.Sam.Id, m.Id, true, default);
        await w.Deliver();
        Assert.Equal([("chat.emergency", "Message deleted")], w.Inbox(w.Bea));
        Assert.Contains((w.Bea.Id, $"emergency:{m.Id:N}", (Guid?)null), w.Web.Closes);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("left")]
    public async Task Someone_out_of_the_chat_loses_its_notifications_and_toasts_the_others_keep_theirs(string how)
    {
        using var w = new World();
        var other = w.T.AddRoom("group", "Other");
        w.T.AddMember(other.Id, w.Sam.Id); w.T.AddMember(other.Id, w.Bea.Id);
        var elsewhere = w.T.AddMessage(other.Id, w.Sam.Id, "elsewhere");
        await new PushQueue().EnqueueAsync(w.T.Verify(), "chat", elsewhere.Id, default);
        var m = await w.Say(Secret);
        await w.Mention(m, w.Bea);
        await w.Deliver();

        Assert.True((how == "removed" ? await w.Chat.RemoveMemberAsync(w.Sam.Id, w.Room.Id, w.Bea.Id, default)
            : await w.Chat.LeaveGroupAsync(w.Bea.Id, w.Room.Id, default)).Success);
        await w.Deliver();

        Assert.Equal(["elsewhere"], w.Inbox(w.Bea).Select(n => n.Body[(n.Body.IndexOf(": ") + 2)..]));
        Assert.Contains(Secret, Assert.Single(w.Inbox(w.Cal)).Body);
        Assert.Equal([(w.Bea.Id, $"chat:{w.Room.Id}", (Guid?)null)], w.Web.Closes);
        Assert.Equal([(w.Bea.Id, w.Room.Id)], w.Pc.Read);
    }

    [Fact]
    public async Task Deleting_the_group_clears_it_for_everyone()
    {
        using var w = new World();
        await w.Say(Secret);
        Assert.True((await w.Chat.DeleteGroupForEveryoneAsync(w.Sam.Id, w.Room.Id, "Line 2", default)).Success);
        await w.Deliver();
        Assert.Empty(w.Inbox(w.Bea).Concat(w.Inbox(w.Cal)));
        Assert.Equal(2, w.Web.Closes.Count());
    }

    /// The real worker: a mention not sent yet when its message was deleted or the person was removed.
    [Theory]
    [InlineData("deleted", 0)]
    [InlineData("removed", 0)]
    [InlineData("nothing", 1)]
    public async Task The_mention_worker_skips_a_deleted_message_and_someone_removed(string what, int sent)
    {
        using var w = new World();
        var m = w.T.AddMessage(w.Room.Id, w.Sam.Id, Secret);
        w.T.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = m.Id, UserId = w.Bea.Id, CreatedAt = DateTime.UtcNow });
        if (what == "deleted") m.IsDeleted = true;
        if (what == "removed") w.T.Db.ChatRoomMembers.Single(x => x.UserId == w.Bea.Id).LeftAt = DateTime.UtcNow;
        w.T.Db.SaveChanges();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = new ServiceCollection().AddScoped(_ =>
        {
            var db = w.T.Verify();
            db.SavedChanges += (_, _) => { if (db.ChangeTracker.Entries<ChatMention>().Any(e => e.Entity.NotifiedAt != null)) done.TrySetResult(); };
            return db;
        }).AddScoped<INotificationGateway>(sp => new NotificationGateway(NullLogger<NotificationGateway>.Instance, sp.GetRequiredService<Infrastructure.Persistence.IPopDbContext>(), new NoBroadcast())).BuildServiceProvider();
        using var worker = new ChatMentionNotifyWorker(services.GetRequiredService<IServiceScopeFactory>());
        await worker.StartAsync(default);
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(30)); } finally { await worker.StopAsync(default); }
        Assert.Equal(sent, w.Inbox(w.Bea).Count);
    }

    /// The contract for the other modules: publish with a key made from the source, clean up with the same key.
    [Fact]
    public async Task Any_module_can_replace_or_remove_by_its_own_key_and_link()
    {
        using var w = new World();
        NotificationGatewayService Svc() => new(w.T.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, new NoBroadcast(), new PushQueue(), realtime: null);
        var (comment, other, note) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var (id, u) in new[] { (comment, w.Bea), (comment, w.Cal), (other, w.Bea) })
            await Svc().PublishInternalAsync("notes", "note.comment", "New comment", Secret, new NotificationTarget(UserId: u.Id), actorUserId: null, idempotencyKey: $"comment-{id:N}-{u.Id:N}", targetUrl: $"/notes/{note}?c={id}");
        await w.Deliver();

        var db = w.T.Verify();
        var people = await NotificationCleanup.StageMessageDeletedAsync(db, "notes", $"comment-{comment:N}", default);
        await TargetNotifications.SaveSkippingDeletedAsync(db, default);
        await w.Deliver();
        Assert.Equal(new[] { w.Bea.Id, w.Cal.Id }.Order(), people.Order());
        Assert.Equal([("note.comment", Secret), ("note.comment", "Message deleted")], w.Inbox(w.Bea));
        Assert.Equal(2, w.Web.Closes.Count());
        Assert.All(w.Web.Closes, c => Assert.StartsWith("notif:", c.Tag));

        db = w.T.Verify();
        Assert.Equal(2, await TargetNotifications.StageRemoveForUserAsync(db, w.Bea.Id, "note.", $"/notes/{note}", default));
        await TargetNotifications.SaveSkippingDeletedAsync(db, default);
        await w.Deliver();
        Assert.Empty(w.Inbox(w.Bea));
        Assert.Single(w.Inbox(w.Cal));
    }

    [Theory]
    [InlineData("/calendar?event=E1&date=2026-12-24", 1)]
    [InlineData("/calendar?event=E1", 1)]
    [InlineData("/calendar?event=E12&date=2026-12-24", 0)]
    [InlineData("/calendar", 0)]
    public async Task A_target_that_is_a_query_matches_with_and_without_more_of_it(string link, int removed)
    {
        using var w = new World();
        await new NotificationGatewayService(w.T.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, new NoBroadcast())
            .PublishInternalAsync("meetings", "meeting.invited", "Invite", "B", new NotificationTarget(UserId: w.Bea.Id), targetUrl: link);
        Assert.Equal(removed, await TargetNotifications.StageRemoveForUserAsync(w.T.Verify(), w.Bea.Id, "meeting.", "/calendar?event=E1", default));
    }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    /// S4: the Notifier reads chat through the chat API. In iPop the message stays as written.
    [Fact]
    public async Task The_chat_API_hides_passcodes_from_the_Notifier_only()
    {
        using var w = new ChatNikPrivacyWorld();
        var m = w.T.AddMessage(w.Group.Id, w.Ra.Id, "Password: aB3xY9");
        var reply = w.T.AddMessage(w.Group.Id, w.Bu.Id, "thanks"); reply.ReplyToId = m.Id; w.T.Db.SaveChanges();
        var (app, http) = await w.StartAsync();
        try
        {
            async Task<string> Get(string path, string agent)
            {
                var req = new HttpRequestMessage(HttpMethod.Get, "/api/chat/rooms" + path);
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                req.Headers.Add("X-Test-Nik", ChatNikPrivacyWorld.MeNik);
                var res = await http.SendAsync(req);
                res.EnsureSuccessStatusCode();
                return await res.Content.ReadAsStringAsync();
            }
            var messages = $"/{w.Group.Id}/messages?page=1&pageSize=20";
            Assert.Contains("aB3xY9", await Get(messages, "Mozilla/5.0"));
            var outside = await Get(messages, "iPopNotifier/1.9");
            Assert.DoesNotContain("aB3xY9", outside);                                         // neither the message nor the quote in the reply
            Assert.Contains("Password hidden", outside);
            Assert.Contains("Question", outside);                                              // poll cards still arrive whole
            Assert.True(JsonDocument.Parse(outside).RootElement.GetProperty("items").GetArrayLength() > 5);
        }
        finally { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
}
