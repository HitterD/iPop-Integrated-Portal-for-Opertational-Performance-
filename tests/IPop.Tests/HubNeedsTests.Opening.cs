using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Hub;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using static IPop.Tests.HubRemoveNotificationsTests;

namespace IPop.Tests;

/// A mention in the post that starts a topic (BIGIS 473): it arrives as "hub.mention" and waits like any mention.
public partial class HubNeedsTests
{
    private static async Task<List<DateTime?>> UntilAsync(HubWorld w, Guid user)
    {
        await using var db = w.T.Verify();
        return await db.NotificationDeliveries.Where(d => d.UserId == user && d.Needs == NotificationNeed.Reply).Select(d => d.NeedsUntil).ToListAsync();
    }

    /// Owner decision: a mention always gets through "Important only". Whoever is named when the topic starts hears it as a
    /// mention, the rest of the topic as a new topic, nobody twice and nobody outside it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_those_named_in_the_opening_post_get_a_pop_up_under_Important_only(bool byDepartment)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        foreach (var user in new[] { w.Dedi.Id, w.Yuli.Id })
            w.T.Db.NotificationPreferences.Add(new NotificationPreference { Id = Guid.NewGuid(), UserId = user, ImportantOnly = true });
        await w.T.Db.SaveChangesAsync();
        var (named, other) = byDepartment ? (w.Dedi, w.Yuli) : (w.Yuli, w.Dedi);
        var token = byDepartment ? HubMentions.Token(new HubSegment.Department(w.Dedi.DepartmentId!.Value, "PPIC")) : At(w.Yuli);

        var topic = await TopicAsync(w, s, need: $"{token} {At(w.Lina)} how much is left?");   // Lina isn't invited

