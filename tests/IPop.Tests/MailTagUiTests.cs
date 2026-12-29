using Bunit;
using IPop.Application.Mail;
using IPop.Web.Components.Admin;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// What the reader sees for subject tags: square chips in the list row, the sidebar Tags section, and the Admin menu entry.
public sealed class MailTagUiTests
{
    private static readonly MailTagDto Kpi = new(Guid.NewGuid(), "KPI", "#3a86c8", "Performance targets", true, 10);
    private static readonly MailTagDto Sign = new(Guid.NewGuid(), "SIGN", "#2e9e5b", "Needs a signature", true, 20);
    private static readonly MailTagDto Team = new(Guid.NewGuid(), "Team", "#d19a2a", null, false, 100);

    private static MailSummary Row(string subject) => new(Guid.NewGuid(), Guid.NewGuid(), "Rina Wijaya", "N1", subject, "snippet", DateTime.UtcNow,
        false, false, false, 1, true, null);

    private static Func<string?, TaggedSubject> Parser(params MailTagDto[] tags)
    {
        var known = MailSubjectTags.Index(tags.Where(t => t.IsOfficial), tags.Where(t => !t.IsOfficial));
        return s => MailSubjectTags.Parse(s, known);
    }

    private static BunitContext Ctx()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        return ctx;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_shows_known_tags_as_chips_and_drops_them_from_the_subject_text(bool comfortable)
    {
        using var ctx = Ctx();
        var row = ctx.Render<MailListRow>(p => p.Add(c => c.Item, Row("[urgent][Team] Weekly [KPI] notes")).Add(c => c.Comfortable, comfortable)
            .Add(c => c.ParseSubject, Parser(Kpi, Sign, Team, new MailTagDto(Guid.NewGuid(), "URGENT", "#e5372b", null, true, 40))));
        Assert.Equal(["URGENT", "Team"], row.FindAll(".mlr-tx .mtag").Select(e => e.TextContent).ToArray());
        Assert.Equal("Weekly [KPI] notes", row.Find(".mlr-tx b").TextContent);
        Assert.Contains("--c:#d19a2a", row.FindAll(".mtag")[1].GetAttribute("style"));
    }

    [Fact]
    public void Without_a_parser_or_known_tags_the_subject_is_shown_exactly_as_sent()
    {
        using var ctx = Ctx();
        var plain = ctx.Render<MailListRow>(p => p.Add(c => c.Item, Row("[KPI] Q4")));
        Assert.Empty(plain.FindAll(".mtag"));
        Assert.Equal("[KPI] Q4", plain.Find(".mlr-tx b").TextContent);
        var unknown = ctx.Render<MailListRow>(p => p.Add(c => c.Item, Row("[External] Invoice")).Add(c => c.ParseSubject, Parser(Kpi)));
        Assert.Empty(unknown.FindAll(".mtag"));
        Assert.Equal("[External] Invoice", unknown.Find(".mlr-tx b").TextContent);
    }

    [Fact]
    public void The_sidebar_lists_official_tags_then_my_tags_as_rows_with_unread_counts_and_picks_on_click()
    {
        using var ctx = Ctx();
        string? picked = null;
        var side = ctx.Render<MailTagSidebar>(p => p
            .Add(c => c.Official, new[] { Kpi, Sign }).Add(c => c.Mine, new[] { Team })
            .Add(c => c.Unread, new Dictionary<Guid, int> { [Kpi.Id] = 2, [Team.Id] = 1 })
            .Add(c => c.Active, "kpi")
            .Add(c => c.OnPick, (string n) => picked = n));
        Assert.DoesNotContain("Official", side.Markup);
        Assert.Equal("My tags", side.Find(".mtag-mine").TextContent);
        var rows = side.FindAll(".mtag-tn");
        Assert.Equal(3, rows.Count);
        Assert.Contains("on", rows[0].ClassList);                         // KPI is the active filter (case-insensitive)
        Assert.DoesNotContain("on", rows[1].ClassList);
        Assert.Equal("2", rows[0].QuerySelector(".mlx-n")!.TextContent);
        Assert.Null(rows[1].QuerySelector(".mlx-n"));                      // nothing unread: no number
        Assert.Empty(side.FindAll(".mtag"));                               // rows like folders: a dot and the name, no chip
        rows[2].Click();
        Assert.Equal("Team", picked);
    }

    [Fact]
    public void My_tags_heading_needs_a_tag_and_a_folded_section_keeps_the_active_tag_and_the_add_button()
    {
        using var ctx = Ctx();
        var folds = 0;
        var side = ctx.Render<MailTagSidebar>(p => p.Add(c => c.Official, new[] { Kpi, Sign }).Add(c => c.OnManage, () => { }).Add(c => c.OnFold, () => folds++));
        Assert.Empty(side.FindAll(".mtag-mine"));
        Assert.Equal("true", side.Find(".mtag-fold").GetAttribute("aria-expanded"));
        side.Find(".mtag-fold").Click();
        Assert.Equal(1, folds);

        side.Render(p => p.Add(c => c.Folded, true));
        Assert.Empty(side.FindAll(".mtag-tn"));
        Assert.Single(side.FindAll("[aria-label='Manage my tags']"));
        side.Render(p => p.Add(c => c.Active, "sign"));
        Assert.Equal("SIGN", Assert.Single(side.FindAll(".mtag-tn")).QuerySelector(".lbl")!.TextContent);

        var sheet = ctx.Render<IPop.Web.Components.Phone.Mail.MailTagSheetSection>(p => p.Add(c => c.Official, new[] { Kpi }).Add(c => c.Folded, true));
        Assert.Empty(sheet.FindAll(".ph-row"));
        var strip = ctx.Render<MailTagStrip>(p => p.Add(c => c.Official, new[] { Kpi }));
        Assert.Equal("All tags", strip.Find(".mtag-sb").TextContent);
    }

    [Fact]
    public void The_phone_sheet_variant_uses_the_sheet_row_style_and_a_chip_is_a_button_only_when_clickable()
    {
        using var ctx = Ctx();
        var sheet = ctx.Render<IPop.Web.Components.Phone.Mail.MailTagSheetSection>(p => p.Add(c => c.Official, new[] { Kpi }).Add(c => c.Mine, new[] { Team }));
        Assert.Equal(2, sheet.FindAll(".ph-row").Count);

        var still = ctx.Render<MailTagChip>(p => p.Add(c => c.Tag, Kpi));
        Assert.Empty(still.FindAll("button"));
        Assert.Contains("Performance targets", still.Find(".mtag").GetAttribute("title"));
        var clickable = ctx.Render<MailTagChip>(p => p.Add(c => c.Tag, Kpi).Add(c => c.OnClick, () => { }));
        Assert.Single(clickable.FindAll("button.mtag"));
    }

    [Fact]
    public void The_Admin_console_has_a_Mail_section_for_admins_only()
    {
        var mail = Assert.Single(AdminSections.All, s => s.Slug == "mail");
        Assert.Null(mail.Permission);                                     // no permission = Admin-only
        Assert.Contains("mail", AdminSections.Visible(true, _ => false).Select(s => s.Slug));
        Assert.DoesNotContain("mail", AdminSections.Visible(false, _ => true).Select(s => s.Slug));
    }
}
