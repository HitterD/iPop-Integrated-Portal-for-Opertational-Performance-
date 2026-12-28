using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// The server's focus fields in the Notifier (notif contract §8): quietReason and mail INFO mean no pop-up, live and
/// after being offline; mass mail never pops up after being offline; Hide content says who or which app only.
/// Pure rules of src/IPop.Notifier/Core/QuietRules.cs.
public sealed class NotifierQuietTests
{
    [Theory]
    [InlineData("info")]
    [InlineData("muted")]
    [InlineData("quiet_hours")]
    [InlineData("busy")]
    [InlineData("important_only")]
    [InlineData("silent")]
    [InlineData("a_reason_added_later")]
    public void Any_quiet_reason_means_no_pop_up(string reason)
    {
        Assert.True(QuietRules.NoPopup(reason, null, null));
        Assert.True(QuietRules.NoCatchUp(reason, null, null, "mail.new", "normal"));
    }

    [Fact]
    public void An_older_server_changes_nothing()
    {
        Assert.False(QuietRules.NoPopup(null, null, null));
        Assert.False(QuietRules.NoPopup("", null, null));
        Assert.False(QuietRules.NoCatchUp(null, null, null, "mail.new", "normal"));
        Assert.False(QuietRules.NoCatchUp(null, null, null, "ticket.assigned", "high"));
    }

    [Fact]
    public void Only_a_mail_tagged_info_is_quiet_by_its_level()
    {
        Assert.True(QuietRules.NoPopup(null, "info", ["info"]));
        Assert.True(QuietRules.NoPopup(null, "info", ["urgent", "info"]));   // URGENT the reader does not take as urgent
        Assert.False(QuietRules.NoPopup(null, "kpi", ["kpi", "info"]));
        // News, memos and system notices are level "info" for the tag filter only.
        Assert.False(QuietRules.NoPopup(null, "info", null));
        Assert.False(QuietRules.NoCatchUp(null, "info", [], "news.published", "normal"));
    }

    [Fact]
    public void Mass_mail_never_pops_up_after_being_offline()
    {
        Assert.True(QuietRules.NoCatchUp(null, null, null, "mail.new", "low"));
        Assert.False(QuietRules.NoPopup(null, null, null));   // live: as before
        Assert.False(QuietRules.NoCatchUp(null, null, null, "ticket.assigned", "low"));
    }

    [Theory]
    [InlineData("mail.new", "/mail?mailId=1", "Rina Wijaya", "Rina Wijaya", "New email")]
    [InlineData("chat.message", "/chat/1", "Rina Wijaya", "Rina Wijaya", "New message")]
    [InlineData("chat.mention", "/chat/1", "Rina Wijaya", "Rina Wijaya", "New message")]
    [InlineData("ticket.message_created", "/tickets/1", "Printer in finance", "iDesk", "New update")]
    [InlineData("meeting.invited", "/calls?meeting=1", "Payroll review", "Calendar", "New update")]
    [InlineData("news.published", "/news/1", "New office hours", "News & Memos", "New update")]
    [InlineData("project.task_assigned", "/projects/1?task=2", "Close the books", "Projects", "New update")]
    [InlineData("system.epop_import", "/mail", "Your history is ready", "iPop", "New update")]
    public void Hide_content_says_who_or_which_app_only(string type, string url, string title, string expectedTitle, string expectedBody) =>
        Assert.Equal((expectedTitle, expectedBody, true), QuietRules.Shown(type, url, title, "Salary figures for March", hide: true));

    [Fact]
    public void Emergencies_and_people_without_hide_content_read_in_full()
    {
        Assert.Equal(("Ops", "Evacuate", false), QuietRules.Shown("chat.emergency", "/chat/1", "Ops", "Evacuate", hide: true));
        Assert.Equal(("Rina", "Salary figures", false), QuietRules.Shown("mail.new", "/mail", "Rina", "Salary figures", hide: false));
    }
}
