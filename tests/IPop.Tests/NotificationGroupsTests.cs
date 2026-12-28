using IPop.Api.Endpoints;
using IPop.Application.Auth;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Badges;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static IPop.Api.Endpoints.NotificationGatewayEndpoints;

namespace IPop.Tests;

/// /groups, Done and coming back, retention and the backfill (contract N2).
public sealed class NotificationGroupsTests : IDisposable
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => password == hash;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly DateTime Now = DateTime.UtcNow;
    private readonly TestDb t = new();
    private readonly User me, other;
    private readonly NotificationGatewayClient client;

    public NotificationGroupsTests()
    {
        (me, other) = (t.AddUser("1"), t.AddUser("2"));
        client = t.AddNotificationClient("x", GatewayModules.InternalSecret);
    }

    public void Dispose() => t.Dispose();

    /// A notification that arrived <paramref name="minutesAgo"/>.
    private NotificationDelivery Add(string evt, string? url, double minutesAgo, string title = "T", User? to = null, NotificationTag[]? tags = null, Action<NotificationDelivery>? with = null)
    {
        var at = Now.AddMinutes(-minutesAgo);
        var r = new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = Guid.NewGuid().ToString("N"), Priority = "normal", EventType = evt, Title = title, Body = "b",
            TargetUrl = url, TagMask = NotificationTags.MaskOf(tags), Status = "delivered", AcceptedAt = at, CreatedAt = at, UpdatedAt = at };
        var d = new NotificationDelivery { Id = Guid.NewGuid(), RequestId = r.Id, UserId = (to ?? me).Id, Status = "delivered", Channel = "signalr", DeliveredAt = at, CreatedAt = at, UpdatedAt = at };
        NotificationFocus.Stamp(r, d, at);
        with?.Invoke(d);
        t.Db.AddRange(r, d);
        t.Db.SaveChanges();
        return d;
    }

    private static string Ticket(Guid id) => $"/tickets/{id}";
    private async Task<GroupListResult> List(string? view = null, string? category = null, string? tag = null, string? q = null, DateTime? before = null, string? beforeKey = null, int? size = null)
    {
        var (error, result) = await ListGroupsCore(t.Verify(), me.Id, view, category, tag, q, before, beforeKey, size, default);
        Assert.Null(error);
        return result!;
    }
    private async Task<int> Do(string action, string key, DateTime? upTo = null, DateTime? until = null)
    {
        var (error, n) = await GroupActionCore(t.Verify(), me.Id, new GroupActionRequest(action, [key], upTo, until), default);
        Assert.Null(error);
        return n;
    }
    private Task<int> Badge() => new NotificationBadgeProvider(t.Verify()).CountAsync(me.Id, default);
    private NotificationGatewayService Gateway() => new(t.Verify(), new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet());
    private Task Publish(string evt, string url, string title = "news") => Gateway().PublishInternalAsync("x", evt, title, "b", new NotificationTarget(UserIds: [me.Id, other.Id]), targetUrl: url);
    private Task<NotificationDelivery> Row(NotificationDelivery d) => t.Verify().NotificationDeliveries.SingleAsync(x => x.Id == d.Id);

    [Fact]
    public async Task SameThing_IsOneRow_DescribedByItsNewest()
    {
        var id = Guid.NewGuid();
        Add("ticket.sent", Ticket(id), 30, "first", with: d => d.Status = "read");
        Add("ticket.assigned", Ticket(id), 20, "second");
        Add("ticket.message_created", Ticket(id) + "#messages", 10, "third");
        Add("ticket.sent", Ticket(id), 5, "someone else's", other);
        var alone = Add("system.ops", null, 15, "alone");
        Add("system.ops", null, 16, "alone too");

        var list = await List();
        Assert.Equal(["third", "alone", "alone too"], list.Items.Select(g => g.Latest.Title));
        var g = list.Items[0];
        Assert.Equal(($"ticket:{id:D}", "tickets", 2, 3, "reply", false), (g.Key, g.Category, g.UnreadCount, g.UpdateCount, g.Needs, g.IsDone));
        Assert.Equal($"r:{alone.RequestId:D}", list.Items[1].Key);
        Assert.Equal((3, 1, 0, 0), (list.Counts!.Unread, list.Counts.Needs, list.Counts.Done, list.Counts.Snoozed));
        Assert.Equal(new Dictionary<string, int> { ["tickets"] = 1, ["system"] = 2 }, list.Counts.ByCategory);

        var history = await GroupHistoryCore(t.Verify(), me.Id, g.Key, default);
        Assert.Equal(["third", "second", "first"], history!.Items.Select(i => i.Title));
        Assert.Null(await GroupHistoryCore(t.Verify(), me.Id, $"ticket:{Guid.NewGuid():D}", default));
        Assert.Single((await GroupHistoryCore(t.Verify(), me.Id, list.Items[1].Key, default))!.Items);
    }

    [Fact]
    public async Task Filters_FindAGroupByAnyOfItsRows_ButItStillShowsAllOfThem()
    {
        var room = Guid.NewGuid();
        Add("chat.mention", $"/chat/{room}?jump={Guid.NewGuid()}", 20, "Mention in Plant");
        Add("chat.message", $"/chat/{room}", 10, "Plant");
        Add("mail.new", $"/mail?mailId={Guid.NewGuid()}", 8, "Budget", tags: [NotificationTag.Urgent, NotificationTag.Sign]);
        Add("memo.mandatory", $"/news/{Guid.NewGuid()}", 6, "Safety");
        Add("mail.new", $"/mail?mailId={Guid.NewGuid()}", 5, "Lunch", with: d => d.Status = "read");

        var mention = Assert.Single((await List(category: "mention")).Items);
        Assert.Equal(("chat", true, 2, "Plant"), (mention.Category, mention.HasMention, mention.UpdateCount, mention.Latest.Title));
        Assert.Equal("Plant", Assert.Single((await List(q: "MENTION IN")).Items).Latest.Title);
        Assert.Equal(["Safety", "Budget"], (await List(tag: "sign")).Items.Select(g => g.Latest.Title));   // a tag, or what counts as one
        Assert.Equal(["Budget"], (await List(tag: "urgent, kpi")).Items.Select(g => g.Latest.Title));
        Assert.Equal(["urgent", "sign"], (await List(tag: "urgent")).Items[0].Tags!);
        Assert.Equal(["Safety", "Budget", "Plant"], (await List("unread")).Items.Select(g => g.Latest.Title));
        Assert.Equal(["Safety", "Budget", "Plant"], (await List("needs")).Items.Select(g => g.Latest.Title));
        Assert.Equal(new Dictionary<string, int> { ["urgent"] = 1, ["sign"] = 2, ["kpi"] = 0, ["info"] = 0 }, (await List()).Counts!.ByTag);
        foreach (var bad in new[] { ("x", (string?)null, (string?)null), (null, "x", null), (null, null, "x") })
            Assert.NotNull((await ListGroupsCore(t.Verify(), me.Id, bad.Item1, bad.Item2, bad.Item3, null, null, null, null, default)).Error);
    }

    [Fact]
    public async Task Paging_ShowsEveryGroupOnce_AlsoWhenManyArrivedAtTheSameMoment()
    {
        for (var i = 0; i < 9; i++) Add("ticket.sent", Ticket(Guid.NewGuid()), i < 6 ? 10 : 20 + i, $"g{i}");
        for (var i = 0; i < 3; i++) Add("system.ops", null, 10, $"s{i}");
        var seen = new List<string>();
        GroupListResult page;
        (DateTime?, string?) from = default;
        do
        {
            page = await List(before: from.Item1, beforeKey: from.Item2, size: 2);
            Assert.Equal(from.Item1 is null, page.Counts is not null);
            seen.AddRange(page.Items.Select(g => g.Key));
            from = (page.Items[^1].At, page.Items[^1].Key);
        } while (page.HasMore);
        Assert.Equal((12, 12), (seen.Count, seen.Distinct().Count()));
        Assert.Equal((await List(size: 100)).Items.Select(g => g.Key), seen);
    }

    [Fact]
    public async Task Done_PutsTheGroupAway_AndUndoRestoresItExactly()
    {
        var id = Guid.NewGuid(); var key = $"ticket:{id:D}";
        var read = Add("ticket.sent", Ticket(id), 30, with: d => { d.Status = "read"; d.ReadAt = Now.AddMinutes(-25); });
        var unread = Add("ticket.message_created", Ticket(id), 10);
        Assert.Equal(1, await Badge());

        Assert.Equal(2, await Do("done", key));
        Assert.Equal(0, await Do("done", key));
        Assert.Equal(0, await Badge());
        Assert.Empty((await List()).Items); Assert.Empty((await List("needs")).Items);
        var done = await List("done");
        Assert.True(Assert.Single(done.Items).IsDone);
        Assert.Equal((0, 0, 1), (done.Counts!.Unread, done.Counts.Needs, done.Counts.Done));
        Assert.Empty((await ListInboxCore(t.Verify(), me.Id, null, null, 1, 50, default)).Items);        // the Notifier's list too
        Assert.Empty((await ListInboxCore(t.Verify(), me.Id, null, "unread", 1, 50, default)).Items);
        Assert.Equal(2, (await ListInboxCore(t.Verify(), me.Id, null, "done", 1, 50, default)).Items.Count);
        Assert.Equal(0, await Gateway().MarkAllReadAsync(me.Id, default));

        Assert.Equal(2, await Do("undone", key));
        Assert.Equal(("read", "delivered"), ((await Row(read)).Status, (await Row(unread)).Status));
        Assert.Null((await Row(unread)).ReadAt);
        Assert.Equal((1, "reply"), (await Badge(), Assert.Single((await List("needs")).Items).Needs));
    }

    [Fact]
    public async Task NewsAfterDone_BringsTheGroupBack_WithOnlyTheNewsUnread()
    {
        var id = Guid.NewGuid(); var key = $"ticket:{id:D}";
        var old = Add("ticket.message_created", Ticket(id), 30, "old");
        var theirs = Add("ticket.message_created", Ticket(id), 30, "old", other);
        var elsewhere = Add("ticket.sent", Ticket(Guid.NewGuid()), 30, with: d => d.DoneAt = Now);
        await Do("done", key);
        await Publish("ticket.assigned", Ticket(id));

        var g = Assert.Single((await List()).Items);
        Assert.Equal(("news", 1, 2, (string?)null), (g.Latest.Title, g.UnreadCount, g.UpdateCount, g.Needs));   // Done closed the reply it waited for
        Assert.Equal([$"ticket:{elsewhere.TargetKey![7..]}"], (await List("done")).Items.Select(x => x.Key));
        var row = await Row(old);
        Assert.Equal("read", row.Status); Assert.NotNull(row.ReadAt); Assert.NotNull(row.NeedsResolvedAt); Assert.Null(row.DoneAt);
        Assert.Equal("delivered", (await Row(theirs)).Status);   // never put away: untouched
        Assert.Null((await Row(theirs)).NeedsResolvedAt);
    }

    private sealed class DoneFails : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Failed { get; private set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData e, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!command.CommandText.StartsWith("UPDATE") || !command.CommandText.Contains("\"DoneAt\" = NULL")) return new(result);
            Failed++;
            throw new InvalidOperationException("deadlock");
        }
    }

    [Fact]
    public async Task News_IsStillDelivered_WhenTheOldRowsCannotComeBack()
    {
        var id = Guid.NewGuid();
        Add("ticket.sent", Ticket(id), 30, with: d => d.DoneAt = Now);
        var fails = new DoneFails();
        using var db = new IPop.Infrastructure.Persistence.IPopDbContext(new DbContextOptionsBuilder<IPop.Infrastructure.Persistence.IPopDbContext>(t.Options).AddInterceptors(fails).Options);
        var result = await new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet())
            .PublishInternalAsync("x", "ticket.assigned", "news", "b", new NotificationTarget(UserIds: [me.Id]), targetUrl: Ticket(id));
        Assert.Equal((1, true, "delivered"), (fails.Failed, result.Success, result.Status));
        Assert.Equal("news", Assert.Single((await List()).Items).Latest.Title);
    }

    [Fact]
    public async Task ChatNews_BringsBackTheRoom_WhateverKindItIs()
    {
        var room = t.AddRoom("group", "Plant");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, other.Id);
        var key = $"chat:{room.Id:D}";
        var bridge = new NotificationGateway(NullLogger<NotificationGateway>.Instance, t.Verify(), new Quiet());
        Task Message() { t.AddMessage(room.Id, other.Id); return ChatHistoryNotifications.UpsertAsync(t.Verify(), room.Id, other.Id, "Plant", "S: hi", [me.Id], DateTime.UtcNow, default); }
        Task Mention() => bridge.SendMentionNotificationAsync(me.Id, "S", "Plant", "hi", true, default, Guid.NewGuid(), room.Id, other.Id);
        Task Emergency() => bridge.SendEmergencyNotificationAsync([me.Id], "S", "Plant", "fire", default, room.Id, other.Id, Guid.NewGuid());
        await Message(); await Mention();
        foreach (var news in new Func<Task>[] { Message, Mention, Emergency })
        {
            Assert.True(await Do("done", key) > 0);
            Assert.Empty((await List()).Items);
            await news();
            Assert.Equal(1, Assert.Single((await List()).Items).UnreadCount);
            Assert.Empty((await List("done")).Items);
        }
    }

    [Fact]
    public async Task Actions_LeaveNewerNewsAndOtherPeopleAlone()
    {
        var id = Guid.NewGuid(); var key = $"ticket:{id:D}";
        var old = Add("ticket.sent", Ticket(id), 30); var fresh = Add("ticket.assigned", Ticket(id), 1); var theirs = Add("ticket.sent", Ticket(id), 30, to: other);
        var seen = old.DeliveredAt;

        Assert.Equal(1, await Do("read", key, seen));
        Assert.Equal(("read", "delivered"), ((await Row(old)).Status, (await Row(fresh)).Status));
        Assert.Equal(1, await Do("done", key, seen));
        Assert.Equal((1, 1), (Assert.Single((await List()).Items).UpdateCount, (await List()).Counts!.Unread));
        Assert.Empty((await List("done")).Items);   // part of it is still in the list
        Assert.Equal(1, await Do("delete", key, seen));
        Assert.Equal(1, await Do("delete", key));
        Assert.Equal([theirs.Id], await t.Verify().NotificationDeliveries.Select(d => d.Id).ToListAsync());
        Assert.Equal("delivered", (await Row(theirs)).Status);
    }

    [Fact]
    public async Task Unread_MarksTheNewestOnly_AndTakesTheGroupOutOfDone()
    {
        var id = Guid.NewGuid(); var key = $"ticket:{id:D}";
        Add("ticket.sent", Ticket(id), 30, with: d => { d.Status = "read"; d.DoneAt = Now; });
        var last = Add("ticket.assigned", Ticket(id), 20, "last", with: d => { d.Status = "read"; d.ReadAt = Now; d.DoneAt = Now; });
        Assert.Equal(1, await Do("unread", key));
        var g = Assert.Single((await List()).Items);
        Assert.Equal((1, 2, "last"), (g.UnreadCount, g.UpdateCount, g.Latest.Title));
        Assert.Null((await Row(last)).ReadAt);
    }

    [Fact]
    public async Task Snooze_HidesTheGroupUntilThen_AndNewsStillShows()
    {
        var id = Guid.NewGuid(); var key = $"ticket:{id:D}";
        Add("ticket.sent", Ticket(id), 30);
        var until = DateTime.UtcNow.AddHours(1);
        Assert.Equal(1, await Do("snooze", key, until: until));
        Assert.Empty((await List()).Items);
        var g = Assert.Single((await List("snoozed")).Items);
        Assert.Equal(until, g.SnoozedUntil!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, (await List()).Counts!.Snoozed);
        await Publish("ticket.assigned", Ticket(id));
        Assert.Equal("news", Assert.Single((await List()).Items).Latest.Title);
        await Do("unsnooze", key);
        Assert.Equal(2, Assert.Single((await List()).Items).UpdateCount);
    }

    [Fact]
    public async Task BadActions_AreRefused()
    {
        async Task<string?> Error(GroupActionRequest r) => (await GroupActionCore(t.Verify(), me.Id, r, default)).Error;
        Assert.NotNull(await Error(new("explode", ["a"])));
        Assert.NotNull(await Error(new(null, ["a"])));
        Assert.NotNull(await Error(new("done", [])));
        Assert.NotNull(await Error(new("done", null)));
        Assert.NotNull(await Error(new("done", Enumerable.Range(0, 201).Select(i => $"k{i}").ToList())));
        Assert.NotNull(await Error(new("snooze", ["a"])));
        Assert.NotNull(await Error(new("snooze", ["a"], Until: Now.AddHours(-1))));
        Assert.Null(await Error(new("done", ["r:not-an-id", "nothing:here"])));
    }

    [Fact]
    public async Task NeedsAction_LeavesOutWhatIsAnsweredExpiredOrDeleted()
    {
        Add("memo.mandatory", $"/news/{Guid.NewGuid()}", 5, "open", with: d => { d.Status = "read"; d.ReadAt = Now; });
        Add("memo.mandatory", $"/news/{Guid.NewGuid()}", 5, "answered", with: d => d.NeedsResolvedAt = Now);
        Add("call.missed", "/calls?tab=recents", 60 * 24 * 3, "expired");
        var gone = Add("chat.mention", $"/chat/{Guid.NewGuid()}", 5, "deleted");
        await t.Verify().NotificationRequests.Where(r => r.Id == gone.RequestId).ExecuteUpdateAsync(s => s.SetProperty(r => r.Body, NotificationCleanup.DeletedText));
        Assert.Equal("open", Assert.Single((await List("needs")).Items).Latest.Title);
        Assert.Equal("open", Assert.Single((await ListInboxCore(t.Verify(), me.Id, null, "needs", 1, 50, default)).Items).Title);
        Assert.Equal(1, (await List()).Counts!.Needs);
    }

    [Fact]
    public async Task InfoMail_IsListedUnread_ButNotCounted()
    {
        Add("mail.new", $"/mail?mailId={Guid.NewGuid()}", 5, tags: [NotificationTag.Info], with: d => d.QuietReason = "info");
        var list = await List("unread");
        Assert.Single(list.Items);
        Assert.Equal((0, 0), (list.Counts!.Unread, await Badge()));
        Assert.Empty(list.Counts.ByCategory);
    }

    [Fact]
    public async Task Retention_90DaysAfterDoneOrRead_180Unread_30ForReadChat()
    {
        const double day = 60 * 24;
        void Read(NotificationDelivery d, double daysAgo) { d.Status = "read"; d.ReadAt = Now.AddDays(-daysAgo); }
        var keep = new List<Guid>
        {
            Add("system.ops", null, 100 * day, "unread 100").Id,
            Add("system.ops", null, 100 * day, "unread push", with: d => d.Channel = "push").Id,
            Add("system.ops", null, 200 * day, "read 10 days ago", with: d => Read(d, 10)).Id,
            Add("system.ops", null, 200 * day, "done 10 days ago", with: d => d.DoneAt = Now.AddDays(-10)).Id,
            Add("system.ops", null, 200 * day, "snoozed", with: d => d.SnoozedUntil = Now.AddDays(1)).Id,
            Add("mail.new", $"/mail?mailId={Guid.NewGuid()}", 120 * day, "to sign", with: d => { Read(d, 110); d.Needs = "sign"; }).Id,
            Add("chat.message", $"/chat/{Guid.NewGuid()}", 40 * day, "unread chat").Id,
        };
        Add("system.ops", null, 181 * day, "unread 181");
        Add("system.ops", null, 100 * day, "read 95", with: d => Read(d, 95));
        Add("system.ops", null, 100 * day, "done 95", with: d => d.DoneAt = Now.AddDays(-95));
        Add("system.ops", null, 100 * day, "failed", with: d => d.Status = "failed");
        Add("mail.new", $"/mail?mailId={Guid.NewGuid()}", 200 * day, "never signed", with: d => { Read(d, 190); d.Needs = "sign"; });
        Add("chat.message", $"/chat/{Guid.NewGuid()}", 40 * day, "read chat", with: d => Read(d, 31));

        var sp = new ServiceCollection().AddScoped(_ => t.Verify()).BuildServiceProvider();
        await new NotificationRetentionWorker(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<NotificationRetentionWorker>.Instance).RunPurgeAsync(default);
        Assert.Equal(keep.Order(), (await t.Verify().NotificationDeliveries.Select(d => d.Id).ToListAsync()).Order());
    }

    private static void Old(NotificationDelivery d) { d.TargetKey = null; d.Needs = null; d.NeedsUntil = null; d.Level = null; }

    [Fact]
    public async Task Backfill_GivesOldRowsTheirKey_AndIsSafeToRepeat()
    {
        var id = Guid.NewGuid(); var call = Guid.NewGuid();
        var a = Add("ticket.sent", Ticket(id), 30, with: Old); var b = Add("ticket.assigned", Ticket(id), 20, with: Old);
        var none = Add("system.ops", "/admin", 20, with: Old);
        var missed = Add("call.missed", "/calls?tab=recents", 20, with: Old);
        var named = Add("meeting.reminder", $"/calendar?event={id}", 20, with: d => d.TargetKey = "meeting:kept");
        await t.Verify().NotificationRequests.Where(r => r.Id == missed.RequestId).ExecuteUpdateAsync(s => s.SetProperty(r => r.IdempotencyKey, MissedCallNotifications.KeyOf(call, me.Id)));
        for (var i = 0; i < 1100; i++) t.Db.Add(new NotificationRequest { Id = Guid.NewGuid(), ClientId = client.Id, IdempotencyKey = $"b{i}", Priority = "low", EventType = "x", Title = "t", Body = "b", TargetUrl = "/dashboard",
            Status = "delivered", Deliveries = [new NotificationDelivery { Id = Guid.NewGuid(), UserId = other.Id, Status = "delivered" }] });   // more than two batches that have nothing to fill in
        t.Db.SaveChanges();

        Assert.Equal(3, await NotificationFocusBackfill.KeysAsync(t.Verify(), default));
        Assert.Equal(0, await NotificationFocusBackfill.KeysAsync(t.Verify(), default));
        Assert.Equal(($"ticket:{id:D}", $"ticket:{id:D}", $"call:{call:D}", "meeting:kept"),
            ((await Row(a)).TargetKey, (await Row(b)).TargetKey, (await Row(missed)).TargetKey, (await Row(named)).TargetKey));
        Assert.Null((await Row(none)).TargetKey);
    }

    [Fact]
    public async Task Backfill_OpensUnansweredMemos_AndClosesAnsweredOnes()
    {
        NewsPost Memo(string status = "published", bool ack = true)
        {
            var p = new NewsPost { Id = Guid.NewGuid(), Type = "memo", Title = "M", Body = "b", AuthorId = other.Id, Status = status, RequiresAcknowledgement = ack, PublishedAt = Now, CreatedAt = Now, UpdatedAt = Now };
            t.Db.NewsPosts.Add(p); t.Db.SaveChanges(); return p;
        }
        void NoNeed(NotificationDelivery d) => d.Needs = null;
        var (open, answered, late, pulled) = (Memo(), Memo(), Memo(), Memo("rejected"));
        t.Db.NewsAcknowledgements.AddRange(new[] { answered, late }.Select(p => new NewsAcknowledgement { NewsPostId = p.Id, UserId = me.Id, AcknowledgedAt = Now }));
        t.Db.SaveChanges();
        var a = Add("memo.mandatory", $"/news/{open.Id}", 9, with: NoNeed); var b = Add("memo.reminder", $"/news?post={open.Id}", 8, with: NoNeed);
        var c = Add("memo.mandatory", $"/news/{answered.Id}", 9, with: NoNeed); var d = Add("memo.mandatory", $"/news/{late.Id}", 9); var e = Add("memo.mandatory", $"/news/{pulled.Id}", 9, with: NoNeed);
        Assert.Equal(3, await NotificationFocusBackfill.MemosAsync(t.Verify(), Now, default));
        Assert.Equal(0, await NotificationFocusBackfill.MemosAsync(t.Verify(), Now, default));
        Assert.Equal(("ack", "ack", null, null), ((await Row(a)).Needs, (await Row(b)).Needs, (await Row(c)).Needs, (await Row(e)).Needs));
        Assert.NotNull((await Row(d)).NeedsResolvedAt); Assert.Null((await Row(a)).NeedsResolvedAt);
    }

    [Fact]
    public async Task Backfill_LeavesOldMemosAlone_AlsoWhenOneIsPublishedAgain()
    {
        const double day = 60 * 24;
        NewsPost Memo(double publishedDaysAgo)
        {
            var at = Now.AddDays(-publishedDaysAgo);
            var p = new NewsPost { Id = Guid.NewGuid(), Type = "memo", Title = "M", Body = "b", AuthorId = other.Id, Status = "published", RequiresAcknowledgement = true, PublishedAt = at, CreatedAt = at, UpdatedAt = at };
            t.Db.NewsPosts.Add(p); t.Db.SaveChanges(); return p;
        }
        void NoNeed(NotificationDelivery d) => d.Needs = null;
        var (recent, old, again) = (Memo(29), Memo(31), Memo(1));
        var filled = Add("memo.mandatory", $"/news/{recent.Id}", 29 * day, with: NoNeed);
        var left = Add("memo.mandatory", $"/news/{old.Id}", 31 * day, with: NoNeed);
        var reminded = Add("memo.reminder", $"/news?post={old.Id}", 2 * day);                  // a reminder sent now brings its own need
        var first = Add("memo.mandatory", $"/news/{again.Id}", 85 * day, with: NoNeed);        // published again yesterday: the old notification stays as it is
        var second = Add("memo.mandatory", $"/news/{again.Id}", 1 * day);                      // and the new one asks, as always
        var answeredLate = Add("memo.mandatory", $"/news/{old.Id}", 31 * day, to: other);
        t.Db.NewsAcknowledgements.Add(new NewsAcknowledgement { NewsPostId = old.Id, UserId = other.Id, AcknowledgedAt = Now }); t.Db.SaveChanges();

        Assert.Equal(2, await NotificationFocusBackfill.MemosAsync(t.Verify(), Now, default));
        Assert.Equal(("ack", null, "ack", null, "ack"), ((await Row(filled)).Needs, (await Row(left)).Needs, (await Row(reminded)).Needs, (await Row(first)).Needs, (await Row(second)).Needs));
        Assert.NotNull((await Row(answeredLate)).NeedsResolvedAt);                             // closing an answered one has no age limit
    }

    [Fact]
    public async Task Backfill_OpensComingInvitations_HoweverTheyWereSent()
    {
        var end = Now.AddDays(2);
        Meeting Plan(string rsvp, DateTime until, Guid? mail = null, string status = MeetingStatus.Active)
        {
            var m = new Meeting { Id = Guid.NewGuid(), OrganizerId = other.Id, Title = "P", StartAt = until.AddHours(-1), EndAt = until, Status = status, SourceMailId = mail, CreatedAt = Now };
            t.Db.Meetings.Add(m);
            t.Db.MeetingAttendees.Add(new MeetingAttendee { Id = Guid.NewGuid(), MeetingId = m.Id, UserId = me.Id, Required = true, RsvpStatus = rsvp });
            t.Db.SaveChanges(); return m;
        }
        void NoNeed(NotificationDelivery d) { d.Needs = null; d.NeedsUntil = null; }
        string Calls(Meeting m) => $"/calls?tab=scheduled&meeting={m.Id}";
        var mail = Guid.NewGuid();
        var viaCalendar = Plan("pending", end);
        var ev = new CalendarEvent { Id = Guid.NewGuid(), OwnerId = other.Id, MeetingId = viaCalendar.Id, Title = "P", StartAt = end.AddHours(-1), EndAt = end };
        t.Db.CalendarEvents.Add(ev); t.Db.SaveChanges();
        var open = new[] { Add("meeting.invited", Calls(Plan("pending", end)), 9, with: NoNeed), Add("meeting.invited", $"/calendar?event={ev.Id}&date=2026-12-25", 9, with: NoNeed), Add("mail.new", $"/mail?mailId={mail}", 9) };
        Plan("pending", end, mail);
        var answered = Add("meeting.invited", Calls(Plan("accept", end)), 9); var cancelled = Add("meeting.invited", Calls(Plan("pending", end, status: MeetingStatus.Cancelled)), 9);
        var past = Add("meeting.invited", Calls(Plan("pending", Now.AddHours(-1))), 9, with: NoNeed);

        Assert.Equal(5, await NotificationFocusBackfill.InvitationsAsync(t.Verify(), Now, default));
        Assert.Equal(0, await NotificationFocusBackfill.InvitationsAsync(t.Verify(), Now, default));
        foreach (var d in open) { var row = await Row(d); Assert.Equal(("rsvp", end), (row.Needs, row.NeedsUntil!.Value)); Assert.Null(row.NeedsResolvedAt); }
        Assert.NotNull((await Row(answered)).NeedsResolvedAt); Assert.NotNull((await Row(cancelled)).NeedsResolvedAt); Assert.Null((await Row(past)).Needs);
    }
}