        await using var v = w.T.Verify();
        var rows = await v.NotificationDeliveries
            .Select(d => new { d.UserId, d.Request.EventType, d.Request.Title, d.Request.Body, d.Request.TargetUrl, d.QuietReason }).ToListAsync();
        Assert.Equal(2, rows.Count);
        var mention = Assert.Single(rows, r => r.UserId == named.Id);
        var news = Assert.Single(rows, r => r.UserId == other.Id);
        Assert.Equal(("hub.mention", (string?)null), (mention.EventType, mention.QuietReason));
        Assert.Equal(("hub.topic_new", (string?)"important_only"), (news.EventType, news.QuietReason));
        Assert.Equal((news.Title, news.Body), (mention.Title, mention.Body));   // the words don't change
        var op = await v.HubPosts.Where(p => p.TopicId == topic && p.Kind == "op").Select(p => p.Id).SingleAsync();
        Assert.Equal($"/hub/{topic}?p={op}", mention.TargetUrl);
        Assert.Equal($"/hub/{topic}", news.TargetUrl);
    }

    /// Owner decision: a Hub question gets through "Important only" also when it is asked in the opening post. One
    /// notification each: "hub.ask" for the person asked ("hub.mention" if named too), nothing louder for the rest.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_person_asked_in_the_opening_post_gets_a_pop_up_under_Important_only(bool alsoNamed)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        foreach (var user in new[] { w.Dedi.Id, w.Yuli.Id })
            w.T.Db.NotificationPreferences.Add(new NotificationPreference { Id = Guid.NewGuid(), UserId = user, ImportantOnly = true });
        await w.T.Db.SaveChangesAsync();

        var topic = await TopicAsync(w, s, ask: w.Yuli.Id, need: alsoNamed ? $"{At(w.Yuli)} how much is left?" : "How much is left?");

        await using var v = w.T.Verify();
        var rows = await v.NotificationDeliveries
            .Select(d => new { d.UserId, d.Request.EventType, d.Request.Title, d.Request.Body, d.Request.TargetUrl, d.QuietReason }).ToListAsync();
        Assert.Equal(2, rows.Count);
        var question = Assert.Single(rows, r => r.UserId == w.Yuli.Id);
        var news = Assert.Single(rows, r => r.UserId == w.Dedi.Id);
        Assert.Equal((alsoNamed ? "hub.mention" : "hub.ask", (string?)null), (question.EventType, question.QuietReason));
        Assert.Equal(("hub.topic_new", (string?)"important_only"), (news.EventType, news.QuietReason));
        Assert.Equal((news.Title, news.Body), (question.Title, question.Body));   // the words don't change
        var op = await v.HubPosts.Where(p => p.TopicId == topic && p.Kind == "op").Select(p => p.Id).SingleAsync();
        Assert.Equal($"/hub/{topic}?p={op}", question.TargetUrl);
        Assert.Null(Assert.Single(await UntilAsync(w, w.Yuli.Id)));   // a question waits with no time limit
        await ReadAsync(s, w.Yuli.Id, topic);
        Assert.Equal([question.EventType], await OpenAsync(w, w.Yuli.Id));

        await OutAsync(w, s, topic, leave: false);
        Assert.False(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Yuli.Id));
    }

    /// Before this change the opening mention arrived as "hub.topic_new" with a time limit; those rows still wait to be read.
    [Fact]
    public async Task An_opening_mention_written_as_a_new_topic_still_waits_to_be_read()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, need: $"{At(w.Yuli)} how much is left?");
        await using var db = w.T.Verify();
        await db.NotificationRequests.Where(r => r.EventType == "hub.mention")
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.EventType, "hub.topic_new").SetProperty(r => r.TargetUrl, $"/hub/{topic}"));
        var post = await PostAsync(s, w.Rina.Id, topic, "Extra");
        Assert.True((await s.Hub.DeletePostAsync(w.Rina.Id, topic, post, default)).Success);
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Yuli.Id));
        await ReadAsync(s, w.Yuli.Id, topic);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("open")]
    [InlineData("reply")]
    [InlineData("holding")]
    public async Task A_mention_in_the_opening_post_ends_when_the_topic_is_opened_or_answered(string how)
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var before = DateTime.UtcNow;
        var topic = await TopicAsync(w, s, need: $"{At(w.Yuli)} how much is left?");
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        Assert.Empty(await OpenAsync(w, w.Dedi.Id));      // not mentioned
        var until = Assert.Single(await UntilAsync(w, w.Yuli.Id));
        Assert.InRange(until!.Value, before + NotificationRules.MentionFor, DateTime.UtcNow + NotificationRules.MentionFor);
        await s.Hub.GetAsync(w.Yuli.Id, topic, markRead: false, default);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));

        if (how == "read") await ReadAsync(s, w.Yuli.Id, topic);
        else if (how == "open") await s.Hub.GetAsync(w.Yuli.Id, topic, markRead: true, default);
        else await PostAsync(s, w.Yuli.Id, topic, "Seen", holding: how == "holding");

        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task A_department_named_in_the_opening_post_waits_for_its_members_of_the_topic_only()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var ppic = HubMentions.Token(new HubSegment.Department(w.Dedi.DepartmentId!.Value, "PPIC"));
        await TopicAsync(w, s, need: $"{ppic} {At(w.Lina)} how much is left?");
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Dedi.Id));
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
        await using var v = w.T.Verify();
        Assert.False(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Head.Id || d.UserId == w.Lina.Id));
    }

    /// Something else happening in the topic is not the person opening it.
    [Fact]
    public async Task Deleting_or_solving_keeps_an_unread_opening_mention()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, need: $"{At(w.Yuli)} how much is left?");
        var post = await PostAsync(s, w.Rina.Id, topic, "Extra");
        Assert.True((await s.Hub.DeletePostAsync(w.Rina.Id, topic, post, default)).Success);
        var res = new HubResolutionService(w.T.Db, s.Core, new HubTopicBuilder(s.Core), HubWorld.Projects.New().Service);
        Assert.True((await res.AddPointAsync(w.Rina.Id, topic, new HubPointRequest(HubPointKinds.Decision, "Stop buying.", null, null), default)).Success);
        Assert.True((await res.SolveAsync(w.Rina.Id, topic, new HubSolveRequest(false, null), default)).Success);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        await ReadAsync(s, w.Yuli.Id, topic);
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    /// Asked and named in the same opening post: it is a question (as in a reply), so no time limit and reading does not end it.
    [Fact]
    public async Task A_person_asked_and_mentioned_in_the_opening_post_waits_for_the_answer()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, ask: w.Yuli.Id, need: $"{At(w.Yuli)} how much is left?");
        Assert.Null(Assert.Single(await UntilAsync(w, w.Yuli.Id)));
        await ReadAsync(s, w.Yuli.Id, topic);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
        await PostAsync(s, w.Yuli.Id, topic, "40 rolls");
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }

    private sealed class Gone(CancellationTokenSource request) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e, int result, CancellationToken ct = default)
        {
            if (e.Context!.ChangeTracker.Entries<NotificationDelivery>().Any()) request.Cancel();
            return new(result);
        }
    }

    /// The browser closes once the notification is saved: what the topic waits for is written all the same.
    [Fact]
    public async Task A_request_cancelled_after_the_notification_still_leaves_the_opening_waiting()
    {
        var w = HubWorld.Make();
        using var request = new CancellationTokenSource();
        await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(w.T.Options).AddInterceptors(new Gone(request)).Options);
        var s = Over(w, db);
        var ppic = HubMentions.Token(new HubSegment.Department(w.Dedi.DepartmentId!.Value, "PPIC"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Hub.CreateAsync(w.Rina.Id,
            new CreateHubTopicRequest("change", "Mocca 25g", $"{ppic} how much is left?", null, [w.Dedi.Id, w.Yuli.Id], AskUserId: w.Yuli.Id), request.Token));
        Assert.Equal(["hub.ask"], await OpenAsync(w, w.Yuli.Id));
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Dedi.Id));
    }

    /// The mention is what was written when the topic started: it stays until that person looks.
    [Fact]
    public async Task Editing_the_mention_away_does_not_let_others_end_it()
    {
        var w = HubWorld.Make(); var s = Over(w, w.T.Db);
        var topic = await TopicAsync(w, s, need: $"{At(w.Yuli)} how much is left?");
        await using var db = w.T.Verify();
        var op = await db.HubPosts.Where(p => p.TopicId == topic && p.Kind == "op").Select(p => p.Id).SingleAsync();
        Assert.True((await s.Hub.EditPostAsync(w.Rina.Id, topic, op, new EditHubPostRequest("How much is left?"), default)).Success);
        var post = await PostAsync(s, w.Rina.Id, topic, "Extra");
        Assert.True((await s.Hub.DeletePostAsync(w.Rina.Id, topic, post, default)).Success);
        Assert.Equal(["hub.mention"], await OpenAsync(w, w.Yuli.Id));
    }

    [Fact]
    public async Task An_opening_mention_read_before_its_need_was_written_does_not_stay()
    {
        var w = HubWorld.Make();
        await using var db = With(w, Saving<NotificationDelivery>(EntityState.Added), async () =>
        {
            await using var other = w.T.Verify();
            var topic = await other.HubTopics.Select(t => t.Id).SingleAsync();
            await ReadAsync(Over(w, other), w.Yuli.Id, topic);
        });
        await TopicAsync(w, Over(w, db), need: $"{At(w.Yuli)} how much is left?");
        await using var v = w.T.Verify();
        Assert.True(await v.NotificationDeliveries.AnyAsync(d => d.UserId == w.Yuli.Id && d.Needs == NotificationNeed.Reply && d.NeedsResolvedAt != null));
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
    }
}
