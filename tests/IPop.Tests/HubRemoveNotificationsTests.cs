using System.Text.Json;
using IPop.Application.Auth;
using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Hub;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Removing someone from a topic empties their inbox of that topic (BIGIS 376): only theirs, only that topic, every kind,
/// in the same save as the membership, and nothing sent at the same moment gets through. Leaving keeps the notifications.
/// Real notification gateway and push worker over the Hub test world.
public class HubRemoveNotificationsTests
{
    private sealed class Hasher : IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string hash, string password) => hash == password;
    }

    private sealed class Quiet : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Transport : IWebPushTransport
    {
        public List<(Guid User, string? Url)> Sent { get; } = [];
        public bool IsConfigured => true;
        public Task<PushSendOutcome> SendAsync(PushSubscription sub, string json, TimeSpan ttl, bool urgent, string? topic, CancellationToken ct)
        {
            Sent.Add((sub.UserId, JsonSerializer.Deserialize<PushPayload>(json, PushDispatcher.Json)!.Url));
            return Task.FromResult(PushSendOutcome.Accepted);
        }
    }

    /// Runs once, just before new inbox copies are written: the moment between the membership check and the save.
    private sealed class BeforeDeliveries(Func<Task> run) : SaveChangesInterceptor
    {
        private bool done;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!done && e.Context!.ChangeTracker.Entries<NotificationDelivery>().Any(x => x.State == EntityState.Added)) { done = true; await run(); }
            return result;
        }
    }

    private sealed record Services(HubCore Core, HubService Hub, HubPeopleService People);

    private static Services Over(HubWorld w, IPopDbContext db)
    {
        var gateway = new NotificationGatewayService(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet(), new PushQueue());
        var core = new HubCore(db, gateway, w.Rt, NullLogger<HubCore>.Instance);
        var builder = new HubTopicBuilder(core);
        return new Services(core, new HubService(db, core, builder), new HubPeopleService(db, core, builder));
    }

    private static async Task<Guid> TopicAsync(HubWorld w, Services s, params Guid[] people)
    {
        var r = await s.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("change", "Mocca 25g", "How much is left?", null, people), default);
        Assert.True(r.Success, r.Message);
        return r.Value!.Id;
    }

    private static async Task SayAsync(HubWorld w, Services s, Guid topic, string text, Guid? ask = null)
    {
        var r = await s.Hub.PostAsync(w.Rina.Id, topic, new CreateHubPostRequest(text, null, ask, null), default);
        Assert.True(r.Success, r.Message);
    }

    /// The inbox as (event, link) pairs, newest state from the database.
    private static async Task<List<(string Type, string? Url)>> InboxAsync(HubWorld w, Guid user)
    {
        await using var db = w.T.Verify();
        return (await db.NotificationDeliveries.Where(d => d.UserId == user).Select(d => new { d.Request.EventType, d.Request.TargetUrl }).ToListAsync())
            .Select(x => (x.EventType, x.TargetUrl)).ToList();
    }

    private static int Refreshes(HubWorld w, string nik) =>
        w.Rt.Events.Count(e => e.Evt == RealtimeEvents.NotificationsChanged && e.To.SequenceEqual([nik]));

    [Fact]
    public async Task Removing_clears_every_kind_for_that_person_and_that_topic_only()
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        var other = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        await SayAsync(w, s, topic, "Yuli?", w.Yuli.Id);
        await SayAsync(w, s, other, "Something else");
        foreach (var type in new[] { "hub.added", "hub.mention", "hub.reply", "hub.remind", "hub.solved", "hub.reopened", "hub.access_request", "hub.access_granted" })
            await s.Core.NotifyAsync([w.Yuli.Id, w.Dedi.Id], type, "T", "B", topic, "normal", default, postId: type is "hub.mention" or "hub.reply" or "hub.remind" ? Guid.NewGuid() : null);
        // Not about this topic's Hub page: another module with the same link, and a Hub line that names no topic.
        var gateway = new NotificationGatewayService(w.T.Db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new Quiet());
        await gateway.PublishInternalAsync("news", "news.published", "N", "B", new NotificationTarget(UserIds: [w.Yuli.Id]), priority: "normal", targetUrl: $"/hub/{topic}");
        await s.Core.NotifyAsync([w.Yuli.Id], "hub.head_reminder", "T", "B", null, "normal", default);
        // One of them was already read.
        await w.T.Db.NotificationDeliveries.Where(d => d.UserId == w.Yuli.Id && d.Request.EventType == "hub.solved")
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.Status, NotificationStatus.Read));

        var link = $"/hub/{topic}";
        bool Here((string Type, string? Url) n) => n.Type.StartsWith("hub.") && (n.Url == link || n.Url!.StartsWith(link + "?"));
        var yuli = await InboxAsync(w, w.Yuli.Id);
        var dedi = await InboxAsync(w, w.Dedi.Id);
        Assert.Equal(["hub.access_granted", "hub.access_request", "hub.added", "hub.ask", "hub.mention", "hub.remind", "hub.reopened", "hub.reply", "hub.solved", "hub.topic_new"],
            yuli.Where(Here).Select(n => n.Type).Distinct().Order());
        await using var before = w.T.Verify();
        var requests = await before.NotificationRequests.CountAsync();
        Assert.Equal(0, Refreshes(w, "1003"));

        Assert.True((await s.People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default)).Success);

        Assert.Equal(yuli.Where(n => !Here(n)).Order(), (await InboxAsync(w, w.Yuli.Id)).Order());
        Assert.Contains((await InboxAsync(w, w.Yuli.Id)), n => n.Url!.StartsWith($"/hub/{other}"));
        Assert.Equal(dedi.Order(), (await InboxAsync(w, w.Dedi.Id)).Order());
        Assert.Equal(requests, await before.NotificationRequests.CountAsync());   // the shared rows stay for the others
        Assert.Equal(1, Refreshes(w, "1003"));                                    // her bell and open list re-read
        Assert.Equal(0, Refreshes(w, "1002"));
        Assert.DoesNotContain(w.Rt.Events, e => e.Evt == RealtimeEvents.BadgeChanged && e.Payload is RealtimeArgs a && Equals(a.Values[0], "notif"));
    }

    [Fact]
    public async Task Leaving_keeps_the_notifications()
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, w.Dedi.Id);
        var before = await InboxAsync(w, w.Dedi.Id);
        Assert.NotEmpty(before);
        Assert.True((await s.People.LeaveAsync(w.Dedi.Id, topic, default)).Success);
        Assert.Equal(before, await InboxAsync(w, w.Dedi.Id));
        Assert.Equal(0, Refreshes(w, "1002"));
    }

    [Fact]
    public async Task Invited_again_starts_with_the_new_invitation_only()
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        await SayAsync(w, s, topic, "Before");
        await s.People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default);
        await SayAsync(w, s, topic, "While away");
        Assert.Empty(await InboxAsync(w, w.Yuli.Id));

        Assert.True((await s.People.AddMembersAsync(w.Rina.Id, topic, new AddHubMembersRequest([w.Yuli.Id]), default)).Success);
        Assert.Equal([("hub.added", (string?)$"/hub/{topic}")], await InboxAsync(w, w.Yuli.Id));
        await SayAsync(w, s, topic, "Welcome back");
        Assert.Equal(["hub.added", "hub.reply"], (await InboxAsync(w, w.Yuli.Id)).Select(n => n.Type).Order());
    }

    [Theory]
    [InlineData("HubMembers")]
    [InlineData("NotificationDeliveries")]
    public async Task Membership_and_notifications_go_together_or_not_at_all(string failing)
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        var before = await InboxAsync(w, w.Yuli.Id);
#pragma warning disable EF1002 // a fixed table name from InlineData
        await w.T.Db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER no_delete BEFORE DELETE ON \"{failing}\" BEGIN SELECT RAISE(ABORT, 'no'); END;");
