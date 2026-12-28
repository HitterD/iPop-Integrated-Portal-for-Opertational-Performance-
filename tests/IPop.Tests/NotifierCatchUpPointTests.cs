using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// What was missed while disconnected must still pop up, even when the first inbox read after it fails.
public class NotifierCatchUpPointTests
{
    private static readonly DateTime Dropped = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Live = Dropped.AddMinutes(5); // a live popup moved LastShownAt here

    private static async Task<DateTime> Read(CatchUpPoint point, string? answer) =>
        (await point.ReadAsync(Live, _ => Task.FromResult(answer))).Since;

    [Fact]
    public async Task A_failed_read_keeps_the_drop_point_after_a_live_popup_moved_on()
    {
        var point = new CatchUpPoint();
        point.Drop(Dropped);
        Assert.Equal(Dropped, await Read(point, null)); // 5xx or timeout, hub still connected
        Assert.Equal(Dropped, await Read(point, "inbox"));
        Assert.Equal(Live, await Read(point, "inbox")); // caught up: the point is released
    }

    [Fact]
    public async Task Another_drop_before_catching_up_does_not_move_the_point()
    {
        var point = new CatchUpPoint();
        Assert.True(point.Drop(Dropped));
        Assert.False(point.Drop(Live));
        Assert.Equal(Dropped, await Read(point, "inbox"));
    }
}
