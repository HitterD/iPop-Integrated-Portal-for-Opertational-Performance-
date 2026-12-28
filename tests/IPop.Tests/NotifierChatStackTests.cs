using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// BIGIS #162: one chat card + "+N other chats". The rules live in ChatStack (pure); PopupManager only does the windows.
public class NotifierChatStackTests
{
    private sealed record Chat(string Url, string Kind, DateTime At);
    private static readonly DateTime T0 = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
    private static Chat Msg(string room, int minute, bool emergency = false) => new("/chat/" + room, emergency ? "emergency" : "message", T0.AddMinutes(minute));
    private static ChatStack<Chat> Stack(int max = 20) => new(c => c.Url, c => c.Kind == "emergency", c => c.At, max);
    private static string[] Rooms(ChatStack<Chat> s) => s.Others.Select(o => o.Url[6..]).ToArray();

    [Fact]
    public void A_queued_ordinary_chat_then_a_queued_emergency_the_emergency_takes_the_card()
    {
        // Busy: ordinary chat A, then emergency E, wait FIFO. After Release A opens as the card, then E arrives.
        var s = Stack();
        var a = Msg("a", 1); var e = Msg("e", 2, emergency: true);
        s.Track(a);
        Assert.Equal(ChatIncoming.Replace, s.Incoming(e, cardReplying: false));
        Assert.Equal(e, s.Card);                 // the emergency is the card (the app gives it no auto-hide)
        Assert.Equal(["a"], Rooms(s));           // the ordinary chat folds behind it
        // The card is closed by the person: nothing was acted on, so the others go with it (they stay in the Inbox).
        Assert.Null(s.Closed(_ => true));
        Assert.Empty(s.Others);
    }

    [Fact]
    public void An_emergency_card_is_never_replaced_by_an_ordinary_chat()
    {
        var s = Stack();
        var e = Msg("e", 1, emergency: true);
        s.Track(e);
        Assert.Equal(ChatIncoming.Fold, s.Incoming(Msg("a", 2), false));
        Assert.Equal(e, s.Card);
        Assert.Equal(["a"], Rooms(s));
        // An emergency on top of an emergency also waits behind it.
        Assert.Equal(ChatIncoming.Fold, s.Incoming(Msg("e2", 3, emergency: true), false));
        Assert.Equal(e, s.Card);
        Assert.Equal(["e2", "a"], Rooms(s));
    }

    [Fact]
    public void A_card_being_replied_to_stays_even_for_an_emergency()
    {
        var s = Stack();
        var a = Msg("a", 1);
        s.Track(a);
        Assert.Equal(ChatIncoming.Fold, s.Incoming(Msg("e", 2, emergency: true), cardReplying: true));
        Assert.Equal(a, s.Card);
        Assert.Equal(["e"], Rooms(s));
    }

    [Fact]
    public void An_ordinary_newcomer_takes_the_card_and_the_old_one_folds_unless_someone_is_typing()
    {
        var s = Stack();
        s.Track(Msg("a", 1));
        Assert.Equal(ChatIncoming.Replace, s.Incoming(Msg("b", 2), false));
        Assert.Equal("/chat/b", s.Card!.Url);
        Assert.Equal(["a"], Rooms(s));
        Assert.Equal(ChatIncoming.Fold, s.Incoming(Msg("c", 3), cardReplying: true));
        Assert.Equal("/chat/b", s.Card!.Url);
        Assert.Equal(["c", "a"], Rooms(s));
    }

    [Fact]
    public void The_same_conversation_refreshes_the_card_and_never_appears_twice()
    {
        var s = Stack();
        s.Track(Msg("a", 1));
        s.Incoming(Msg("b", 2), false);   // b is the card, a waits
        var again = Msg("b", 3);
        Assert.Equal(ChatIncoming.Refresh, s.Incoming(again, false));
        Assert.Equal(again, s.Card);
        Assert.Equal(["a"], Rooms(s));
        s.Incoming(Msg("a", 4), cardReplying: true);   // a again while typing: still one row
        Assert.Equal(["a"], Rooms(s));
        Assert.Equal(T0.AddMinutes(4), s.Others[0].At);
    }

