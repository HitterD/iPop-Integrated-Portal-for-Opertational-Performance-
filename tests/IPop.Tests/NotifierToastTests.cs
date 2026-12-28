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

    [Fact]
    public void Urgent_and_leader_mail_go_straight_to_the_inbox_when_paused()
    {
        Assert.True(PopupPolicy.StraightToInbox(urgentMail: true, mail: true, fromLeaderOrVip: false));
        Assert.True(PopupPolicy.StraightToInbox(urgentMail: false, mail: true, fromLeaderOrVip: true));
        Assert.False(PopupPolicy.StraightToInbox(urgentMail: false, mail: false, fromLeaderOrVip: true)); // waits for the pause to end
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
}
