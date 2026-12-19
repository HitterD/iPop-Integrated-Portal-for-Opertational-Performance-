using IPop.Infrastructure.Auth;
using Xunit;

namespace IPop.Tests;

/// Per-account lockout alone lets one address spray a single password across many accounts without ever tripping it.
/// The throttle counts failures per client address, independent of which account was tried.
public class LoginThrottleTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void One_address_failing_across_many_accounts_is_blocked_after_the_limit()
    {
        var clock = new Clock();
        var t = new LoginThrottle(failuresPerWindow: 10, window: TimeSpan.FromMinutes(15), clock);
        for (var i = 0; i < 10; i++)
        {
            Assert.False(t.IsBlocked("10.0.0.5"));
            t.RecordFailure("10.0.0.5");        // a different NIK each time: the per-account lockout never trips
        }

        Assert.True(t.IsBlocked("10.0.0.5"));
        Assert.False(t.IsBlocked("10.0.0.6"));  // another office PC is unaffected
    }

    [Fact]
    public void The_block_ends_after_the_window_and_a_success_clears_the_count()
    {
        var clock = new Clock();
        var t = new LoginThrottle(3, TimeSpan.FromMinutes(15), clock);
        for (var i = 0; i < 3; i++) t.RecordFailure("a");
        Assert.True(t.IsBlocked("a"));

        clock.Now += TimeSpan.FromMinutes(16);
        Assert.False(t.IsBlocked("a"));

        t.RecordFailure("b"); t.RecordFailure("b");
        t.RecordSuccess("b");
        t.RecordFailure("b");
        Assert.False(t.IsBlocked("b"));
    }

    [Fact]
    public void Memory_stays_bounded_when_many_addresses_fail_once()
    {
        var clock = new Clock();
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(15), clock, maxTracked: 100);
        for (var i = 0; i < 1000; i++) t.RecordFailure($"ip-{i}");
        Assert.True(t.Tracked <= 100);
    }

    [Fact]
    public void A_flood_of_one_off_failures_does_not_evict_a_block()
    {
        var clock = new Clock();
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(15), clock, maxTracked: 100);
        for (var i = 0; i < 5; i++) t.RecordFailure("target");
        for (var i = 0; i < 1000; i++) t.RecordFailure($"spray-{i}");
        Assert.True(t.IsBlocked("target"));
        Assert.True(t.Tracked <= 100);
    }

    [Theory]
    [InlineData(100, 1_000)]
    [InlineData(20_000, 25_000)]   // production size (default maxTracked), pushed past the limit
    public void A_flood_of_one_off_failures_does_not_evict_a_nearly_used_up_count(int maxTracked, int flood)
    {
        // Review of #156: 4 of 5 guesses used on the target, then a flood of cheap unknown IDs until Trim runs; the
        // oldest-first order used to drop the target and hand out 5 fresh guesses.
        var clock = new Clock();
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(15), clock, maxTracked);
        for (var i = 0; i < 4; i++) t.RecordFailure("target");
        for (var i = 0; i < flood; i++) { clock.Now = clock.Now.AddMilliseconds(1); t.RecordFailure($"spray-{i}"); }
        Assert.Equal(4, t.Failures("target"));
        Assert.True(t.Tracked <= maxTracked);
        t.RecordFailure("target");
        Assert.True(t.IsBlocked("target"));
    }

    [Fact]
    public void A_huge_key_is_stored_small_and_still_counts_per_value()
    {
        var clock = new Clock();
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(15), clock);
        var huge = "idesk\n" + new string('9', 1024 * 1024);
        var other = "idesk\n" + new string('9', 1024 * 1024 - 1) + "8";
        Assert.True(LoginThrottle.Bound(huge).Length <= 65);
        Assert.NotEqual(LoginThrottle.Bound(huge), LoginThrottle.Bound(other));
        Assert.Equal("idesk\n20140312", LoginThrottle.Bound("idesk\n20140312"));   // normal keys unchanged

        for (var i = 0; i < 5; i++) t.RecordFailure(huge);
        Assert.True(t.IsBlocked(huge));
        Assert.False(t.IsBlocked(other));
        Assert.Equal(1, t.Tracked);
        t.RecordSuccess(huge);
        Assert.Equal(0, t.Tracked);
    }

    [Fact]
    public void A_zero_window_or_limit_is_refused_instead_of_silently_never_blocking()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoginThrottle(5, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoginThrottle(0, TimeSpan.FromMinutes(15)));
    }
}
