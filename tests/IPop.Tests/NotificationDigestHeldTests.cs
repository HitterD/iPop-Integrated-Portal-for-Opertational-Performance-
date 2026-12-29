using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Notifier.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// What was held back without a mark is in the 08:00/13:00 summary too: @mentions in chat, other modules while Busy, and
/// thread replies. The pop-up rules themselves stay as they were.
public sealed class NotificationDigestHeldTests : IDisposable
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Live : INotificationRealtimeBroadcaster
    {
        public List<NotificationDeliveryState> Sent { get; } = [];
        public List<NotificationDigest> Digests { get; } = [];
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) { Sent.AddRange(deliveries); return Task.CompletedTask; }
        public Task DigestAsync(Guid userId, NotificationDigest digest, CancellationToken ct = default) { Digests.Add(digest); return Task.CompletedTask; }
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

    private readonly TestDb t = new();
    private readonly User me, rina;
    private readonly ChatRoom room;
    private readonly Live live = new();
    private readonly Transport push = new();

    public NotificationDigestHeldTests()
    {
        (me, rina) = (t.AddUser("1"), t.AddUser("2"));
        me.PresenceLastSeenAt = DateTime.UtcNow;
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = me.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/x", P256dh = "p", Auth = "a", Label = "Chrome · Windows", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        t.SignIn(me.Id);
        room = t.AddRoom("group", "Plant");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, rina.Id);
    }

    public void Dispose() => t.Dispose();

    private void Prefs(Action<NotificationPreference> set)
    {
        using var db = t.Verify();
        set(NotificationPreferenceRows.GetOrAddAsync(db, me.Id, default).GetAwaiter().GetResult());
        db.SaveChanges();
    }

    private void QuietHours(bool on = true, bool allowImportant = false) =>
        Prefs(p => (p.QuietHoursEnabled, p.QuietStart, p.QuietEnd, p.AllowImportant) = (on, "00:00", "23:59", allowImportant));
    private void Busy(bool on = true) => t.Verify().Users.Where(u => u.Id == me.Id).ExecuteUpdate(s => s.SetProperty(u => u.PresenceManualStatus, on ? "busy" : null));

    private Task Work() => new PushDispatcher(t.Verify(), push, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance).ProcessAsync(DateTime.UtcNow, default);

    private async Task<ChatMessage> Mention(ChatMessage? parent = null)
    {
        var m = t.AddMessage(room.Id, rina.Id, "@User 1 look");
        m.ThreadParentId = parent?.Id;
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = m.Id, UserId = me.Id, CreatedAt = m.CreatedAt, NotifiedAt = m.CreatedAt });
        t.Db.SaveChanges();
        await new NotificationGateway(NullLogger<NotificationGateway>.Instance, t.Verify(), live, new PushQueue())
            .SendMentionNotificationAsync(me.Id, "Rina", "Plant", "look", true, default, m.Id, room.Id, rina.Id);
        await new PushQueue().EnqueueAsync(t.Verify(), "chat", m.Id, default);
        await Work();
        return m;
    }

    private async Task<ChatMessage> Reply(ChatMessage parent, string text = "done", string type = "text")
    {
        var m = t.AddMessage(room.Id, rina.Id, text, type);
        m.ThreadParentId = parent.Id;
        t.Db.SaveChanges();
        await new PushQueue().EnqueueAsync(t.Verify(), "chat", m.Id, default);
        await Work();
        return m;
    }

    private async Task Publish(string evt, string url, NotificationTag[]? tags = null)
    {
        Assert.True((await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, live, new PushQueue())
            .PublishInternalAsync("x", evt, "T", "text", new NotificationTarget(UserId: me.Id), new NotificationMeta(tags), rina.Id, null, "normal", url)).Success);
        await Work();
    }

    /// Everything so far came in on a working day before 08:00 or 13:00; the person is free again. "" = no summary.
    private async Task<string> Summary()
    {
        QuietHours(on: false); Busy(on: false);
        var slot = DateTime.UtcNow.Date.AddDays(1).AddHours(1);   // 08:00 in Jakarta
        while (slot.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) slot = slot.AddDays(1);
        live.Digests.Clear();
        await NotificationDigestWorker.RunAsync(t.Verify(), live, new PushQueue(), slot, NullLogger.Instance, default);
        return live.Digests.SingleOrDefault()?.Body ?? "";
    }

    private Task<List<NotificationGatewayEndpoints.InboxItemRow>> Inbox() => Task.Run(async () =>
        (await NotificationGatewayEndpoints.ListInboxCore(t.Verify(), me.Id, null, null, 1, 50, default)).Items.ToList());

    // ── 1. @mention in chat ──

    [Theory]
    [InlineData("quiet_hours")]
    [InlineData("busy")]
    public async Task Mention_HeldBack_IsInTheSummaryOnce(string why)
    {
        if (why == "busy") Busy(); else QuietHours();
        await Mention();
        Assert.Empty(push.Sent);
        Assert.Equal("Mentions 1", await Summary());
        Assert.Equal("", await Summary());
    }

    /// The Notifier pops up whatever has no quietReason, live and after being offline. The owner decides whether that changes: until
    /// then the mark must not reach it.
    [Fact]
    public async Task Mention_InQuietHours_StillPopsUpInTheNotifier()
    {
        QuietHours();
        await Mention();
        var state = Assert.Single(live.Sent);
        Assert.False(QuietRules.NoPopup(state.QuietReason, state.Level, state.Tags));
        var row = Assert.Single(await Inbox());
        Assert.False(QuietRules.NoCatchUp(row.QuietReason, row.Level, row.Tags, row.EventType, row.Priority));
        Assert.Equal("quiet_hours", row.PushHeld);
    }

    [Fact]
    public async Task Mention_ThatPoppedUp_OrIsMuted_IsNotInTheSummary()
    {
        await Mention();
        QuietHours(allowImportant: true);   // important ones get through
        await Mention();
        Assert.Equal(2, push.Sent.Count);
        Prefs(p => (p.MutedTypes, p.AllowImportant) = ("mention", false));
        await Mention();
        Prefs(p => p.MutedTypes = "");
        Assert.Equal("", await Summary());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mention_ReadInTheChat_IsNotInTheSummary(bool inThread)
    {
        Busy();
        var m = await Mention(inThread ? t.AddMessage(room.Id, rina.Id, "parent") : null);
        if (inThread) await ChatMentionNeeds.MarkThreadReadAsync(t.Verify(), null, me.Id, room.Id, m.ThreadParentId!.Value, m.CreatedAt, null);
        else t.AddSettings(me.Id, room.Id, s => s.LastReadMessageAt = m.CreatedAt);
        Assert.Equal("", await Summary());
        // The Notifier recounts a summary that had to wait from the inbox: there the line stays unread.
        var row = Assert.Single(await Inbox());
        Assert.Equal((false, null, null), (row.IsRead, row.PushHeld, row.QuietReason));
    }

    [Fact]
    public async Task Inbox_LeavesPushHeldOut_OnlyForTheMentionThatWasRead()
    {
        Busy();
        var read = await Mention();
        t.AddSettings(me.Id, room.Id, s => s.LastReadMessageAt = read.CreatedAt);
        var unread = await Mention();
        await Publish("ticket.assigned", "/tickets/" + Guid.NewGuid());
        var rows = await Inbox();
        Assert.Null(rows.Single(r => r.TargetUrl!.EndsWith(read.Id.ToString())).PushHeld);
        Assert.Equal("busy", rows.Single(r => r.TargetUrl!.EndsWith(unread.Id.ToString())).PushHeld);
        Assert.Equal("busy", rows.Single(r => r.EventType == "ticket.assigned").PushHeld);
        Assert.Equal("Mentions 1 · iDesk 1", await Summary());
    }

    // ── 2. Other modules while Busy ──

    [Fact]
    public async Task Modules_WhileBusy_AreInTheSummary_AndStillGoOutLive()
    {
        Busy();
        await Publish("ticket.assigned", "/tickets/" + Guid.NewGuid());
        await Publish("mail.new", "/mail?mailId=" + Guid.NewGuid());
        await Publish("mail.new", "/mail?mailId=" + Guid.NewGuid(), [NotificationTag.Urgent]);   // "busy" as before
        await Publish("mail.new", "/mail?mailId=" + Guid.NewGuid(), [NotificationTag.Info]);     // never counted
        Assert.Empty(push.Sent);
        Assert.Equal(2, live.Sent.Count);
        Assert.All(live.Sent, s => Assert.Null(s.QuietReason));   // the app holds it and shows it afterwards
        Assert.Equal("Mail 2 · iDesk 1", await Summary());
    }

    [Fact]
    public async Task Modules_WhileBusy_ReadOrMuted_AreNotInTheSummary()
    {
        Prefs(p => p.MutedTypes = "tickets");
        Busy();
        await Publish("ticket.assigned", "/tickets/" + Guid.NewGuid());
        await Publish("mail.new", "/mail?mailId=" + Guid.NewGuid());
        await t.Verify().NotificationDeliveries.Where(d => d.Request.EventType == "mail.new").ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "read"));
        Prefs(p => p.MutedTypes = "");
        Assert.Equal("", await Summary());
    }

    // ── 3. Thread replies ──

    [Theory]
    [InlineData("quiet_hours")]
    [InlineData("busy")]
    [InlineData("important_only")]
    public async Task ThreadReplies_HeldBack_AreOneLineAndOneInTheSummary(string why)
    {
        if (why == "busy") Busy(); else if (why == "quiet_hours") QuietHours(); else Prefs(p => p.ImportantOnly = true);
        var parent = t.AddMessage(room.Id, rina.Id, "parent");
        await Reply(parent, "one");
        var last = await Reply(parent, "two");
        Assert.Empty(push.Sent);
        var row = Assert.Single(await Inbox());
        Assert.Equal((why, "Plant", "User 2 replied in a thread: two", $"/chat/{room.Id}?jump={last.Id}"), (row.QuietReason, row.Title, row.Body, row.TargetUrl));
        Assert.Equal("Chat 1", await Summary());
        Assert.Equal("", await Summary());
    }

    [Fact]
    public async Task ThreadReplies_ThatPoppedUp_OrAreMuted_GetNoLine()
    {
        var parent = t.AddMessage(room.Id, rina.Id, "parent");
        await Reply(parent);
        Assert.Single(push.Sent);
        Busy();
        await Reply(parent, "help", "emergency");   // breaks through, as before
        Assert.Equal(2, push.Sent.Count);
        Prefs(p => p.MutedTypes = "chat");
        await Reply(parent);
        Prefs(p => p.MutedTypes = "");
        t.AddSettings(me.Id, room.Id, s => s.IsMuted = true);
        await Reply(parent);
        Assert.Empty(await Inbox());
    }

    [Fact]
    public async Task ThreadReply_WithAMention_CountsOnce()
    {
        Busy();
        await Mention(t.AddMessage(room.Id, rina.Id, "parent"));
        Assert.Equal("Mentions 1", await Summary());
    }

    [Fact]
    public async Task ThreadReplies_Read_AreNotInTheSummary_UntilANewerOneComes()
    {
        Busy();
        var parent = t.AddMessage(room.Id, rina.Id, "parent");
        var first = await Reply(parent);
        Assert.True(await ChatMentionNeeds.MarkThreadReadAsync(t.Verify(), null, me.Id, room.Id, parent.Id, first.CreatedAt, null));
        Assert.True((await Inbox()).Single().IsRead);
        Assert.Equal("", await Summary());

        Busy();
        await Reply(parent);
        Assert.False((await Inbox()).Single().IsRead);
        Assert.Equal("Chat 1", await Summary());
    }

    /// The open thread reports "read" before the push worker gets to the reply.
    [Fact]
    public async Task ThreadReply_ReadBeforeTheWorkerRuns_GetsNoLine()
    {
        Busy();
        var parent = t.AddMessage(room.Id, rina.Id, "parent");
        await ChatMentionNeeds.MarkThreadReadAsync(t.Verify(), null, me.Id, room.Id, parent.Id, DateTime.UtcNow.AddSeconds(5), null);
        await Reply(parent);
        Assert.Empty(await Inbox());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThreadReply_InAChatThatWasClearedOrDeleted_IsNotInTheSummary(bool clear)
    {
        Busy();
        await Reply(t.AddMessage(room.Id, rina.Id, "parent"));
        var chat = new ChatService(t.Verify());
        Assert.True((clear ? await chat.ClearRoomHistoryAsync(me.Id, room.Id, default) : await chat.DeleteRoomForMeAsync(me.Id, room.Id, default)).Success);
        Assert.True((await Inbox()).Single().IsRead);
        Assert.Equal("", await Summary());
    }

    [Fact]
    public async Task ThreadReply_TheRoomReadPastIt_ReadsTheLine_AndADeletedReplyLosesItsText()
    {
        Busy();
        var parent = t.AddMessage(room.Id, rina.Id, "parent");
        var reply = await Reply(parent, "secret");
        await using (var db = t.Verify())
        {
            await ChatNotificationCleanup.StageMessageDeletedAsync(db, reply, default);
            await db.SaveChangesAsync();
        }
        Assert.Equal(NotificationCleanup.DeletedText, (await Inbox()).Single().Body);
        t.AddSettings(me.Id, room.Id, s => s.LastReadMessageAt = reply.CreatedAt);
        Assert.True(await ChatHistoryNotifications.SyncAfterReadAsync(t.Verify(), me.Id, room.Id, default));
        Assert.True((await Inbox()).Single().IsRead);
    }
}
