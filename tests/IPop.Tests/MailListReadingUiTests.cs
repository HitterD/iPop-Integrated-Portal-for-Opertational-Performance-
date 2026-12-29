using Bunit;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// List rows of my own mail, the Inbox tabs, the filter popover and the empty folders (mockup ipop-mail-uiux).
public class MailListReadingUiTests
{
    private static BunitContext Ctx() { var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose; c.Services.AddScoped<OverlayStack>(); return c; }

    private static MailSummary Mine(MailRowTo? to, MailRowRead? read = null) => new(Guid.NewGuid(), Guid.NewGuid(), "RAKA MAHENDRA", "", "Report", "body",
        DateTime.UtcNow, true, false, false, 1, true, null, To: to, Read: read);

    [Fact]
    public void Row_shows_recipients_instead_of_the_sender()
    {
        using var ctx = Ctx();
        string From(MailRowTo? to) => string.Join(" ", ctx.Render<MailListRow>(p => p.Add(c => c.Item, Mine(to))).FindAll(".mlr-from.mlr-to > span, .mlr-from:not(.mlr-to)").Select(e => e.TextContent.Trim()));
        Assert.Equal("To: Adrio Pratama +2", From(new("ADRIO PRATAMA", 2)));
        Assert.Equal("To: SJA Jakarta", From(new("SJA JAKARTA", 0)));
        Assert.Equal("No recipients yet", From(new(null, 0)));
        Assert.Equal("To: 5 people", From(new(null, 5)));
        Assert.Equal("Raka Mahendra", From(null));                           // received mail, or an older API
    }

    [Theory]
    [InlineData(0, 1, "check", "", "Sent, not read yet", false)]
    [InlineData(1, 1, "check-check", "", "Read", true)]
    [InlineData(0, 2, "check", "0/2", "Read by 0 of 2", false)]
    [InlineData(3, 5, "check-check", "3/5", "Read by 3 of 5", false)]
    [InlineData(3, 3, "check-check", "3/3", "Read by 3 of 3", true)]
    [InlineData(5, 1200, "check-check", "5/1,200", "Read by 5 of 1,200", false)]
    public void Read_state_is_one_check_two_checks_or_two_green_checks(int read, int total, string icon, string text, string tip, bool green)
    {
        using var ctx = Ctx();
        var rc = ctx.Render<MailListRow>(p => p.Add(c => c.Item, Mine(new("B", 0), new(read, total)))).Find(".mlr-rc");
        Assert.Equal(icon, rc.QuerySelector("i")!.GetAttribute("data-lucide"));
        Assert.Equal(text, rc.TextContent.Trim());
        Assert.Equal(tip, rc.GetAttribute("title"));
        Assert.Equal(green, rc.ClassList.Contains("all"));
    }

    [Fact]
    public void Mail_without_read_data_has_no_check()
    {
        using var ctx = Ctx();
        Assert.Empty(ctx.Render<MailListRow>(p => p.Add(c => c.Item, Mine(new("B", 0)))).FindAll(".mlr-rc"));
    }

    [Fact]
    public void The_filter_has_no_All_or_Unread_when_the_list_has_tabs()
    {
        using var ctx = Ctx();
        bool? starred = null;
        var inbox = ctx.Render<MailFilterPop>(p => p.Add(c => c.HasTabs, true).Add(c => c.StarredChanged, (bool v) => starred = v));
        var chips = inbox.FindAll(".mfp-chip").Select(c => c.TextContent.Trim()).ToList();
        Assert.Equal(["Last 7 days", "Last 30 days", "This year", "Starred", "Has attachment"], chips);
        inbox.FindAll(".mfp-chip")[3].Click();
        Assert.True(starred);

        var sent = ctx.Render<MailFilterPop>(p => p.Add(c => c.HasTabs, false).Add(c => c.AllCount, 9));
        Assert.Equal(["All 9", "Unread 0", "Starred 0"], sent.FindAll(".mfp-chip").Take(3).Select(c => c.TextContent.Trim()));
    }

    [Fact]
    public void Tabs_show_the_unread_count_and_report_the_choice()
    {
        using var ctx = Ctx();
        bool? picked = null;
        var tabs = ctx.Render<MailListTabs>(p => p.Add(c => c.Count, 5).Add(c => c.OnPick, (bool u) => picked = u));
        Assert.Equal("Unread5", tabs.FindAll("button")[1].TextContent.Trim());
        tabs.FindAll("button")[1].Click();
        Assert.True(picked);
    }

    [Fact]
    public void Each_empty_list_has_its_own_words_and_no_keyboard_hint()
    {
        using var ctx = Ctx();
        string Text(MailFolder f, bool filtered = false, bool unread = false, string? label = null) => ctx.Render<MailEmptyList>(p => p
            .Add(c => c.Folder, f).Add(c => c.Filtered, filtered).Add(c => c.UnreadTab, unread).Add(c => c.Label, label)).Find("b").TextContent;
        var all = Enum.GetValues<MailFolder>().Select(f => Text(f)).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal("No unread mail", Text(MailFolder.Inbox, unread: true));
        Assert.Equal("No mail matches", Text(MailFolder.Sent, filtered: true));
        Assert.Equal("No mail in ICT", Text(MailFolder.Inbox, label: "ICT"));
        Assert.DoesNotContain("Press", ctx.Render<MailEmptyList>().Markup);
    }
}
