using System.Reflection;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Crossing offers on a 1:1 call (both sides came back from a reload at once): exactly one side may roll back.
/// CallState.PoliteTo is what each side passes to ipopAudio.handleSignal (tests/webrtc-glare.test.cjs runs the JS side).
[Collection("AvatarPhotos")]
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

    private static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static Task Signal(CallState calls, WebRtcSignalDto s) => (Task)typeof(CallState).GetMethod("OnWebRtcSignalAsync", Private)!.Invoke(calls, [s])!;
    private static Task Release(CallState calls) => (Task)typeof(CallState).GetMethod("ReleaseHeldSignalsAsync", Private)!.Invoke(calls, [])!;
    private static void Set(CallState calls, string field, object? value) => typeof(CallState).GetField(field, Private)!.SetValue(calls, value);

    private static BunitContext InCall(out CallState calls, out Guid callId)
    {
        var ctx = CallVideoUiTests.Context(false, out calls);
        var room = CallVideoUiTests.ActiveCall();
        CallVideoUiTests.SetCurrent(calls, room);
        callId = room.Id;
        Set(calls, "_ownedCallId", (Guid?)room.Id);
        Set(calls, "_tabId", "m");
        return ctx;
    }

    [Fact]
    public async Task While_my_rejoin_is_set_up_the_peers_signals_wait_then_run_in_order()
    {
        using var ctx = InCall(out var calls, out var id);
        Set(calls, "_rejoining", (Guid?)id);
        await Signal(calls, new WebRtcSignalDto(id, "offer", "{\"type\":\"offer\"}", From: "tab:z"));
        await Signal(calls, new WebRtcSignalDto(id, "candidate", "{}", From: "tab:z"));
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.handleSignal"]);   // nothing reached the media while held

        await Release(calls);
        var handled = ctx.JSInterop.Invocations["ipopAudio.handleSignal"];
        Assert.Equal(["offer", "candidate"], handled.Select(i => (string)i.Arguments[1]!).ToArray());
        Assert.Equal(false, handled[0].Arguments[3]);   // my tab "m" is the lower one: I keep my offer
    }

    [Fact]
    public async Task Another_calls_signals_and_signals_after_the_rejoin_are_not_held()
    {
        using var ctx = InCall(out var calls, out var id);
        Set(calls, "_rejoining", (Guid?)Guid.NewGuid());
        await Signal(calls, new WebRtcSignalDto(id, "candidate", "{}", From: "tab:z"));
        Assert.Single(ctx.JSInterop.Invocations["ipopAudio.handleSignal"]);

        Set(calls, "_rejoining", (Guid?)id);
        await Release(calls);   // nothing held: just ends the hold
        await Signal(calls, new WebRtcSignalDto(id, "candidate", "{}", From: "tab:z"));
        Assert.Equal(2, ctx.JSInterop.Invocations["ipopAudio.handleSignal"].Count);
    }

    [Fact]
    public async Task A_held_signal_that_throws_is_logged_and_the_rest_still_run()
    {
        using var ctx = InCall(out var calls, out var id);
        ctx.JSInterop.SetupVoid("ipopAudio.handleSignal", i => (string?)i.Arguments[1] == "answer")
            .SetException(new InvalidOperationException("hub went away"));
        Set(calls, "_rejoining", (Guid?)id);
        await Signal(calls, new WebRtcSignalDto(id, "offer", "{}", From: "tab:z"));
        await Signal(calls, new WebRtcSignalDto(id, "answer", "{}", From: "tab:z"));
        await Signal(calls, new WebRtcSignalDto(id, "candidate", "{}", From: "tab:z"));

        await Release(calls);   // must not throw out of RejoinAsync's finally

        Assert.Equal(["offer", "answer", "candidate"],
            ctx.JSInterop.Invocations["ipopAudio.handleSignal"].Select(i => (string)i.Arguments[1]!).ToArray());
        Assert.Null(typeof(CallState).GetField("_rejoining", Private)!.GetValue(calls));
    }

    [Fact]
    public async Task A_rejoin_that_hangs_releases_the_held_signals_after_the_limit()
    {
        using var ctx = InCall(out var calls, out var id);
        calls.HoldLimit = TimeSpan.FromMilliseconds(50);   // 15 s in the app (an unanswered microphone prompt)
        typeof(CallState).GetMethod("BeginHold", Private)!.Invoke(calls, [id]);
        await Signal(calls, new WebRtcSignalDto(id, "offer", "{}", From: "tab:z"));
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.handleSignal"]);

        for (var i = 0; i < 100 && ctx.JSInterop.Invocations["ipopAudio.handleSignal"].Count == 0; i++) await Task.Delay(20);

        Assert.Single(ctx.JSInterop.Invocations["ipopAudio.handleSignal"]);
        Assert.Null(typeof(CallState).GetField("_rejoining", Private)!.GetValue(calls));
        await Signal(calls, new WebRtcSignalDto(id, "candidate", "{}", From: "tab:z"));   // not held any more
        Assert.Equal(2, ctx.JSInterop.Invocations["ipopAudio.handleSignal"].Count);
        await Release(calls);   // the rejoin finishing later is a no-op
        Assert.Equal(2, ctx.JSInterop.Invocations["ipopAudio.handleSignal"].Count);
    }

    [Fact]
    public async Task A_rejoin_that_finishes_in_time_is_not_released_again_by_the_timer()
    {
        using var ctx = InCall(out var calls, out var id);
        calls.HoldLimit = TimeSpan.FromMilliseconds(50);
        typeof(CallState).GetMethod("BeginHold", Private)!.Invoke(calls, [id]);
        await Release(calls);
        calls.HoldLimit = TimeSpan.FromSeconds(30);
        typeof(CallState).GetMethod("BeginHold", Private)!.Invoke(calls, [id]);   // a newer rejoin holds again
        await Task.Delay(200);   // the first timer fires: it belongs to the finished hold, so the new hold stays
        Assert.Equal((Guid?)id, (Guid?)typeof(CallState).GetField("_rejoining", Private)!.GetValue(calls));
        await Release(calls);
    }
}

