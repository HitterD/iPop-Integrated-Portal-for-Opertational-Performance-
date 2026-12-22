using IPop.Application.Hub;
using IPop.Web.Components.HubUi;
using Xunit;

namespace IPop.Tests;

/// BIGIS 359: what the Web keeps beside the topic (every "hubChanged" reloads the DTO): the New marks, open groups,
/// the focused view, and making a post visible before it is flashed.
public class HubThreadStateTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly HubPersonDto Me = new(Guid.NewGuid(), "Me", null, null);
    private static readonly HubPersonDto Dedi = new(Guid.NewGuid(), "Dedi", null, null);
    private int clock;

    private HubPostDto Post(Guid? replyTo = null, bool isNew = false, bool deleted = false, bool pinned = false, string kind = "reply") =>
        new(Guid.NewGuid(), null, Dedi, "x", kind, T0.AddMinutes(++clock), isNew, [], null, null, false, Deleted: deleted, Pinned: pinned, ReplyToId: replyTo);

    private static HubTopicDto Topic(Guid id, params HubPostDto[] posts) => new(id, "idea", "T", "N", "ongoing", T0, null, Me, [Me, Dedi], [],
        posts, [], [], null, null, null, null, new HubSeenDto(0, 2, []), new HubResolutionDto([], [], null, []), [], false);

    private static HubSession Session() => new(null!, null!, null!, null!, null!, null!);

    [Fact]
    public void New_marks_stay_while_the_topic_is_open()
    {
        var s = Session(); var id = Guid.NewGuid();
        var fresh = Post(isNew: true);
        s.Topic = Topic(id, fresh);
        s.Topic = Topic(id, fresh with { IsNew = false });      // the reload after "read"

        Assert.Contains(fresh.Id, s.NewIds);
        Assert.Equal([fresh.Id], s.NewReplies().Select(p => p.Id));

        s.ResetThread();                                        // another topic was opened
        s.Topic = Topic(id, fresh with { IsNew = false });
        Assert.Empty(s.NewIds);
    }

    [Fact]
    public void Jumping_to_the_new_replies_hides_the_button_but_keeps_the_marks()
    {
        var s = Session(); var id = Guid.NewGuid();
        var a = Post(isNew: true); var b = Post(isNew: true);
        s.Topic = Topic(id, a, b);

        s.JumpToNew();

        Assert.Empty(s.NewReplies());
        Assert.Equal(a.Id, s.FlashPost);
        Assert.Contains(b.Id, s.NewIds);
    }

    [Fact]
    public void Revealing_a_folded_reply_opens_its_group_first()
    {
        var s = Session();
        var head = Post(); var a = Post(head.Id); var b = Post(a.Id); var c = Post(b.Id);
        s.Topic = Topic(Guid.NewGuid(), head, a, b, c);

        s.Reveal(c.Id);

        Assert.Contains(head.Id, s.OpenGroups);
        Assert.Equal(c.Id, s.FlashPost);
    }

    [Fact]
    public void Revealing_inside_the_focused_view_stays_there_and_outside_leaves_it()
    {
        var s = Session();
        var head = Post(); var a = Post(head.Id); var b = Post(a.Id); var c = Post(b.Id); var other = Post();
        s.Topic = Topic(Guid.NewGuid(), head, a, b, c, other);
        s.OpenFocus(head.Id);

        s.Reveal(c.Id);
        Assert.Equal(head.Id, s.Focus);
        Assert.Contains(a.Id, s.OpenGroups);                    // the group under the focused post

        s.Reveal(other.Id);
        Assert.Null(s.Focus);
    }

    [Fact]
    public void Back_steps_one_level_at_a_time()
    {
        var s = Session();
        var head = Post(); var a = Post(head.Id);
        s.Topic = Topic(Guid.NewGuid(), head, a);
        s.OpenFocus(head.Id); s.OpenFocus(a.Id); s.OpenFocus(a.Id);

        Assert.Equal(2, s.FocusStack.Count);
        s.BackFocus();
        Assert.Equal(head.Id, s.Focus);
        s.BackFocus();
        Assert.Null(s.Focus);
    }

    [Fact]
    public void A_linked_post_is_highlighted_and_a_missing_one_is_reported()
    {
        var s = Session();
        var head = Post(); var a = Post(head.Id); var gone = Post(deleted: true);
        s.Topic = Topic(Guid.NewGuid(), head, a, gone);

        Assert.True(s.ShowLinked(a.Id));
        Assert.Equal(a.Id, s.Highlight);
        Assert.False(s.ShowLinked(gone.Id));                    // deleted with nothing under it: not on screen
        Assert.False(s.ShowLinked(Guid.NewGuid()));
    }
}