#pragma warning restore EF1002

        await using var db = w.T.Verify();
        await Assert.ThrowsAsync<DbUpdateException>(() => Over(w, db).People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default));

        await using var v = w.T.Verify();
        Assert.True(await v.HubMembers.AnyAsync(m => m.TopicId == topic && m.UserId == w.Yuli.Id));
        Assert.Equal(before, await InboxAsync(w, w.Yuli.Id));
        Assert.Equal(0, Refreshes(w, "1003"));
    }

    [Fact]
    public async Task A_waiting_push_is_not_sent_to_the_removed_person()
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        foreach (var u in new[] { w.Yuli, w.Dedi })
            w.T.Db.PushSubscriptions.Add(new PushSubscription
            {
                Id = Guid.NewGuid(), UserId = u.Id, Endpoint = $"https://push.invalid/{u.Nik}", P256dh = "k", Auth = "a", ApiBase = "http://127.0.0.1", CreatedAt = DateTime.UtcNow,
            });
        await w.T.Db.SaveChangesAsync();
        var topic = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        await SayAsync(w, s, topic, "Secret");
        await s.People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default);

        var tr = new Transport();
        await new PushDispatcher(w.T.Verify(), tr, new EphemeralDataProtectionProvider(), NullLogger<PushDispatcher>.Instance).ProcessAsync(DateTime.UtcNow, default);

        Assert.Equal(2, tr.Sent.Count);                          // the invitation and the reply, to Dedi
        Assert.All(tr.Sent, x => Assert.Equal(w.Dedi.Id, x.User));
    }

    [Fact]
    public async Task Someone_who_is_out_already_gets_nothing()
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        await s.People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default);

        // A reply that had read its recipients before the removal.
        await s.Core.NotifyAsync([w.Yuli.Id, w.Dedi.Id], "hub.reply", "T", "late", topic, "normal", default, postId: Guid.NewGuid());

        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        Assert.Contains(await InboxAsync(w, w.Dedi.Id), n => n.Type == "hub.reply");
    }

    [Fact]
    public async Task Removed_while_the_notification_is_being_written_leaves_no_copy()
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        var race = new BeforeDeliveries(async () =>
        {
            await using var other = w.T.Verify();
            Assert.True((await Over(w, other).People.RemoveAsync(w.Rina.Id, topic, w.Yuli.Id, default)).Success);
        });
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(w.T.Options).AddInterceptors(race).Options);

        await Over(w, db).Core.NotifyAsync([w.Yuli.Id, w.Dedi.Id], "hub.reply", "T", "race", topic, "normal", default, postId: Guid.NewGuid());

        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        Assert.Contains(await InboxAsync(w, w.Dedi.Id), n => n.Type == "hub.reply");
        Assert.Equal(2, Refreshes(w, "1003"));                   // the removal itself, then the late copy
    }
}
