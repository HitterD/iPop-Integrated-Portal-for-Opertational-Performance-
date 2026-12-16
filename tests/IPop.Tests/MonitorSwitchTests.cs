using IPop.Notifier.Remote;
using Xunit;

namespace IPop.Tests;

/// Notifier 1.8.4: the monitor switch commits only when the NEW host page shares; a failure keeps the old monitor.
public class MonitorSwitchTests
{
    private static readonly object OldPage = new(), NewPage = new();

    private static MonitorSwitch Switching(int to = 1)
    {
        var s = new MonitorSwitch();
        Assert.Equal(to, s.Begin(to, count: 2, force: false));
        s.PageCreated(NewPage);
        return s;
    }

    [Fact]
    public void The_new_page_sharing_commits_the_switch()
    {
        var s = Switching();
        Assert.Equal(MonitorSwitch.Outcome.Committed, s.Shared(NewPage));
        Assert.Equal(1, s.Current);
        Assert.False(s.Active);
    }

    [Fact]
    public void The_old_page_rejoining_mid_switch_does_not_commit_it()
    {
        // Before the new page exists (the app is still fetching its token) and after.
        var s = new MonitorSwitch();
        s.Begin(1, 2, false);
        Assert.Equal(MonitorSwitch.Outcome.NotTheNewPage, s.Shared(OldPage));
        Assert.Equal(0, s.Current);
        s.PageCreated(NewPage);
        Assert.Equal(MonitorSwitch.Outcome.NotTheNewPage, s.Shared(OldPage));
        Assert.Equal(0, s.Current);
        Assert.True(s.Active, "the switch keeps waiting for the new page");
        Assert.Equal(MonitorSwitch.Outcome.Committed, s.Shared(NewPage));
        Assert.Equal(1, s.Current);
    }

    [Fact]
    public void A_failed_switch_keeps_the_old_monitor_and_says_which_one_failed()
    {
        var s = Switching();
        var run = s.Run;
        Assert.Equal(1, s.Fail(oldPageRejoins: false));
        Assert.Equal(0, s.Current);
        Assert.False(s.Active);
        Assert.False(s.IsRun(run), "the deadline of the failed switch is stale");
        Assert.Null(s.TakeUntoldFailure());
        // A late "joined" from the failed page changes nothing.
        Assert.Equal(MonitorSwitch.Outcome.NoSwitch, s.Shared(NewPage));
        Assert.Equal(0, s.Current);
    }

    [Fact]
    public void A_failure_while_the_old_page_rejoins_is_told_again_once_it_is_back()
    {
        var s = Switching();
        s.PageConnected(NewPage);
        Assert.True(s.NewPageConnected);
        s.Fail(oldPageRejoins: s.NewPageConnected);
        Assert.Equal(MonitorSwitch.Outcome.NoSwitch, s.Shared(OldPage));
        Assert.Equal(1, s.TakeUntoldFailure());
        Assert.Null(s.TakeUntoldFailure());
    }

    [Fact]
    public void Only_the_new_page_entering_the_room_counts_as_connected()
    {
        var s = Switching();
        s.PageConnected(OldPage);
        Assert.False(s.NewPageConnected, "an old page reconnecting doesn't mean the new one replaced it");
        s.PageConnected(NewPage);
        Assert.True(s.NewPageConnected);
    }

    [Fact]
    public void Begin_refuses_a_second_switch_the_same_monitor_and_one_monitor_unless_forced()
    {
        var s = Switching();
        Assert.Null(s.Begin(0, 2, false));
        Assert.Null(s.Begin(0, 2, true));
        s.Shared(NewPage);
        Assert.Null(s.Begin(1, 2, false));
        Assert.Equal(1, s.Begin(1, 2, true)); // displays changed: re-share the same monitor
        s.Fail(false);
        Assert.Null(s.Begin(0, 1, false));
        Assert.Equal(0, s.Begin(5, 1, true)); // clamped to the monitors there are
    }

    [Fact]
    public void Clamp_and_reset_go_back_to_the_main_monitor()
    {
        var s = Switching();
        s.Shared(NewPage);
        s.Clamp(1);
        Assert.Equal(0, s.Current);
        s.Begin(1, 2, false);
        s.Reset();
        Assert.False(s.Active);
        Assert.Equal(0, s.Current);
    }
}
