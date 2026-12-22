using IPop.Application.Hub;
using Xunit;

namespace IPop.Tests;

/// BIGIS 359 (Threads-style replies): a quote keeps the id of the quoted post, which must be a live post of the same
/// topic; notifications about one post link to it (?p=); the "New" flags the Web must keep. Privacy stays by topic.
public class HubThreadTests
{
    private static CreateHubPostRequest Post(string body, Guid? parent = null, Guid? quoted = null) =>
        new(body, parent, null, null, QuotedPostId: quoted);

    [Fact]
    public async Task A_quote_stores_the_quoted_post_id_and_tells_its_author()
    {
        var w = HubWorld.Make();
        var (topic, first) = await w.WithReplyAsync(w.Dedi.Id, "We have 18 pallets.");
        w.Gw.Sent.Clear();

        var r = await w.Hub.PostAsync(w.Rina.Id, topic.Id, Post("Enough until March then.", quoted: first), default);

        Assert.True(r.Success, r.Message);
        var reply = r.Value!.Posts.Last(p => p.Kind == "reply");
        Assert.Equal(first, reply.QuotedPostId);
        Assert.Equal("Enough until March then.", reply.Body);           // no copy of the quoted text in the body
        Assert.Null(reply.ParentId);
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.mention" && s.Title.Contains("quoted you") && s.To.SequenceEqual([w.Dedi.Id]));
        Assert.DoesNotContain(w.Gw.Sent, s => s.Type == "hub.reply" && s.To.Contains(w.Dedi.Id));
    }

    [Fact]
    public async Task The_opening_post_can_be_quoted()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var op = topic.Posts.Single(p => p.Kind == "op").Id;

        var r = await w.Hub.PostAsync(w.Dedi.Id, topic.Id, Post("18 pallets.", quoted: op), default);

        Assert.True(r.Success, r.Message);
        Assert.Equal(op, r.Value!.Posts.Last().QuotedPostId);
    }

    [Fact]
    public async Task A_post_from_another_topic_cannot_be_quoted()
    {
        var w = HubWorld.Make();
        var (_, secret) = await w.WithReplyAsync(w.Dedi.Id, "Secret of the first topic.");
        var other = await w.StartAsync(w.Dedi.Id);

        var r = await w.Hub.PostAsync(w.Rina.Id, other.Id, Post("Look at this.", quoted: secret), default);
        var made = await w.Hub.PostAsync(w.Rina.Id, other.Id, Post("Or this.", quoted: Guid.NewGuid()), default);

        Assert.Equal("invalid", r.Error);
        Assert.Equal(made.Message, r.Message);                           // same answer: no hint that the post exists
        Assert.DoesNotContain(w.T.Db.HubPosts, p => p.TopicId == other.Id && p.Kind == "reply");
    }

    [Fact]
    public async Task A_deleted_post_cannot_be_quoted_and_an_old_quote_shows_it_as_deleted()
    {
        var w = HubWorld.Make();
        var (topic, first) = await w.WithReplyAsync(w.Dedi.Id, "Wrong number.");
        var quoting = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, Post("Really?", quoted: first), default)).Value!;
        Assert.True((await w.Hub.DeletePostAsync(w.Dedi.Id, topic.Id, first, default)).Success);

        var again = await w.Hub.PostAsync(w.Yuli.Id, topic.Id, Post("Me too.", quoted: first), default);
        Assert.Equal("invalid", again.Error);

        var seen = (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!;
        var gone = seen.Posts.Single(p => p.Id == first);
        Assert.True(gone.Deleted);
        Assert.Equal("", gone.Body);
        Assert.Equal(first, seen.Posts.Single(p => p.Id == quoting.Posts.Last().Id).QuotedPostId);
    }

    [Fact]
    public async Task A_system_line_cannot_be_quoted()
    {
        var w = HubWorld.Make();
        var (topic, first) = await w.WithReplyAsync(w.Dedi.Id, "Use the March PO.");
        var pinned = (await w.Hub.PinAsync(w.Rina.Id, topic.Id, first, default)).Value!;
        var line = pinned.Posts.Single(p => p.Kind == "system").Id;

        var r = await w.Hub.PostAsync(w.Rina.Id, topic.Id, Post("?", quoted: line), default);

        Assert.Equal("invalid", r.Error);
    }

    [Fact]
    public async Task An_outsider_cannot_quote_or_read_a_topic()
    {
        var w = HubWorld.Make();
        var (topic, first) = await w.WithReplyAsync(w.Dedi.Id, "Private.");

        var post = await w.Hub.PostAsync(w.Lina.Id, topic.Id, Post("Hi", quoted: first), default);
        var read = await w.Hub.GetAsync(w.Lina.Id, topic.Id, false, default);

        Assert.Equal("not_found", post.Error);
        Assert.Equal("not_found", read.Error);
    }

    [Fact]
    public async Task Notifications_about_one_post_link_to_that_post()
    {
        var w = HubWorld.Make();
        var (topic, _) = await w.WithReplyAsync(w.Dedi.Id, "First.");
        Assert.All(w.Gw.Urls.Where(u => u.Type == "hub.topic_new"), u => Assert.Equal($"/hub/{topic.Id}", u.Url));
        w.Gw.Urls.Clear();

        var r = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi?", null, w.Dedi.Id, null), default)).Value!;
        var post = r.Posts.Last(p => p.Kind == "reply").Id;
        await w.Hub.RemindAsync(w.Rina.Id, topic.Id, r.Asks.Single().Id, default);

        Assert.Equal(new[] { "hub.ask", "hub.remind", "hub.reply" }, w.Gw.Urls.Select(u => u.Type).Order());
        Assert.All(w.Gw.Urls, u => Assert.Equal($"/hub/{topic.Id}?p={post}", u.Url));
    }

    /// Why "New" vanished (decision 8): reading marks the topic read, that pushes "hubChanged" back to the reader,
    /// and the reload is built against the new LastReadAt. So the Web has to remember the flags itself.
    [Fact]
    public async Task Reading_a_topic_pushes_a_reload_that_no_longer_says_new()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.Hub.MarkReadAsync(w.Rina.Id, topic.Id, default);
        await w.Hub.PostAsync(w.Dedi.Id, topic.Id, Post("18 pallets."), default);

        var first = (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!;
        Assert.Contains(first.Posts, p => p.IsNew);

        w.Rt.Events.Clear();
        await w.Hub.MarkReadAsync(w.Rina.Id, topic.Id, default);

        Assert.Contains(w.Rt.Events, e => e.Evt == HubEvents.Changed && e.To.Contains(w.Rina.Nik));
        var reload = (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!;
        Assert.DoesNotContain(reload.Posts, p => p.IsNew);

        // …so the Web keeps the mark across the reload.
        var web = new IPop.Web.Components.HubUi.HubSession(null!, null!, null!, null!, null!, null!) { Topic = first };
        web.Topic = reload;
        Assert.Equal(first.Posts.Where(p => p.IsNew).Select(p => p.Id), web.NewReplies().Select(p => p.Id));
    }

}
