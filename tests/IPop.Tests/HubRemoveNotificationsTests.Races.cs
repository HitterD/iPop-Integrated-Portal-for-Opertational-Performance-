using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPop.Tests;

/// Two things at the same moment: going out of a topic while its notifications are written, or while the person clears their inbox.
public partial class HubRemoveNotificationsTests
{
    /// Runs once, just before the first save that matches: what another request does in that gap.
    private sealed class BeforeSave(Func<DbContext, bool> when, Func<Task> run) : SaveChangesInterceptor
    {
        private bool done;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!done && when(e.Context!)) { done = true; await run(); }
            return result;
        }
    }

    internal static Func<DbContext, bool> Saving<T>(EntityState state) where T : class => c => c.ChangeTracker.Entries<T>().Any(x => x.State == state);

    internal static IPopDbContext With(HubWorld w, Func<DbContext, bool> when, Func<Task> run) =>
        new(new DbContextOptionsBuilder<IPopDbContext>(w.T.Options).AddInterceptors(new BeforeSave(when, run)).Options);

    private static async Task OutElsewhereAsync(HubWorld w, Guid topic, bool leave)
    {
        await using var other = w.T.Verify();
        await OutAsync(w, Over(w, other), topic, leave);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Out_while_the_notification_is_being_written_leaves_no_copy(bool leave)
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Added), () => OutElsewhereAsync(w, topic, leave));

        await Over(w, db).Core.NotifyAsync([w.Yuli.Id, w.Dedi.Id], "hub.reply", "T", "race", topic, "normal", default, postId: Guid.NewGuid());

        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        Assert.Contains(await InboxAsync(w, w.Dedi.Id), n => n.Type == "hub.reply");
        Assert.Equal(2, Refreshes(w, "1003"));                   // going out itself, then the late copy
    }

    /// Yuli goes out while the send status of the question to her is saved: Dedi still gets the reply, inbox and push.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Out_while_the_send_status_is_saved_does_not_cost_the_others_theirs(bool leave)
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Modified), () => OutElsewhereAsync(w, topic, leave));

        await SayAsync(w, Over(w, db), topic, "Yuli?", w.Yuli.Id);

        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        Assert.Contains(await InboxAsync(w, w.Dedi.Id), n => n.Type == "hub.reply");
        await using var v = w.T.Verify();
        Assert.Contains(await v.PushJobs.Where(j => j.EventType == "hub.reply").Select(j => j.UserIds).ToListAsync(), u => u!.Contains(w.Dedi.Id.ToString("N")));
        Assert.DoesNotContain(await v.PushJobs.Where(j => j.EventType == "hub.ask").Select(j => j.UserIds).ToListAsync(), u => u!.Contains(w.Yuli.Id.ToString("N")));
        Assert.False(await v.NotificationRequests.AnyAsync(r => r.Status == NotificationStatus.Failed));
    }

    /// The same request reaches several people and one of them goes out: the rest of that request goes on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Out_while_a_shared_notification_is_saved_keeps_it_for_the_rest(bool leave)
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Modified), () => OutElsewhereAsync(w, topic, leave));

        await SayAsync(w, Over(w, db), topic, "Hello all");

        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        await using var v = w.T.Verify();
        var copy = await v.NotificationDeliveries.SingleAsync(d => d.UserId == w.Dedi.Id && d.Request.EventType == "hub.reply");
        Assert.Equal(NotificationStatus.Delivered, copy.Status);
        var push = await v.PushJobs.SingleAsync(j => j.EventType == "hub.reply");
        Assert.Contains(w.Dedi.Id.ToString("N"), push.UserIds);
        Assert.DoesNotContain(w.Yuli.Id.ToString("N"), push.UserIds);
    }

    [Fact]
    public async Task A_notification_that_fails_does_not_stop_the_next_one()
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db), w.Dedi.Id, w.Yuli.Id);
        await using var db = With(w, Saving<PushJob>(EntityState.Added), () => throw new InvalidOperationException("database hiccup"));

        await SayAsync(w, Over(w, db), topic, "Yuli?", w.Yuli.Id);           // the question's push job fails to save

        await using var v = w.T.Verify();
        Assert.False(await v.PushJobs.AnyAsync(j => j.EventType == "hub.ask"));   // what failed is not slipped into the next save
        Assert.True(await v.PushJobs.AnyAsync(j => j.EventType == "hub.reply"));
        Assert.Contains(await InboxAsync(w, w.Dedi.Id), n => n.Type == "hub.reply");
    }

    /// The person clears one of these notifications (or retention does) between reading and saving: they still go out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_deleted_at_the_same_moment_does_not_keep_them_in_the_topic(bool leave)
    {
        var w = HubWorld.Make();
        var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, w.Dedi.Id, w.Yuli.Id);
        await SayAsync(w, s, topic, "One");
        await SayAsync(w, s, topic, "Two");
        Assert.Equal(3, (await InboxAsync(w, w.Yuli.Id)).Count);
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Deleted), async () =>
        {
            await using var other = w.T.Verify();                             // two of the three
            await other.NotificationDeliveries.Where(d => d.UserId == w.Yuli.Id && d.Request.EventType == "hub.reply").ExecuteDeleteAsync();
        });

        await OutAsync(w, Over(w, db), topic, leave);

        await using var v = w.T.Verify();
        Assert.False(await v.HubMembers.AnyAsync(m => m.TopicId == topic && m.UserId == w.Yuli.Id));
        Assert.Empty(await InboxAsync(w, w.Yuli.Id));
        Assert.Single(await v.HubPosts.Where(p => p.TopicId == topic && p.Event == (leave ? "left" : "removed")).ToListAsync());
    }
}
