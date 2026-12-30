using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// Double-ring contract part 1: when the Notifier says it is sounding a ring, and when it stops saying anything.
public class NotifierRingSoundingTests
{
    private readonly List<(bool Sounding, string? Reason)> sent = [];
    private int answer = 204;
    private RingSounding New() => new((sounding, reason) => { sent.Add((sounding, reason)); return Task.FromResult(answer); });

    [Fact]
    public async Task Says_sounding_only_while_playing_and_repeats_every_two_seconds()
    {
        var ring = New();
        ring.Beat(playing: false, failed: false, 0);       // the card is up, the player not yet
        Assert.Empty(sent);
        ring.Beat(true, false, 250);
        ring.Beat(true, false, 500);
        ring.Beat(true, false, 2000);
        Assert.Single(sent);
        ring.Beat(true, false, 2250);
        ring.Beat(false, false, 4500);                     // buffering: no refresh, no "stopped"
        Assert.Equal([(true, null), (true, null)], sent);
        await ring.Stop(RingSounding.Over);
        await ring.Stop(RingSounding.Dismissed);           // once
        ring.Beat(true, false, 9000);
        Assert.Equal((false, "ended"), sent[^1]);
        Assert.Equal(3, sent.Count);
    }

    [Theory]
    [InlineData(RingSounding.Dismissed)]
    [InlineData(RingSounding.Over)]
    public async Task A_ring_that_never_sounded_says_nothing(string reason)
    {
        var ring = New();
        ring.Beat(false, false, 0);
        await ring.Stop(reason);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task A_player_that_fails_says_failed_once()
    {
        var ring = New();
        ring.Beat(true, false, 0);
        ring.Beat(false, true, 250);
        ring.Beat(false, true, 500);
        await ring.Stop(RingSounding.Over);
        Assert.Equal([(true, null), (false, "failed")], sent);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    public async Task A_server_that_does_not_want_it_is_left_alone(int status)
    {
        answer = status;
        var ring = New();
        ring.Beat(true, false, 0);
        ring.Beat(true, false, 2000);
        await ring.Stop(RingSounding.Over);
        Assert.Single(sent);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(0)]   // thrown: offline
    public async Task Another_error_is_tried_again_on_the_next_turn(int status)
    {
        var calls = 0;
        var ring = new RingSounding((_, _) => ++calls == 1 && status == 0 ? Task.FromException<int>(new HttpRequestException()) : Task.FromResult(calls == 1 ? status : 204));
        ring.Beat(true, false, 0);
        ring.Beat(true, false, 2000);
        await ring.Stop(RingSounding.Over);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task A_slow_server_gets_no_pile_up_and_the_stop_goes_after_the_pending_report()
    {
        var slow = new TaskCompletionSource<int>();
        var order = new List<bool>();
        var ring = new RingSounding((sounding, _) => { order.Add(sounding); return sounding ? slow.Task : Task.FromResult(204); });
        ring.Beat(true, false, 0);
        ring.Beat(true, false, 2000);
        ring.Beat(true, false, 4000);
        var stopping = ring.Stop(RingSounding.Dismissed);
        Assert.Equal([true], order);
        slow.SetResult(204);
        await stopping;
        Assert.Equal([true, false], order);
    }
}
