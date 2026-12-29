using System.Text.Json;
using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// Meeting ring (invite contract parts 1 and 3): lifetime, which notification the card stands in for, and what comes
/// back. The fixtures are the contract's own JSON.
public class NotifierMeetingRingTests
{
    private static readonly Guid Meeting = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTime T0 = new(2026, 12, 29, 3, 0, 0, DateTimeKind.Utc);
    private static readonly string Link = $"/calls?tab=scheduled&meeting={Meeting}";
    private static MeetingRing Ring(Guid? id = null) =>
        new(id ?? Guid.NewGuid(), Meeting, "Robusta sync", "robusta", "Robusta", Guid.NewGuid(), "Yudi", T0, T0.AddSeconds(30), 3);
    private static bool Absorb(RingGate<string> gate, string item, DateTime at, string type = "meeting.invited") =>
        gate.Absorb(item, type, Link, null, at);

    [Fact]
    public void The_contract_event_reads_as_sent()
    {
        var json = $$"""
        { "ringId": "11111111-1111-1111-1111-111111111111", "meetingId": "{{Meeting}}", "title": "Robusta sync", "roomKey": "robusta",
          "roomName": "Robusta", "fromUserId": "22222222-2222-2222-2222-222222222222", "fromName": "Yudi",
          "startedAt": "2026-12-29T03:00:00Z", "expiresAt": "2026-12-29T03:00:30Z", "people": 3, "secondsLeft": 29.4 }
        """;
        var ring = JsonSerializer.Deserialize<MeetingRing>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((Meeting, "Robusta", "Yudi", 3), (ring.MeetingId, ring.RoomName, ring.FromName, ring.People));
        Assert.Equal(TimeSpan.FromSeconds(29.4), ring.Left());
    }

    [Theory]
    [InlineData(12.5, 12.5)]
    [InlineData(0.0, 0)]
    [InlineData(-3.0, 0)]
    [InlineData(600.0, 60)] // never a card that rings for minutes
    [InlineData(null, 30)]  // the draft contract: the ring's own length
    public void Life_is_what_the_server_counted(double? secondsLeft, double left) =>
        Assert.Equal(TimeSpan.FromSeconds(left), (Ring() with { SecondsLeft = secondsLeft }).Left());

    [Fact]
    public void Only_this_meetings_invitation_is_covered()
    {
        Assert.True(MeetingRing.IsInviteOf(Meeting, "meeting.invited", Link, null));
        Assert.True(MeetingRing.IsInviteOf(Meeting, "meeting.invited", null, $"meeting:{Meeting}"));
        Assert.False(MeetingRing.IsInviteOf(Meeting, "meeting.reminder", Link, null));
        Assert.False(MeetingRing.IsInviteOf(Guid.NewGuid(), "meeting.invited", Link, $"meeting:{Meeting}"));
        Assert.Equal($"/calls?tab=scheduled&meeting={Meeting}&join=1", MeetingRing.JoinPath(Meeting));
    }

    [Fact]
    public void A_missed_ring_gives_the_invitation_back_whichever_came_first()
    {
        var gate = new RingGate<string>();
        Assert.True(gate.Offer(Ring()));
        gate.Hold(["shown before the ring"]);
        Assert.True(Absorb(gate, "came after", T0));
        Assert.Equal(["shown before the ring", "came after"], gate.End(missed: true, T0));
        Assert.Null(gate.Current);
        Assert.False(Absorb(gate, "later", T0)); // shows as usual
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the invitation was not on screen yet
    public void An_answered_or_withdrawn_ring_drops_it_also_when_it_arrives_just_after(bool onlyLate)
    {
        var gate = new RingGate<string>();
        gate.Offer(Ring());
        if (!onlyLate) Absorb(gate, "held", T0);
        Assert.Empty(gate.End(missed: false, T0));
        Assert.True(Absorb(gate, "late", T0.AddSeconds(5)));
        Assert.False(Absorb(gate, "reminder", T0.AddSeconds(5), "meeting.reminder"));
        Assert.False(Absorb(gate, "much later", T0.AddMinutes(2)));
    }

    [Fact]
    public void Answered_elsewhere_without_a_card_covers_the_invitation_still_on_its_way()
    {
        var gate = new RingGate<string>();
        gate.Answered(Meeting, T0);
        Assert.True(Absorb(gate, "late", T0.AddSeconds(5)));
        Assert.False(Absorb(gate, "much later", T0.AddMinutes(2)));
    }

    [Fact]
    public void One_card_at_a_time_and_an_ended_ring_never_returns()
    {
        var gate = new RingGate<string>();
        var first = Ring();
        Assert.True(gate.Offer(first));
        Assert.False(gate.Offer(Ring()));
        gate.End(missed: false, T0);
        Assert.False(gate.Offer(first));       // the same ring from GET rings
        Assert.True(gate.Offer(Ring()));        // invited again
        gate.End(missed: false, T0);
        var cancelled = Ring();
        gate.Over(cancelled.RingId);            // ended while we were still asking about calls
        Assert.False(gate.Offer(cancelled));
    }

    [Fact]
    public void Ended_matches_the_ring_or_for_a_join_without_one_the_meeting()
    {
        var gate = new RingGate<string>();
        var ring = Ring();
        gate.Offer(ring);
        Assert.True(gate.Ends(new(ring.RingId, Meeting, "declined")));
        Assert.False(gate.Ends(new(Guid.NewGuid(), Meeting, "joined"))); // an older ring of the same meeting
        Assert.True(gate.Ends(new(Guid.Empty, Meeting, "joined")));
        Assert.False(gate.Ends(new(Guid.Empty, Guid.NewGuid(), "joined")));
    }

    [Theory]
    [InlineData("joined", true)]
    [InlineData("declined", true)]
    [InlineData("replied", true)]
    [InlineData("cancelled", false)]
    [InlineData("removed", false)]
    public void My_own_answer_takes_the_invitation_down(string reason, bool mine) =>
        Assert.Equal(mine, new MeetingRingEnded(Guid.Empty, Meeting, reason).ByMe);

    [Theory]
    [InlineData("ringing", "invited", true)]   // a 1:1 rings me
    [InlineData("ringing", "accepted", true)]  // my own outgoing call
    [InlineData("active", "accepted", true)]
    [InlineData("active", "invited", false)]   // a group call I did not take
    [InlineData("ringing", "declined", false)]
    [InlineData("ended", "accepted", false)]
    public void A_call_of_mine_goes_first(string room, string mine, bool expected)
    {
        var me = Guid.NewGuid();
        var json = JsonSerializer.SerializeToElement(new { status = room, participants = new[] { new { userId = me, status = mine }, new { userId = Guid.NewGuid(), status = "accepted" } } });
        Assert.Equal(expected, MeetingRing.IsMyCall(json, me));
        Assert.False(MeetingRing.IsMyCall(json, Guid.NewGuid()));
    }
}
