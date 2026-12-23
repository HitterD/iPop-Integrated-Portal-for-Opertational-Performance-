using IPop.Application.Hub;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Hub;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static IPop.Tests.HubRemoveNotificationsTests;

namespace IPop.Tests;

/// A mention in the post that starts a topic (BIGIS 473): it arrives as "hub.topic_new" and waits like any mention.
public partial class HubNeedsTests
{
    private static async Task<List<DateTime?>> UntilAsync(HubWorld w, Guid user)
    {
        await using var db = w.T.Verify();
        return await db.NotificationDeliveries.Where(d => d.UserId == user && d.Needs == NotificationNeed.Reply).Select(d => d.NeedsUntil).ToListAsync();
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
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Yuli.Id));
        Assert.Empty(await OpenAsync(w, w.Dedi.Id));      // not mentioned
        var until = Assert.Single(await UntilAsync(w, w.Yuli.Id));
        Assert.InRange(until!.Value, before + NotificationRules.MentionFor, DateTime.UtcNow + NotificationRules.MentionFor);
        await s.Hub.GetAsync(w.Yuli.Id, topic, markRead: false, default);
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Yuli.Id));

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
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Dedi.Id));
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
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Yuli.Id));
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
        Assert.Equal(["hub.topic_new"], await OpenAsync(w, w.Yuli.Id));
        await PostAsync(s, w.Yuli.Id, topic, "40 rolls");
        Assert.Empty(await OpenAsync(w, w.Yuli.Id));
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
