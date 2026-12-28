using IPop.Application.Hub;
using IPop.Web.Components.HubUi;
using Xunit;

namespace IPop.Tests;

/// BIGIS 359: the reply tree built from ReplyToId — counts of live descendants, deleted replies that still carry
/// others, old one-level rows, and when "Replying to @name" is needed.
public class HubTreeTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private int clock;

    private HubPostDto Post(string kind = "reply", Guid? replyTo = null, Guid? parent = null, bool deleted = false) =>
        new(Guid.NewGuid(), parent, null, "x", kind, T0.AddMinutes(++clock), false, [], null, null, false, Deleted: deleted, ReplyToId: replyTo);

    [Fact]
    public void Counts_every_live_descendant()
    {
        var op = Post("op");
        var a = Post(); var a1 = Post(replyTo: a.Id, parent: a.Id); var a2 = Post(replyTo: a1.Id, parent: a.Id);
        var a3 = Post(replyTo: a2.Id, parent: a.Id, deleted: true); var b = Post(); var sys = Post("system");
        var tree = new HubTree([op, a, a1, a2, a3, b, sys]);

        Assert.Equal(4, tree.Count(null));            // every live reply, not the system line
        Assert.Equal(4, tree.Count(op.Id));           // the opening post counts the whole topic
        Assert.Equal(2, tree.Count(a.Id));
        Assert.Equal(1, tree.Count(a1.Id));
        Assert.Equal(0, tree.Count(b.Id));
        Assert.Equal([a, b], tree.Children(null));
        Assert.Equal([a1, a2], tree.Under(a.Id));     // the deleted leaf is not shown
    }

    [Fact]
    public void A_deleted_reply_stays_while_something_under_it_is_alive()
    {
        var op = Post("op");
        var a = Post(deleted: true); var a1 = Post(replyTo: a.Id, parent: a.Id, deleted: true);
        var a2 = Post(replyTo: a1.Id, parent: a.Id); var gone = Post(deleted: true);
        var tree = new HubTree([op, a, a1, a2, gone]);

        Assert.Equal([a], tree.Children(null));       // "gone" has nothing under it
        Assert.Equal([a1, a2], tree.Under(a.Id));
        Assert.Equal(1, tree.Count(a.Id));
        Assert.Equal(1, tree.Count(null));
        Assert.Equal([a, a1], tree.Chain(a2.Id));
    }

    [Fact]
    public void Old_rows_fall_back_to_the_thread_they_hang_under()
    {
        var op = Post("op");
        var a = Post(); var old = Post(parent: a.Id); var toOp = Post(replyTo: op.Id); var lost = Post(replyTo: Guid.NewGuid(), parent: a.Id);
        var tree = new HubTree([op, a, old, toOp, lost]);

        Assert.Equal(a, tree.ParentOf(old));
        Assert.Equal(a, tree.ParentOf(lost));
        Assert.Null(tree.ParentOf(toOp));
        Assert.Equal([a, toOp], tree.Children(null));
    }

    [Fact]
    public void Replying_to_shows_only_when_the_answered_post_is_not_right_above()
    {
        var op = Post("op");
        var a = Post(); var a1 = Post(replyTo: a.Id, parent: a.Id); var a2 = Post(replyTo: a.Id, parent: a.Id); var a3 = Post(replyTo: a2.Id, parent: a.Id);
        var tree = new HubTree([op, a, a1, a2, a3]);

        Assert.Null(tree.ReplyingTo(a1, a));
        Assert.Equal(a, tree.ReplyingTo(a2, a1));     // another reply sits in between
        Assert.Null(tree.ReplyingTo(a3, a2));
    }

    [Fact]
    public void Finds_the_group_that_holds_a_post()
    {
        var op = Post("op");
        var a = Post(); var a1 = Post(replyTo: a.Id); var a2 = Post(replyTo: a1.Id); var b = Post();
        var tree = new HubTree([op, a, a1, a2, b]);

        Assert.Equal(a.Id, tree.HeadOf(a2.Id, null));
        Assert.Equal(a1.Id, tree.HeadOf(a2.Id, a.Id));
        Assert.Equal(b.Id, tree.HeadOf(b.Id, null));
        Assert.Null(tree.HeadOf(b.Id, a.Id));
        Assert.Null(tree.HeadOf(a.Id, a.Id));
        Assert.Null(tree.HeadOf(Guid.NewGuid(), null));
    }

    [Fact]
    public void A_broken_loop_of_reply_ids_does_not_hang()
    {
        var x = Guid.NewGuid(); var y = Guid.NewGuid();
        var a = Post(replyTo: y) with { Id = x }; var b = Post(replyTo: x) with { Id = y };
        var tree = new HubTree([a, b]);

        Assert.True(tree.Count(x) <= 1);
        Assert.True(tree.Chain(x).Count <= 1);
    }
}
