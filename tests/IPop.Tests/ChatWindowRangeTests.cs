using IPop.Web.Components.Chat;
using Xunit;

namespace IPop.Tests;

public class ChatWindowRangeTests
{
    [Fact]
    public void Tail_caps_to_window_size_at_end_of_history()
    {
        var total = ChatWindowRange.WindowSize + 200;
        Assert.Equal(new ChatWindowSlice(0, 0), ChatWindowRange.Tail(0));
        Assert.Equal(new ChatWindowSlice(0, 40), ChatWindowRange.Tail(40));
        var tail = ChatWindowRange.Tail(total);
        Assert.Equal(total, tail.End);
        Assert.Equal(ChatWindowRange.WindowSize, tail.Count);
    }

    [Fact]
    public void Shift_moves_slice_while_leaving_overlap_and_clamping_bounds()
    {
        var total = ChatWindowRange.WindowSize + 200;
        var up = ChatWindowRange.Shift(new ChatWindowSlice(100, 100 + ChatWindowRange.WindowSize), -1, total);
        Assert.Equal(new ChatWindowSlice(100 - ChatWindowRange.ShiftStep, 100 - ChatWindowRange.ShiftStep + ChatWindowRange.WindowSize), up);

        var clampedStart = ChatWindowRange.Shift(new ChatWindowSlice(10, 10 + ChatWindowRange.WindowSize), -1, total);
        Assert.Equal(new ChatWindowSlice(0, ChatWindowRange.WindowSize), clampedStart);

        var clampedEnd = ChatWindowRange.Shift(new ChatWindowSlice(total - 10, total), 1, total);
        Assert.Equal(ChatWindowRange.Tail(total), clampedEnd);
    }

    [Fact]
    public void CenterAt_clamps_window_around_reply_or_search_target()
    {
        var total = ChatWindowRange.WindowSize + 200;
        var target = total / 2;
        var mid = ChatWindowRange.CenterAt(target, total);
        Assert.True(mid.Start <= target && target < mid.End);
        Assert.Equal(ChatWindowRange.WindowSize, mid.Count);

        var top = ChatWindowRange.CenterAt(2, total);
        Assert.Equal(0, top.Start);

        var bottom = ChatWindowRange.CenterAt(total - 2, total);
        Assert.Equal(total, bottom.End);
    }

    [Fact]
    public void SyncTotal_tracks_tail_on_live_messages_and_keeps_top_on_load_older()
    {
        var total = ChatWindowRange.WindowSize + 200;
        var live = ChatWindowRange.SyncTotal(ChatWindowRange.Tail(total), total, total + 1);
        Assert.Equal(ChatWindowRange.Tail(total + 1), live);

        var top = ChatWindowRange.SyncTotal(new ChatWindowSlice(0, ChatWindowRange.WindowSize), total, total + 50, prepended: true);
        Assert.Equal(new ChatWindowSlice(0, ChatWindowRange.WindowSize), top);

        // Regression: loading older when prevTotal == WindowSize (e.g. 600 -> 650) must stay at top, not jump to tail.
        var fromSmallTop = ChatWindowRange.SyncTotal(new ChatWindowSlice(0, ChatWindowRange.WindowSize), ChatWindowRange.WindowSize, ChatWindowRange.WindowSize + 50, prepended: true);
        Assert.Equal(new ChatWindowSlice(0, ChatWindowRange.WindowSize), fromSmallTop);

        var shifted = ChatWindowRange.SyncTotal(new ChatWindowSlice(40, 40 + ChatWindowRange.WindowSize), total, total + 50, prepended: true);
        Assert.Equal(new ChatWindowSlice(90, 90 + ChatWindowRange.WindowSize), shifted);
    }

    [Fact]
    public void SpacerPx_uses_bounded_average_row_height()
    {
        Assert.Equal(0, ChatWindowRange.SpacerPx(0, 80));
        Assert.Equal(1000, ChatWindowRange.SpacerPx(10, 100));
        Assert.Equal(10 * ChatWindowRange.DefaultRowHeightPx, ChatWindowRange.SpacerPx(10, 0));
    }
}
