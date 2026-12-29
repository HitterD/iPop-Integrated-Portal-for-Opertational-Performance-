using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// Stage 3 toasts: which pop-ups come while paused or busy, the tag labels, and the 08:00 / 13:00 summary's words.
/// Pure rules of src/IPop.Notifier/Core/PopupPolicy.cs, QuietRules.cs and DigestText.cs.
public sealed class NotifierToastTests
{
    [Theory]
    // eventType, needsAction, breakThrough, urgentMail, mail, leader → pause, busy
    [InlineData("mail.new", true, true, true, true, false, false, false)]    // URGENT: never breaks through
    [InlineData("mail.new", true, true, true, true, true, false, false)]
    [InlineData("mail.new", true, true, false, true, true, false, true)]     // leader/VIP mail waits through a pause (Q53)
    [InlineData("mail.new", true, true, false, true, false, true, true)]     // High mail from a colleague: as before
    [InlineData("chat.message", true, true, false, false, true, true, true)] // a leader's chat: as before
    [InlineData("chat.message", false, true, false, false, false, false, false)]
    [InlineData("mail.new", true, false, false, true, false, false, false)]  // "break through" off
    [InlineData("chat.emergency", true, false, false, false, false, true, true)] // an emergency always shows
    public void What_breaks_through_a_pause_and_busy(string type, bool needsAction, bool breakThrough, bool urgent, bool mail, bool leader, bool pause, bool busy)
    {
        Assert.Equal(pause, PopupPolicy.BreaksPause(type, needsAction, breakThrough, urgent, mail, leader));
        Assert.Equal(busy, PopupPolicy.BreaksBusy(type, needsAction, breakThrough, urgent));
    }

    [Theory]
    [InlineData("system.digest", "windows", "stack")]
    [InlineData("system.digest", "stack", "stack")]
    [InlineData("mail.new", "windows", "windows")]
    [InlineData("chat.message", "stack", "stack")]
    public void The_summary_is_a_small_card_in_every_popup_style(string type, string style, string shown) =>
        Assert.Equal(shown, PopupPolicy.StyleFor(type, style));

    [Fact]
    public void Urgent_and_leader_mail_go_straight_to_the_inbox_when_paused()
    {
        Assert.True(PopupPolicy.StraightToInbox(urgentMail: true, mail: true, fromLeaderOrVip: false));
        Assert.True(PopupPolicy.StraightToInbox(urgentMail: false, mail: true, fromLeaderOrVip: true));
        Assert.False(PopupPolicy.StraightToInbox(urgentMail: false, mail: false, fromLeaderOrVip: true)); // waits for the pause to end
    }

    private sealed record Waiting(string Name, bool Breaks = false, bool Held = false, bool Inbox = false);

    private static (string? Next, string ToInbox, string Left) Pick(bool paused, params Waiting[] queue)
    {
        var (next, toInbox, left) = PopupPolicy.Pick(queue, w => PopupPolicy.FateOf(paused, w.Breaks, w.Inbox, w.Held), w => w.Name.StartsWith("emergency"));
        return (next?.Name, string.Join(",", toInbox.Select(w => w.Name)), string.Join(",", left.Select(w => w.Name)));
    }

    [Fact]
    public void A_held_one_at_the_front_does_not_block_the_ones_behind_it()
    {
        // Busy screen: URGENT waits, the High mail behind it shows.
        Assert.Equal(("high", "", "urgent,colleague"), Pick(false, new Waiting("urgent", Held: true), new Waiting("high", Breaks: true), new Waiting("colleague", Held: true)));
        // An emergency of a later batch comes out first, over an earlier one that may show too.
        Assert.Equal(("emergency", "", "urgent,high"), Pick(false, new Waiting("urgent", Held: true), new Waiting("high", Breaks: true), new Waiting("emergency", Breaks: true)));
        // Nothing may show: everything stays, in order.
        Assert.Equal((null, "", "urgent,colleague"), Pick(false, new Waiting("urgent", Held: true), new Waiting("colleague", Held: true)));
        Assert.Equal((null, "", ""), Pick(false));
    }

    [Fact]
    public void While_paused_urgent_leaves_for_the_inbox_and_the_emergency_behind_it_shows() =>
        Assert.Equal(("emergency", "urgent", "approval"), Pick(true,
            new Waiting("urgent", Inbox: true), new Waiting("approval"), new Waiting("emergency", Breaks: true)));

    [Fact]
    public void A_held_pop_up_is_not_released_while_pop_ups_are_paused()
    {
        Assert.False(PopupPolicy.MayShow(paused: true, breaksPause: false, held: false));   // URGENT held by Busy, now paused
        Assert.True(PopupPolicy.MayShow(paused: false, breaksPause: false, held: false));   // the pause ended
        Assert.False(PopupPolicy.MayShow(paused: false, breaksPause: true, held: true));    // still busy
        Assert.True(PopupPolicy.MayShow(paused: true, breaksPause: true, held: false));     // an emergency
    }

