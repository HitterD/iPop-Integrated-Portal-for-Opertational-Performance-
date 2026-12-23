using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Hub;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static IPop.Tests.HubRemoveNotificationsTests;

namespace IPop.Tests;

/// Needs action of The Hub (BIGIS 473): a mention waits until its post is read or answered, a question until it is answered,
/// deleted, or the topic solved. Real gateway and INotificationNeeds over the Hub test world.
public partial class HubNeedsTests
{
    private static async Task<Guid> TopicAsync(HubWorld w, Services s, Guid? ask = null, string need = "How much is left?")
    {
        var r = await s.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("change", "Mocca 25g", need, null, [w.Dedi.Id, w.Yuli.Id], AskUserId: ask), default);
        Assert.True(r.Success, r.Message);
        return r.Value!.Id;
    }

    private static async Task<Guid> PostAsync(Services s, Guid by, Guid topic, string text, Guid? ask = null, bool holding = false, Guid? quote = null)
    {
        var r = await s.Hub.PostAsync(by, topic, new CreateHubPostRequest(text, null, ask, null, Holding: holding, QuotedPostId: quote), default);
        Assert.True(r.Success, r.Message);
        return r.Value!.Posts.Where(p => p.Kind == "reply").MaxBy(p => p.CreatedAt)!.Id;
    }

    private static string At(User u) => HubMentions.Token(new HubSegment.Person(u.Id, u.Name));

    /// What still waits for this person, by event type.
    private static async Task<List<string>> OpenAsync(HubWorld w, Guid user)
    {
        await using var db = w.T.Verify();
        return await db.NotificationDeliveries.Where(d => d.UserId == user && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt == null)
            .Select(d => d.Request.EventType).Order().ToListAsync();
    }

    private static async Task ReadAsync(Services s, Guid user, Guid topic) =>
        Assert.True((await s.Hub.MarkReadAsync(user, topic, default)).Success);

    [Theory]
    [InlineData("read")]
    [InlineData("open")]
    [InlineData("reply")]
    [InlineData("holding")]
    public async Task A_mention_ends_when_its_reader_reads_or_answers_the_topic(string how)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} {At(w.Dedi)} look");
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));

        if (how == "read") await ReadAsync(s, w.Yuli.Id, topic);
        else if (how == "open") await s.Hub.GetAsync(w.Yuli.Id, topic, markRead: true, default);
        else await PostAsync(s, w.Yuli.Id, topic, "Seen", holding: how == "holding");

        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Dedi.Id));      // only the reader's own
        Assert.Contains(w.Rt.Events, e => e.Evt == RealtimeEvents.NotificationsChanged && e.To.SequenceEqual(["1003"]));
    }

    [Fact]
    public async Task Looking_without_reading_keeps_the_mention()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} look");
        await s.Hub.GetAsync(w.Yuli.Id, topic, markRead: false, default);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task A_quote_waits_like_a_mention()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        var hers = await PostAsync(s, w.Yuli.Id, topic, "40 rolls");
        await PostAsync(s, w.Rina.Id, topic, "Is this final?", quote: hers);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        await ReadAsync(s, w.Yuli.Id, topic);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task A_question_waits_for_the_answer_and_keeps_the_row_open_for_the_mention_too()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        await PostAsync(s, w.Rina.Id, topic, "How many?", ask: w.Yuli.Id);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} please");

        await ReadAsync(s, w.Yuli.Id, topic);
        await PostAsync(s, w.Yuli.Id, topic, "I need more time", holding: true);
        Assert.Equal(["hub.ask", "hub.mention"], await OpenAsync(w, w.Yuli.Id));

        await PostAsync(s, w.Yuli.Id, topic, "40 rolls");
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task The_question_that_starts_a_topic_waits_for_the_person_asked_only()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, ask: w.Dedi.Id);
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Dedi.Id));
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
        await ReadAsync(s, w.Dedi.Id, topic);
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Dedi.Id));
        await PostAsync(s, w.Dedi.Id, topic, "40 rolls");
        Assert.Empty(await OpenAsync(w, w.Dedi.Id));
    }

    [Fact]
    public async Task Deleting_the_post_ends_what_it_asked_and_nothing_else()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        var question = await PostAsync(s, w.Rina.Id, topic, "How many?", ask: w.Yuli.Id);
        var mention = await PostAsync(s, w.Rina.Id, topic, $"{At(w.Dedi)} look");
        Assert.True((await s.Hub.DeletePostAsync(w.Rina.Id, topic, question, default)).Success);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Dedi.Id));
        Assert.True((await s.Hub.DeletePostAsync(w.Rina.Id, topic, mention, default)).Success);
        Assert.Empty(await OpenAsync(w, w.Dedi.Id));
    }

    [Fact]
    public async Task Solving_the_topic_ends_its_questions_and_leaves_other_topics_alone()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, ask: w.Dedi.Id);
        var other = await TopicAsync(w, s, ask: w.Dedi.Id);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} look");
        var res = new HubResolutionService(w.T.Db, s.Core, new HubTopicBuilder(s.Core), HubWorld.Projects.New().Service);
        Assert.True((await res.AddPointAsync(w.Rina.Id, topic, new HubPointRequest(HubPointKinds.Decision, "Stop buying.", null, null), default)).Success);
        Assert.True((await res.SolveAsync(w.Rina.Id, topic, new HubSolveRequest(false, null), default)).Success);

        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Dedi.Id));    // the other topic's
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));      // still unread
        await using var v = w.T.Verify();
        Assert.True(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Dedi.Id && d.NeedsResolvedAt == null && d.TargetKey == $"hub:{other}"));
    }

    /// She never opened the topic: a solved topic can't be answered, so her question must not wait for ever.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unread_question_ends_when_the_topic_is_solved(bool beforeItsNotification)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        async Task SolveAsync()
        {
            await using var other = w.T.Verify();
            var core = Over(w, other).Core;
            var res = new HubResolutionService(other, core, new HubTopicBuilder(core), HubWorld.Projects.New().Service);
            Assert.True((await res.AddPointAsync(w.Rina.Id, topic, new HubPointRequest(HubPointKinds.Decision, "Stop buying.", null, null), default)).Success);
            Assert.True((await res.SolveAsync(w.Rina.Id, topic, new HubSolveRequest(false, null), default)).Success);
        }
        await using var racing = With(w, Saving<NotificationDelivery>(EntityState.Added), SolveAsync);
        await PostAsync(beforeItsNotification ? Over(w, racing) : s, w.Rina.Id, topic, "How many?", ask: w.Yuli.Id);
        if (!beforeItsNotification)
        {
            Assert.Equal(["hub.ask"], await OpenAsync(w, w.Yuli.Id));
            await SolveAsync();
        }
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    /// The page shows the post (another live update) and marks it read before the mention is in the inbox.
    [Fact]
    public async Task A_mention_read_before_its_notification_was_written_does_not_stay()
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db));
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Added), async () =>
        {
            await using var other = w.T.Verify();
            await ReadAsync(Over(w, other), w.Yuli.Id, topic);
        });
        await PostAsync(Over(w, db), w.Rina.Id, topic, $"{At(w.Yuli)} look");
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task A_question_answered_before_its_notification_was_written_does_not_stay()
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db));
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Added), async () =>
        {
            await using var other = w.T.Verify();
            await PostAsync(Over(w, other), w.Yuli.Id, topic, "40 rolls");
        });
        await PostAsync(Over(w, db), w.Rina.Id, topic, "How many?", ask: w.Yuli.Id);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    /// Runs something between the Hub's look at what still waits and the closing of it.
    private sealed class Between(INotificationNeeds real, Func<Task> run) : INotificationNeeds
    {
        private bool done;
        private async Task FirstAsync() { if (!done) { done = true; await run(); } }
        public async Task ResolveAsync(IReadOnlyCollection<Guid> users, string key, string needs, CancellationToken ct) { await FirstAsync(); await real.ResolveAsync(users, key, needs, ct); }
        public async Task ResolveAsync(IReadOnlyCollection<Guid> users, string key, string needs, DateTime createdUpTo, CancellationToken ct) { await FirstAsync(); await real.ResolveAsync(users, key, needs, createdUpTo, ct); }
        public Task RequireAsync(IReadOnlyCollection<Guid> users, string key, string needs, DateTime? until, CancellationToken ct) => real.RequireAsync(users, key, needs, until, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_arrives_between_the_check_and_the_closing_keeps_waiting(bool question)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} look");
        await using var db = w.T.Verify();
        var reading = Over(w, db, needs => new Between(needs, async () =>
        {
            await using var other = w.T.Verify();
            await PostAsync(Over(w, other), w.Rina.Id, topic, question ? "How many?" : $"{At(w.Yuli)} again", ask: question ? w.Yuli.Id : null);
        }));
        await ReadAsync(reading, w.Yuli.Id, topic);
        Assert.Equal([question ? "hub.ask" : "hub.mention"], await OpenAsync(w, w.Yuli.Id));   // the new one only
    }

    /// Reading while a post is still being saved: that post was not seen, so its mention keeps waiting.
    [Fact]
    public async Task A_mention_saved_just_after_reading_still_waits()
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db));
        await using var db = With(w, Saving<HubPost>(EntityState.Added), async () =>
        {
            await using var other = w.T.Verify();
            await ReadAsync(Over(w, other), w.Yuli.Id, topic);
        });
        await PostAsync(Over(w, db), w.Rina.Id, topic, $"{At(w.Yuli)} look");
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        await ReadAsync(Over(w, w.T.Verify()), w.Yuli.Id, topic);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Going_out_takes_the_waiting_rows_along_also_at_the_same_moment(bool leave)
    {
        var w = HubWorld.Make();
        var topic = await TopicAsync(w, Over(w, w.T.Db));
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Added), async () =>
        {
            await using var other = w.T.Verify();
            await OutAsync(w, Over(w, other), topic, leave);
        });
        await PostAsync(Over(w, db), w.Rina.Id, topic, "Secret?", ask: w.Yuli.Id);
        await using var v = w.T.Verify();
        Assert.False(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Yuli.Id));
    }

    [Fact]
    public async Task Someone_outside_the_topic_can_neither_read_it_nor_end_anything()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, ask: w.Dedi.Id);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} {At(w.Lina)} look");
        Assert.Equal("not_found", (await s.Hub.MarkReadAsync(w.Lina.Id, topic, default)).Error);
        Assert.Equal("not_found", (await s.Hub.PostAsync(w.Lina.Id, topic, new CreateHubPostRequest("Hi", null, null, null), default)).Error);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Dedi.Id));
        await using var v = w.T.Verify();
        Assert.False(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Lina.Id));
    }

    /// The browser closes right after the save, or Notifications is broken: the reading itself stands.
    [Fact]
    public async Task A_failure_while_ending_it_does_not_fail_the_reading()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s);
        await PostAsync(s, w.Rina.Id, topic, $"{At(w.Yuli)} look");
        await w.T.Db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_update BEFORE UPDATE ON \"NotificationDeliveries\" BEGIN SELECT RAISE(ABORT, 'no'); END;");
        await ReadAsync(s, w.Yuli.Id, topic);
        await using var v = w.T.Verify();
        Assert.NotNull(await v.HubMembers.Where(m => m.TopicId == topic && m.UserId == w.Yuli.Id).Select(m => m.LastReadAt).SingleAsync());
    }
}