    [Fact]
    public void The_other_chats_are_ordered_by_their_time_not_by_when_they_were_folded_in()
    {
        var s = Stack();
        s.Track(Msg("card", 10, emergency: true));
        // A queue that arrives out of order (a chat that waited longer is folded in last).
        s.Incoming(Msg("new", 9), false);
        s.Incoming(Msg("old", 3), false);
        s.Incoming(Msg("mid", 6), false);
        Assert.Equal(["new", "mid", "old"], Rooms(s));
    }

    [Fact]
    public void Acting_on_the_card_promotes_the_newest_other_chat_otherwise_the_others_leave_with_it()
    {
        var s = Stack();
        s.Track(Msg("a", 1));
        s.Incoming(Msg("b", 2), true); s.Incoming(Msg("c", 3), true);
        s.PromoteNext = true;                       // Mark as read / Reply / Open
        var next = s.Closed(_ => true);
        Assert.Equal("/chat/c", next!.Url);
        Assert.Equal(["b"], Rooms(s));
        Assert.Null(s.Card);                        // the app tracks the new window with Track()
        s.Track(next);
        s.PromoteNext = true;
        Assert.Null(s.Closed(_ => false));          // Busy again: not opened, and it does not linger
        Assert.Empty(s.Others);
    }

    [Fact]
    public void Dropping_and_reading_elsewhere_remove_rows_and_the_list_is_capped()
    {
        var s = Stack(max: 3);
        s.Track(Msg("card", 99, emergency: true));
        for (var i = 1; i <= 5; i++) s.Incoming(Msg("r" + i, i), false);
        Assert.Equal(["r5", "r4", "r3"], Rooms(s));           // the oldest fall off
        Assert.True(s.Drop("/chat/r4"));
        Assert.False(s.Drop("/chat/r4"));
        Assert.True(s.RemoveWhere(c => c.Url == "/chat/r5"));
        Assert.Equal(["r3"], Rooms(s));
    }

    [Fact]
    public void E1_closed_without_acting_E2_takes_the_card_and_ordinary_chats_leave()
    {
        var s = Stack();
        var e1 = Msg("e1", 1, emergency: true); var e2 = Msg("e2", 2, emergency: true);
        s.Track(e1);
        Assert.Equal(ChatIncoming.Fold, s.Incoming(e2, false));
        s.Incoming(Msg("a", 3), false);                      // an ordinary chat folds too
        Assert.Equal(["a", "e2"], Rooms(s));
        var next = s.Closed(_ => true);                      // X on E1: no action, no promote
        Assert.Equal(e2, next);                              // E2 must not vanish
        Assert.Empty(s.Others);                              // the ordinary one left with the card
    }

    [Fact]
    public void Waiting_emergencies_stay_after_an_unacted_close_until_each_has_been_shown()
    {
        var s = Stack();
        s.Track(Msg("e1", 1, emergency: true));
        s.Incoming(Msg("e2", 2, emergency: true), false); s.Incoming(Msg("e3", 3, emergency: true), false);
        Assert.Equal("/chat/e3", s.Closed(_ => true)!.Url);   // newest emergency first
        Assert.Equal(["e2"], Rooms(s));
        s.Track(Msg("e3", 3, emergency: true));   // the app opened it
        Assert.Equal("/chat/e2", s.Closed(_ => true)!.Url);
        Assert.Empty(s.Others);
    }

    [Fact]
    public void Acted_on_promotion_prefers_a_waiting_emergency_over_a_newer_ordinary_chat()
    {
        var s = Stack();
        s.Track(Msg("card", 1));
        s.Incoming(Msg("e", 2, emergency: true), cardReplying: true);   // folds: the card is being replied to
        s.Incoming(Msg("a", 5), cardReplying: true);
        Assert.Equal(["a", "e"], Rooms(s));
        s.PromoteNext = true;
        Assert.Equal("/chat/e", s.Closed(_ => true)!.Url);
        Assert.Equal(["a"], Rooms(s));                                  // acted on: the ordinary one keeps waiting
    }

    [Fact]
    public void When_the_waiting_emergency_may_not_open_yet_nothing_lingers()
    {
        var s = Stack();
        s.Track(Msg("e1", 1, emergency: true));
        s.Incoming(Msg("e2", 2, emergency: true), false);
        Assert.Null(s.Closed(_ => false));                    // held: it is in the Inbox, not stuck behind no card
        Assert.Empty(s.Others);
    }
}