    [Fact]
    public void The_summary_leaves_out_kinds_muted_since()
    {
        Assert.True(DigestText.Counted("important_only", null, "mail.new", "/mail?mailId=1", "mail"));
        Assert.False(DigestText.Counted("important_only", "mail", "mail.new", "/mail?mailId=1", "mail"));
        Assert.False(DigestText.Counted("busy", "news, chat", "chat.message", "/chat/1", "chat"));
        Assert.True(DigestText.Counted("busy", "news", "chat.message", "/chat/1", "chat"));
        Assert.False(DigestText.Counted("muted", null, "mail.new", "/mail", "mail"));
    }

    [Fact]
    public void Each_pc_waits_a_few_seconds_of_its_own_before_reading_for_the_summary()
    {
        var random = new Random(1);
        var waits = Enumerable.Range(0, 200).Select(_ => DigestText.ReadDelayMs(random)).ToList();
        Assert.All(waits, ms => Assert.InRange(ms, 1000, 7999));
        Assert.True(waits.Distinct().Count() > 100);
    }

    [Fact]
    public void Toasts_name_the_tags_and_drop_the_typed_prefix()
    {
        Assert.Equal("URGENT", QuietRules.TagLabel(["urgent"]));
        Assert.Equal("SIGN · KPI", QuietRules.TagLabel(["sign", "kpi"]));
        Assert.Null(QuietRules.TagLabel([]));
        Assert.Null(QuietRules.TagLabel(null));
        Assert.Equal("Boiler alarm", QuietRules.StripTags("[URGENT] [SIGN] Boiler alarm", ["urgent", "sign"]));
        Assert.Equal("Boiler alarm", QuietRules.StripTags("[urgent]Boiler alarm", ["urgent"]));
        Assert.Equal("[URGENT] typed by hand", QuietRules.StripTags("[URGENT] typed by hand", null));
        Assert.Equal("Re: [URGENT] later", QuietRules.StripTags("Re: [URGENT] later", ["urgent"]));
    }

    [Fact]
    public void The_summary_says_how_many_where_and_since_when()
    {
        var by = new Dictionary<string, int> { ["news"] = 1, ["mail"] = 5, ["tickets"] = 2, ["chat"] = 4 };
        Assert.Equal("12 quiet updates", DigestText.Title(12));
        Assert.Equal("1 quiet update", DigestText.Title(1));
        Assert.Equal("5 mail · 4 chat · 2 iDesk · 1 news", DigestText.Categories(by));
        Assert.Equal("", DigestText.Categories(null));
        var now = new DateTime(2026, 12, 28, 13, 0, 0);   // a Monday
        Assert.Equal("Since 08:00. Nothing in here needs you right now.", DigestText.Note(new DateTime(2026, 12, 28, 8, 0, 0), 0, now));
        Assert.Equal("Since Fri 16:10. 2 of them need action.", DigestText.Note(new DateTime(2026, 12, 25, 16, 10, 0), 2, now));
        Assert.Equal("1 of them needs action.", DigestText.Note(null, 1, now));
        Assert.Equal("", DigestText.Note(null, null, now));     // rows unreadable: nothing is claimed
    }

    [Theory]
    [InlineData("important_only", true)]
    [InlineData("quiet_hours", true)]
    [InlineData("busy", true)]
    [InlineData("info", false)]
    [InlineData("muted", false)]
    [InlineData("silent", false)]
    [InlineData(null, false)]
    public void The_summary_covers_what_the_server_counts(string? reason, bool counted) => Assert.Equal(counted, DigestText.Counted(reason));

    /// pushHeld: a mention, or anything while Busy, where quietReason stays empty. Null = an older server.
    [Theory]
    [InlineData(null, "quiet_hours", true)]
    [InlineData(null, "busy", true)]
    [InlineData(null, null, false)]
    [InlineData(null, "muted", false)]
    [InlineData("info", null, false)]
    [InlineData("busy", null, true)]
    public void The_summary_covers_what_only_missed_its_push(string? reason, string? pushHeld, bool counted) =>
        Assert.Equal(counted, DigestText.Counted(reason, pushHeld));

    [Fact]
    public void A_held_back_push_of_a_muted_kind_is_left_out_too()
    {
        Assert.True(DigestText.Counted(null, null, "chat.mention", "/chat/1?jump=2", "chat", "quiet_hours"));
        Assert.False(DigestText.Counted(null, "mail", "mail.new", "/mail?mailId=1", "mail", "busy"));
    }
}
