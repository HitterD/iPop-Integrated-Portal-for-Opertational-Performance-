using System.Text.Json;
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
