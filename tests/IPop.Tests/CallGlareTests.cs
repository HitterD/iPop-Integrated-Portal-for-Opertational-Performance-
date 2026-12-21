using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Crossing offers on a 1:1 call (both sides came back from a reload at once): exactly one side may roll back.
/// CallState.PoliteTo is what each side passes to ipopAudio.handleSignal (tests/webrtc-glare.test.cjs runs the JS side).
public class CallGlareTests
{
    [Theory]
    [InlineData("0a1b", "f9e8")]
    [InlineData("f9e8", "0a1b")]
    [InlineData("tab-1", "tab-2")]
    public void Exactly_one_side_is_polite_and_the_lower_tab_keeps_its_offer(string me, string peer)
    {
        var mine = CallState.PoliteTo(me, "tab:" + peer);
        var theirs = CallState.PoliteTo(peer, "tab:" + me);
        Assert.NotNull(mine);
        Assert.NotNull(theirs);
        Assert.NotEqual(mine, theirs);
        // Same order as the crossing "rejoin" in CallState: the lower tab id offers (keeps its offer), the other answers.
        Assert.Equal(string.CompareOrdinal(me, peer) > 0, mine);
    }

    [Theory]
    [InlineData(null, "tab:abc")]
    [InlineData("", "tab:abc")]
    [InlineData("abc", null)]
    [InlineData("abc", "tab:")]
    [InlineData("abc", "tab:abc")]   // the same id: no order, both roll back as before
    public void Unknown_order_rolls_back_like_an_older_iPop(string? me, string? from) =>
        Assert.Null(CallState.PoliteTo(me, from));

    [Fact]
    public void An_older_peer_without_a_tab_id_is_ordered_by_its_connection_id()
    {
        // The hub stamps the connection id when a client sends no tab id; the order is still one-sided,
        // and the older peer always rolls back, so either answer here settles on one connection.
        Assert.NotNull(CallState.PoliteTo("abc", "connXYZ"));
    }
}
