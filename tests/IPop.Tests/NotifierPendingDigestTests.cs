using System.Text.Json;
using IPop.Application.Notifications;
using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// A summary that could not show at once waits as one: src/IPop.Notifier/Core/PendingDigest.cs.
public sealed class NotifierPendingDigestTests
{
    private static readonly DateTime Eight = new(2026, 12, 29, 1, 0, 40, DateTimeKind.Utc), One = Eight.AddHours(5);

    private static DigestEvent Summary(DateTime at, params (string Category, int Count)[] by) =>
        new(at, by.Sum(c => c.Count), by.ToDictionary(c => c.Category, c => c.Count));

    [Fact]
    public void A_newer_summary_joins_the_one_that_waits()
    {
        var morning = PendingDigest.Join(null, Summary(Eight, ("mail", 3)));
        Assert.False(morning.Waited);
        var both = PendingDigest.Join(morning, Summary(One, ("mail", 2), ("chat", 1)));
        Assert.Equal((One, 6, true), (both.At, both.Total, both.Waited));
        Assert.Equal((5, 1), (both.ByCategory["mail"], both.ByCategory["chat"]));
        Assert.Equal(3, morning.ByCategory["mail"]);   // not changed behind its back
    }

    [Fact]
    public void The_same_summary_twice_counts_once()
    {
        var morning = PendingDigest.Join(null, Summary(Eight, ("mail", 3)));
        Assert.Same(morning, PendingDigest.Join(morning, Summary(Eight, ("mail", 3))));
    }

    [Fact]
    public void Without_categories_only_the_total_is_known()
    {
        var d = PendingDigest.Join(PendingDigest.Join(null, new DigestEvent(Eight, 2, null)), Summary(One, ("news", 1)));
        Assert.Equal(3, d.Total);
        Assert.Equal(1, Assert.Single(d.ByCategory).Value);
    }

    [Fact]
    public void It_covers_what_came_since_the_last_one_on_screen()
    {
        var d = PendingDigest.Join(PendingDigest.Join(null, Summary(Eight, ("mail", 3))), Summary(One, ("mail", 2)));
        var shown = Eight.AddHours(-19);                       // yesterday 13:00
        Assert.True(d.Covers(Eight.AddHours(-1), shown));      // the slot in between was never on screen
        Assert.True(d.Covers(One, shown));
        Assert.False(d.Covers(shown, shown));                  // was in the last one
        Assert.False(d.Covers(One.AddSeconds(1), shown));      // the next one counts it
        Assert.True(d.Covers(shown.AddDays(-2), null));
    }

    private sealed record Row(string Name, DateTime At, string EventType = "mail.new", string Url = "/mail");
    private static Row Chat(string name, DateTime at) => new(name, at, "chat.message", "/chat/" + name);

    /// What the app does with the unread rows of the inbox (NotifierApp.Digest.cs).
    private static string[] Recount(PendingDigest d, DateTime? shownAt, params Row[] unread) =>
        [.. d.Recount(unread.Where(r => d.Covers(r.At, shownAt)).OrderByDescending(r => r.At),
            unread.Where(r => d.MayHaveMoved(r.At, r.EventType)).OrderBy(r => r.At),
            r => NotificationCategory.Of(r.EventType, r.Url)).Select(r => r.Name)];

    [Fact]
    public void A_chat_that_gets_a_new_message_while_the_summary_waits_stays_in_it()
    {
        var shown = Eight.AddHours(-19);
        var d = PendingDigest.Join(null, Summary(Eight, ("mail", 2), ("chat", 1))) with { Waited = true };
        Row one = new("m1", Eight.AddHours(-2)), two = new("m2", Eight.AddHours(-1));
        Assert.Equal(["m2", "a", "m1"], Recount(d, shown, one, two, Chat("a", Eight.AddHours(-1.5))));   // nothing happened meanwhile
        Assert.Equal(["m2", "m1", "a"], Recount(d, shown, one, two, Chat("a", Eight.AddMinutes(20))));   // the new message moved its row
    }

    [Fact]
    public void A_summary_of_one_chat_is_not_dropped_when_that_chat_gets_a_new_message()
    {
        var d = PendingDigest.Join(null, Summary(Eight, ("chat", 1))) with { Waited = true };
        Assert.Equal(["a"], Recount(d, Eight.AddHours(-19), Chat("a", Eight.AddMinutes(20))));
        Assert.Empty(Recount(d, Eight.AddHours(-19)));                                   // read: nothing left to say
    }

    [Fact]
    public void Later_rows_only_replace_chats_that_are_missing()
    {
        var shown = Eight.AddHours(-19);
        var d = PendingDigest.Join(null, Summary(Eight, ("mail", 1), ("chat", 2))) with { Waited = true };
        Row still = Chat("still", Eight.AddHours(-1)), first = Chat("first", Eight.AddMinutes(5)), second = Chat("second", Eight.AddMinutes(9));
        Assert.Equal(["still", "first"], Recount(d, shown, still, first, second));       // one was missing, not two
        Assert.Equal(["first", "second"], Recount(d, shown, first, second, new("later mail", Eight.AddMinutes(1))));
        var mail = PendingDigest.Join(null, Summary(Eight, ("mail", 1))) with { Waited = true };
        Assert.Empty(Recount(mail, shown, first));                                       // no chat in it: the next summary's
        // Known limit: the summary has no ids, so a new chat stands in for one that was read.
        var one = PendingDigest.Join(null, Summary(Eight, ("chat", 1))) with { Waited = true };
        Assert.Equal(["first"], Recount(one, shown, first, second));
    }

    [Fact]
    public void It_survives_a_restart_and_holds_only_numbers()
    {
        var d = PendingDigest.Join(PendingDigest.Join(null, Summary(Eight, ("mail", 3))), Summary(One, ("chat", 2)));
        var json = JsonSerializer.Serialize(d);
        var back = JsonSerializer.Deserialize<PendingDigest>(json)!;
        Assert.Equal((One, 5, true, DateTimeKind.Utc), (back.At, back.Total, back.Waited, back.At.Kind));
        Assert.Equal(d.ByCategory, back.ByCategory);
        Assert.Equal(["At", "ByCategory", "Total", "Waited"], JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).Order());
    }
}
