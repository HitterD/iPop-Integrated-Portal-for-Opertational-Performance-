using System.Reflection;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Badges;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Api.Endpoints.NotificationGatewayEndpoints;

namespace IPop.Tests;

/// What a tag, Important only, a sender rule and Hide content do to pop-ups and pushes (contract N3).
public sealed class NotificationEffectsTests : IDisposable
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

    private sealed class Transport : IWebPushTransport
    {
        public List<(Guid User, PushPayload Payload, bool Urgent)> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            Sent.Add((sub.UserId, JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!, urgent));
            return Task.FromResult(PushSendOutcome.Accepted);
        }
    }

    private static readonly NotificationOptions Auto = new(ImportantOnlyAuto: true), Hide = new(HideContentAllModules: true);
    private readonly TestDb t = new();
    private readonly User me, boss, colleague;
    private readonly Recorder live = new();
    private readonly Transport push = new();

    public NotificationEffectsTests()
    {
        (me, boss, colleague) = (t.AddUser("1"), t.AddUser("2"), t.AddUser("3"));
        me.PresenceLastSeenAt = DateTime.UtcNow;
        t.Db.PushSubscriptions.Add(new PushSubscription { Id = Guid.NewGuid(), UserId = me.Id, Endpoint = "https://fcm.googleapis.com/fcm/send/x", P256dh = "p", Auth = "a", Label = "Chrome · Windows", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        t.Db.UserUiPrefs.Add(new UserUiPref { Id = Guid.NewGuid(), UserId = me.Id, Key = "notifier", Json = $$"""{"vips":["{{boss.Id}}"]}""", UpdatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        t.SignIn(me.Id);
        NotificationLeaders.ForgetLeaders(me.Id);
    }

    public void Dispose() => t.Dispose();

    private void Prefs(Action<NotificationPreference> set)
    {
        using var db = t.Verify();
        var p = db.NotificationPreferences.FirstOrDefault(x => x.UserId == me.Id);
        if (p is null) db.NotificationPreferences.Add(p = new NotificationPreference { Id = Guid.NewGuid(), UserId = me.Id });
        set(p);
        db.SaveChanges();
    }

    private static void QuietNow(NotificationPreference p) => (p.QuietHoursEnabled, p.QuietStart, p.QuietEnd) = (true, "00:00", "23:59");
    private void Busy() => t.Verify().Users.Where(u => u.Id == me.Id).ExecuteUpdate(s => s.SetProperty(u => u.PresenceManualStatus, "busy"));

    /// Publishes, runs the push worker, and returns the stored copy.
    private async Task<NotificationDelivery> Publish(string evt, User? from = null, NotificationTag[]? tags = null, string priority = "normal", string? url = null, NotificationOptions? options = null, bool silent = false, string title = "T")
    {
        live.Sent.Clear(); push.Sent.Clear();
        var r = await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, live, new PushQueue(), options: options)
            .PublishInternalAsync("x", evt, title, "secret plan", new NotificationTarget(UserId: me.Id), new NotificationMeta(tags, Silent: silent), (from ?? colleague).Id, null, priority, url ?? "/mail?mailId=" + Guid.NewGuid());
        Assert.True(r.Success);
        await Work(options);
        return await t.Verify().NotificationDeliveries.Include(d => d.Request).SingleAsync(d => d.RequestId == r.RequestId);
    }

    private Task Work(NotificationOptions? options = null) =>
        new PushDispatcher(t.Verify(), push, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance, options: options).ProcessAsync(DateTime.UtcNow, default);

    private void PopsUp(NotificationDelivery d) { Assert.Null(d.QuietReason); Assert.Single(live.Sent); Assert.Single(push.Sent); }
    private void StaysQuiet(NotificationDelivery d, string why) { Assert.Equal(why, d.QuietReason); Assert.Empty(live.Sent); Assert.Empty(push.Sent); }

    [Theory]
    [InlineData(NotificationTag.Urgent, "normal", "long")]
    [InlineData(NotificationTag.Sign, "normal", "normal")]
    [InlineData(NotificationTag.Kpi, "normal", "none")]
    public async Task Tag_SetsTheSound_AndIsNeverHigh_WhateverTheFlagSays(NotificationTag tag, string priority, string sound)
    {
        foreach (var flag in new[] { "high", "normal", "low" })
        {
            var d = await Publish("mail.new", tags: [tag], priority: flag);
            PopsUp(d);
            Assert.Equal((priority, sound, flag), (live.Sent[0].Priority, live.Sent[0].Sound, d.Request.Priority));
            Assert.False(push.Sent[0].Urgent);
            Assert.Equal(sound, push.Sent[0].Payload.Sound);
            Assert.Equal(sound, NativePush.DataOf(push.Sent[0].Payload)["sound"]); // what the Android app reads
            var item = (await ListInboxCore(t.Verify(), me.Id, null, null, 1, 50, default)).Items.Single(i => i.Id == d.RequestId);
            Assert.Equal((priority, sound), (item.Priority, item.Sound));
        }
    }

    [Fact]
    public async Task Info_IsOnlyALineInTheList_AlsoFromTheBoss()
    {
        foreach (var from in new[] { colleague, boss })
            StaysQuiet(await Publish("mail.new", from, [NotificationTag.Info], "high"), "info");
        var items = (await ListInboxCore(t.Verify(), me.Id, null, "unread", 1, 50, default)).Items;
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(("low", "none", "info"), (i.Priority, i.Sound, i.QuietReason)));
        Assert.Equal(0, await new NotificationBadgeProvider(t.Verify()).CountAsync(me.Id, default));
    }

    [Fact]
    public async Task Untagged_StaysAsItWas()
    {
        var d = await Publish("mail.new", priority: "high");
        PopsUp(d);
        Assert.Equal(("high", (string?)null, true), (live.Sent[0].Priority, live.Sent[0].Sound, push.Sent[0].Urgent));
        Assert.Null(push.Sent[0].Payload.Sound);
        Assert.DoesNotContain("sound", NativePush.DataOf(push.Sent[0].Payload).Keys);
    }

    [Fact]
    public async Task Urgent_DoesNotBreakThroughQuietHoursOrBusy_ButHighStillDoesAsBefore()
    {
        Prefs(p => { QuietNow(p); p.AllowImportant = true; });
        StaysQuiet(await Publish("mail.new", tags: [NotificationTag.Urgent], priority: "high"), "quiet_hours");
        PopsUp(await Publish("mail.new", priority: "high"));
        Prefs(p => p.QuietHoursEnabled = false);
        Busy();
        StaysQuiet(await Publish("mail.new", tags: [NotificationTag.Urgent]), "busy");
        // The app itself holds everything else while Busy, and shows it afterwards; only the push is dropped, as before.
        Assert.Equal("push_busy", (await Publish("mail.new", tags: [NotificationTag.Sign])).QuietReason);   // for the summary only
        Assert.Null(live.Sent.Single().QuietReason);
        Assert.Single(live.Sent); Assert.Empty(push.Sent);
    }

    [Fact]
    public async Task MutedMail_StaysMuted_WhateverTheTag()
    {
        Prefs(p => p.MutedTypes = "mail");
        StaysQuiet(await Publish("mail.new", boss, [NotificationTag.Urgent]), "muted");
    }

    [Fact]
    public async Task SenderRule_TakesUrgentAway_ForThatReaderAndSenderOnly()
    {
        Assert.Null(await AddSenderRuleCore(t.Verify(), me.Id, colleague.Id, default));
        var d = await Publish("mail.new", colleague, [NotificationTag.Urgent], "high");
        Assert.Equal((null, null), (d.Level, d.Needs));
        Assert.Equal(["urgent"], live.Sent[0].Tags!);   // the chip stays
        Assert.Equal(("normal", null), (live.Sent[0].Priority, live.Sent[0].Sound));
        d = await Publish("mail.new", colleague, [NotificationTag.Urgent, NotificationTag.Kpi]);
        Assert.Equal(("kpi", null, "none"), (d.Level, d.Needs, live.Sent[0].Sound));
        Assert.Equal("sign", (await Publish("mail.new", colleague, [NotificationTag.Urgent, NotificationTag.Sign])).Needs);
        StaysQuiet(await Publish("mail.new", colleague, [NotificationTag.Urgent, NotificationTag.Info]), "info");
        Assert.Equal(("urgent", "urgent"), await LevelAndNeeds(boss));
        async Task<(string?, string?)> LevelAndNeeds(User from) { var x = await Publish("mail.new", from, [NotificationTag.Urgent]); return (x.Level, x.Needs); }
    }

    [Fact]
    public async Task SenderRules_AreListedLimitedAndPrivate()
    {
        Assert.NotNull(await AddSenderRuleCore(t.Verify(), me.Id, me.Id, default));
        Assert.NotNull(await AddSenderRuleCore(t.Verify(), me.Id, Guid.NewGuid(), default));
        Assert.Null(await AddSenderRuleCore(t.Verify(), me.Id, boss.Id, default));
        Assert.Null(await AddSenderRuleCore(t.Verify(), me.Id, boss.Id, default));   // again: fine
        Assert.Equal([boss.Id], (await SenderRulesCore(t.Verify(), me.Id, default)).Select(r => r.UserId));
        Assert.Empty(await SenderRulesCore(t.Verify(), colleague.Id, default));
        for (var i = 0; i < MaxSenderRules - 1; i++) t.Db.NotificationSenderRules.Add(new NotificationSenderRule { UserId = me.Id, SenderId = t.AddUser($"s{i}").Id });
        t.Db.SaveChanges();
        Assert.NotNull(await AddSenderRuleCore(t.Verify(), me.Id, colleague.Id, default));
    }

    // ── Important only ──

    [Theory]
    [InlineData("chat.mention", "/chat")]
    [InlineData("hub.mention", "/hub")]
    [InlineData("note.mention", "/notes")]
    [InlineData("project.task_mention", "/projects")]
    [InlineData("meeting.invited", "/calendar")]
    [InlineData("meeting.reminder", "/calendar")]
    [InlineData("calendar.reminder", "/calendar")]
    [InlineData("hub.ask", "/hub")]
    [InlineData("hub.remind", "/hub")]
    [InlineData("memo.mandatory", "/news")]
    [InlineData("approval.requested", "/dashboard")]
    public async Task ImportantOnly_LetsThrough(string evt, string url)
    {
        Prefs(p => p.ImportantOnly = true);
        PopsUp(await Publish(evt, url: url));
    }

    [Theory]
    [InlineData("ticket.message_created", "/tickets")]
    [InlineData("project.task_assigned", "/projects")]
    [InlineData("hub.reply", "/hub")]
    [InlineData("news.published", "/news")]
    [InlineData("meeting.updated", "/calendar")]
    [InlineData("system.ops", "/admin")]
    public async Task ImportantOnly_HoldsBackTheRest_EvenHigh_AndFromTheBoss(string evt, string url)
    {
        PopsUp(await Publish(evt, boss, url: url));
        Prefs(p => p.ImportantOnly = true);
        StaysQuiet(await Publish(evt, boss, priority: "high", url: url), "important_only");
        Assert.True(await new NotificationBadgeProvider(t.Verify()).CountAsync(me.Id, default) > 0);   // still counted
    }

    [Fact]
    public async Task ImportantOnly_Mail_ByTagAndSender()
    {
        Prefs(p => p.ImportantOnly = true);
        PopsUp(await Publish("mail.new", colleague, [NotificationTag.Urgent]));
        PopsUp(await Publish("mail.new", colleague, [NotificationTag.Sign]));
        PopsUp(await Publish("mail.new", boss));
        PopsUp(await Publish("mail.new", boss, [NotificationTag.Kpi]));
        StaysQuiet(await Publish("mail.new", boss, [NotificationTag.Info]), "info");
        StaysQuiet(await Publish("mail.new", colleague, [NotificationTag.Kpi]), "important_only");
        StaysQuiet(await Publish("mail.new", colleague, priority: "high"), "important_only");
        await AddSenderRuleCore(t.Verify(), me.Id, colleague.Id, default);
        StaysQuiet(await Publish("mail.new", colleague, [NotificationTag.Urgent]), "important_only");
    }

    [Fact]
    public async Task ImportantOnly_Chat_OnlyTheBossDirectly_OrAnEmergency()
    {
        Prefs(p => p.ImportantOnly = true);
        var dm = t.AddRoom("dm"); var theirs = t.AddRoom("dm"); var group = t.AddRoom("group", "Plant");
        foreach (var (room, other) in new[] { (dm, boss), (theirs, colleague), (group, boss) }) { t.AddMember(room.Id, me.Id); t.AddMember(room.Id, other.Id); }
        async Task<(int Pushes, string? Why)> Say(ChatRoom room, User from, string type = "text")
        {
            push.Sent.Clear();
            var m = t.AddMessage(room.Id, from.Id, "hello", type);
            await new PushQueue().EnqueueAsync(t.Verify(), "chat", m.Id, default);
            await Work();
            var row = await t.Verify().NotificationDeliveries.Where(d => d.UserId == me.Id && d.Request.TargetUrl == $"/chat/{room.Id}").FirstOrDefaultAsync();
            return (push.Sent.Count, row?.QuietReason);
        }
        Assert.Equal((1, null), await Say(dm, boss));
        Assert.Equal((0, "important_only"), await Say(theirs, colleague));
        Assert.Equal((0, "important_only"), await Say(group, boss));
        Assert.Equal(1, (await Say(group, boss, "emergency")).Pushes);
        Prefs(p => p.ImportantOnly = false);
        Assert.Equal((1, null), await Say(theirs, colleague));   // the reason follows the newest message
    }

    [Fact]
    public async Task ImportantOnly_SwitchedOnWhileAPushWaits_StopsIt()
    {
        var r = await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, live, new PushQueue())
            .PublishInternalAsync("x", "hub.reply", "T", "b", new NotificationTarget(UserId: me.Id), targetUrl: "/hub");
        Assert.True(r.Success);
        Prefs(p => p.ImportantOnly = true);
        await Work();
        Assert.Empty(push.Sent);
    }

    [Fact]
    public async Task ImportantOnly_TheWebChatCard_PassesOnlyALeaderOrVip()
    {
        async Task<bool> Passes(Guid sender) => await PassesImportantOnlyCore(t.Verify(), me.Id, sender, NotificationOptions.Default, default);
        Assert.True(await Passes(colleague.Id));   // Important only is off
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(ImportantOnly: true), NotificationOptions.Default, default));
        Assert.False(await Passes(colleague.Id));
        Assert.True(await Passes(boss.Id));        // my VIP
    }

    [Fact]
    public async Task ImportantOnly_ByDefault_OnlyWhenSwitchedOn_ThenTitleThenAdminThenOwnChoice()
    {
        void Title(string hris) => t.Verify().Users.Where(u => u.Id == me.Id).ExecuteUpdate(s => s.SetProperty(u => u.HrisPosition, hris));
        async Task<bool> On(NotificationOptions? o) => (await GetFocusCore(t.Verify(), me.Id, o ?? NotificationOptions.Default, default)).ImportantOnly;
        Title("PLANT MANAGER");
        Assert.False(await On(null)); Assert.True(await On(Auto));
        PopsUp(await Publish("hub.reply", url: "/hub"));
        StaysQuiet(await Publish("hub.reply", url: "/hub", options: Auto), "important_only");
        Title("ASST. MANAGER");
        Assert.False(await On(Auto));
        Assert.True(await SetOverrideCore(t.Verify(), me.Id, true, boss.Id, default));
        Assert.True(await On(Auto)); Assert.False(await On(null));
        Title("PLANT MANAGER");
        await SetOverrideCore(t.Verify(), me.Id, false, boss.Id, default);
        Assert.False(await On(Auto));
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(ImportantOnly: true), Auto, default));
        Assert.True(await On(Auto)); Assert.True(await On(null));
        await SetOverrideCore(t.Verify(), me.Id, true, boss.Id, default);
        await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(ImportantOnly: false), Auto, default);
        Assert.False(await On(Auto));
        Assert.False(await SetOverrideCore(t.Verify(), Guid.NewGuid(), true, boss.Id, default));
    }

    [Fact]
    public async Task Roster_ForAdmins_ListsMatchesAndCorrections_ActiveOnly()
    {
        async Task Person(string nik, string? hris, string? position, bool active = true)
        {
            var u = t.AddUser(nik, active);
            await t.Verify().Users.Where(x => x.Id == u.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.HrisPosition, hris).SetProperty(x => x.Position, position).SetProperty(x => x.Name, nik));
        }
        await Person("a-gm", "OPERATIONAL GM", null); await Person("b-mgr", null, "Manager HC"); await Person("c-asst", "ASST MANAGER", "MANAGER"); await Person("d-left", "DIRECTOR", null, active: false);
        var asst = await t.Verify().Users.SingleAsync(u => u.Nik == "c-asst");
        await SetOverrideCore(t.Verify(), asst.Id, true, boss.Id, default);
        var list = await ImportantOnly.RosterAsync(t.Verify(), default);
        Assert.Equal([("a-gm", "gm", true, "OPERATIONAL GM"), ("b-mgr", "manager", true, "Manager HC"), ("c-asst", null, true, "ASST MANAGER")], list.Select(p => (p.Name, p.Group, p.Auto, p.Position)));
    }

    [Fact]
    public async Task Focus_SavesOnlyWhatIsSent_AndNeverSaysWhy()
    {
        Assert.Equal((false, false, false, 0), Flat(await GetFocusCore(t.Verify(), me.Id, NotificationOptions.Default, default)));
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(ImportantOnly: true), NotificationOptions.Default, default));
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(TagFilter: ["sign", "URGENT"]), NotificationOptions.Default, default));
        var f = await GetFocusCore(t.Verify(), me.Id, NotificationOptions.Default, default);
        Assert.True(f.ImportantOnly); Assert.Equal(["sign", "urgent"], f.TagFilter);
        Assert.NotNull(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(TagFilter: ["vip"]), NotificationOptions.Default, default));
        Assert.NotNull(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(HideContent: true), NotificationOptions.Default, default));   // not before stage 3
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(TagFilter: []), NotificationOptions.Default, default));
        Assert.Empty((await GetFocusCore(t.Verify(), me.Id, NotificationOptions.Default, default)).TagFilter);
        foreach (var type in new[] { typeof(FocusDto), typeof(SenderRuleDto), typeof(InboxItemRow), typeof(NotificationDeliveryState), typeof(GroupRow) })
            Assert.DoesNotContain(type.GetProperties(BindingFlags.Public | BindingFlags.Instance), p => p.Name.Contains("Position") || p.Name.Contains("Nik"));
        static (bool, bool, bool, int) Flat(FocusDto x) => (x.ImportantOnly, x.HideContent, x.HideContentAvailable, x.TagFilter.Count);
    }

    // ── Hide content: built, switched off ──

    [Fact]
    public async Task HideContent_Off_OnlyTheOldChatSettingCounts()
    {
        Prefs(p => { p.PushShowPreview = false; p.HideContent = true; });
        await Publish("ticket.sent", url: "/tickets", title: "Printer on fire");
        Assert.False(live.Sent[0].HideContent);
        Assert.Equal(("Printer on fire", "secret plan"), (push.Sent[0].Payload.Title, push.Sent[0].Payload.Body));
        await Publish("chat.mention", url: "/chat", title: "Mention in Plant");
        Assert.Equal(("Mention in Plant", "New message"), (push.Sent[0].Payload.Title, push.Sent[0].Payload.Body));
    }

    [Fact]
    public async Task HideContent_On_NamesTheAppOrSender_NotTheContent()
    {
        Assert.Null(await SaveFocusCore(t.Verify(), me.Id, new FocusRequest(HideContent: true), Hide, default));
        Assert.True((await GetFocusCore(t.Verify(), me.Id, Hide, default)).HideContent);
        Assert.False((await t.Verify().NotificationPreferences.SingleAsync()).PushShowPreview);
        await Publish("ticket.sent", url: "/tickets", title: "Printer on fire", options: Hide);
        Assert.True(live.Sent[0].HideContent);
        Assert.Equal("Printer on fire", live.Sent[0].Title);   // the browser list keeps it; the broadcaster hides it from the Notifier
        Assert.Equal(("iDesk", "New update"), (push.Sent[0].Payload.Title, push.Sent[0].Payload.Body));
        await Publish("mail.new", title: "Go Sonny", options: Hide);
        Assert.Equal(("Go Sonny", "New email"), (push.Sent[0].Payload.Title, push.Sent[0].Payload.Body));
        Assert.Equal("secret plan", (await ListInboxCore(t.Verify(), me.Id, null, null, 1, 1, default)).Items[0].Body);
        Assert.Equal(("EMERGENCY", "fire"), NotificationHiddenText.Of("chat.emergency", "/chat", "EMERGENCY", "fire"));
        foreach (var (evt, url, title) in new[] { ("meeting.invited", "/calendar", "Calendar"), ("project.task_mention", "/projects", "Projects"), ("note.mention", "/notes", "Notes"), ("hub.ask", "/hub", "The Hub"), ("memo.mandatory", "/news", "News & Memos"), ("system.ops", "/admin", "iPop") })
            Assert.Equal((title, "New update"), NotificationHiddenText.Of(evt, url, "Layoffs", "x"));
    }

    [Fact]
    public async Task Silent_IsALineInTheListWithoutAPopUp()
    {
        var d = await Publish("project.task_due_today", url: $"/projects/{Guid.NewGuid()}?task={Guid.NewGuid()}", silent: true);
        // An older Notifier that was offline reads the list afterwards: this kind never pops up there either.
        Assert.Equal("info", IPop.Application.Notifier.NotifierSettings.DefaultTier(IPop.Application.Notifier.NotifierSettings.KindOf("project.task_due_today", "normal")));
        StaysQuiet(d, "silent");
        Assert.Equal("task", d.Needs);
        Assert.Equal(1, await new NotificationBadgeProvider(t.Verify()).CountAsync(me.Id, default));
    }

    // ── A deleted source no longer needs anybody ──

    [Fact]
    public async Task RecalledMail_LeavesNeedsAction_OthersAboutTheSameThingStay()
    {
        var mail = Guid.NewGuid(); var url = $"/mail?mailId={mail}";
        async Task<Guid> Send(string key) => (await new NotificationGatewayService(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, live)
            .PublishInternalAsync("mail", "mail.new", "S", "b", new NotificationTarget(UserIds: [me.Id, boss.Id]), new NotificationMeta([NotificationTag.Sign]), colleague.Id, key, targetUrl: url)).RequestId;
        var recalled = await Send(IPop.Infrastructure.Mail.MailRecallNotifications.KeyOf(mail)); var other = await Send("other");
        using var db = t.Verify();
        await IPop.Infrastructure.Mail.MailRecallNotifications.StageAsync(db, mail, DateTime.UtcNow, default);
        await TargetNotifications.SaveSkippingDeletedAsync(db, default);
        var rows = await t.Verify().NotificationDeliveries.ToListAsync();
        Assert.All(rows.Where(r => r.RequestId == recalled), r => { Assert.Equal("sign", r.Needs); Assert.NotNull(r.NeedsResolvedAt); Assert.Null(r.ReadAt); });
        Assert.All(rows.Where(r => r.RequestId == other), r => Assert.Null(r.NeedsResolvedAt));
        Assert.Equal(1, (await ListGroupsCore(t.Verify(), me.Id, "needs", null, null, null, null, null, null, default)).Result!.Counts!.Needs);
    }

    [Fact]
    public async Task DeletedMessage_EndsItsMentionOnly()
    {
        var room = t.AddRoom("group", "Plant");
        foreach (var u in new[] { me, boss, colleague }) t.AddMember(room.Id, u.Id);
        var (gone, stays) = (t.AddMessage(room.Id, colleague.Id), t.AddMessage(room.Id, colleague.Id));
        var bridge = new NotificationGateway(NullLogger<NotificationGateway>.Instance, t.Verify(), live);
        foreach (var m in new[] { gone, stays }) foreach (var u in new[] { me, boss })
            await bridge.SendMentionNotificationAsync(u.Id, "S", "Plant", "hi", true, default, m.Id, room.Id, colleague.Id);
        using var db = t.Verify();
        await ChatNotificationCleanup.StageMessageDeletedAsync(db, gone, default);
        await TargetNotifications.SaveSkippingDeletedAsync(db, default);
        var rows = await t.Verify().NotificationDeliveries.Include(d => d.Request).ToListAsync();
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal(r.Request.TargetUrl!.EndsWith(gone.Id.ToString()), r.NeedsResolvedAt is not null));
    }
}
