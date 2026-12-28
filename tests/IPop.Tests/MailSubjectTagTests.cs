using IPop.Application.Mail;
using Xunit;

namespace IPop.Tests;

/// Subject tags: which brackets at the front of a subject become chips, and the name/colour rules.
public sealed class MailSubjectTagTests
{
    private static MailTagDto Tag(string name, bool official = true, bool active = true) =>
        new(Guid.NewGuid(), name, "#3a86c8", official ? $"{name} meaning" : null, official, 0, active);

    private static IReadOnlyDictionary<string, MailTagDto> Known(params MailTagDto[] tags) =>
        MailSubjectTags.Index(tags.Where(t => t.IsOfficial), tags.Where(t => !t.IsOfficial));

    // ── parsing ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("[KPI] Q4 target", "KPI", "Q4 target")]
    [InlineData("[kpi] Q4 target", "KPI", "Q4 target")]
    [InlineData("  [Kpi]Q4 target", "KPI", "Q4 target")]
    [InlineData("[ KPI ] Q4", "KPI", "Q4")]
    public void A_known_tag_at_the_front_becomes_a_chip_and_leaves_the_text(string subject, string tag, string text)
    {
        var p = MailSubjectTags.Parse(subject, Known(Tag("KPI"), Tag("SIGN")));
        Assert.Equal(tag, Assert.Single(p.Tags).Name.ToUpperInvariant());
        Assert.Equal(text, p.Text);
    }

    [Fact]
    public void Several_tags_in_a_row_all_count_in_order()
    {
        var p = MailSubjectTags.Parse("[URGENT][sign] PR-2291 needs signature", Known(Tag("KPI"), Tag("SIGN"), Tag("URGENT")));
        Assert.Equal(["URGENT", "SIGN"], p.Tags.Select(t => t.Name).ToArray());
        Assert.Equal("PR-2291 needs signature", p.Text);
    }

    [Theory]
    [InlineData("[External] Invoice INV-2209")]       // not a known tag
    [InlineData("Invoice [KPI] later")]               // not at the front
    [InlineData("[Unknown][KPI] x")]                  // an unknown bracket first stops the run
    [InlineData("KPI] broken")]
    [InlineData("[KPI broken")]
    [InlineData("")]
    public void Anything_else_stays_plain_text(string subject)
    {
        var p = MailSubjectTags.Parse(subject, Known(Tag("KPI")));
        Assert.Empty(p.Tags);
        Assert.Equal(subject, p.Text);
    }

    [Fact]
    public void A_bracket_that_is_not_a_tag_ends_the_run_and_stays_in_the_text()
    {
        var p = MailSubjectTags.Parse("[KPI][External] hi", Known(Tag("KPI")));
        Assert.Equal("KPI", Assert.Single(p.Tags).Name);
        Assert.Equal("[External] hi", p.Text);
    }

    [Fact]
    public void A_reply_prefix_does_not_hide_the_tag_and_stays_in_the_text()
    {
        var p = MailSubjectTags.Parse("Re: Fwd: [KPI] Q4", Known(Tag("KPI")));
        Assert.Equal("KPI", Assert.Single(p.Tags).Name);
        Assert.Equal("Re: Fwd: Q4", p.Text);
    }

    /// A reply to "[KPI] Q4" that gets its own tag is sent as "[SIGN] Re: [KPI] Q4": the first tag used to hide the second.
    [Theory]
    [InlineData("[SIGN] Re: [KPI] Q4", "SIGN,KPI", "Re: Q4")]
    [InlineData("[SIGN] Re: Fwd: [KPI][URGENT] Q4", "SIGN,KPI,URGENT", "Re: Fwd: Q4")]
    [InlineData("[SIGN] Re: [SIGN] Q4", "SIGN", "Re: Q4")]
    [InlineData("[SIGN] Re: [External] Q4", "SIGN", "Re: [External] Q4")]
    [InlineData("[SIGN] Re: Q4", "SIGN", "Re: Q4")]
    public void A_new_tag_on_a_reply_keeps_the_tags_of_the_original(string subject, string tags, string text)
    {
        var p = MailSubjectTags.Parse(subject, Known(Tag("KPI"), Tag("SIGN"), Tag("URGENT")));
        Assert.Equal(tags, string.Join(",", p.Tags.Select(t => t.Name)));
        Assert.Equal(text, p.Text);
    }

    [Fact]
    public void A_tag_that_is_off_or_unknown_is_not_recognised()
    {
        var off = Tag("KPI", active: false);
        Assert.Empty(MailSubjectTags.Parse("[KPI] x", Known(off)).Tags);
        Assert.Empty(MailSubjectTags.Parse("[KPI] x", null).Tags);
    }

    [Fact]
    public void Personal_tags_count_and_an_official_tag_wins_a_name_clash()
    {
        var official = Tag("TEAM");
        var mine = Tag("Team", official: false);
        var mineOnly = Tag("Budget", official: false);
        var p = MailSubjectTags.Parse("[team][budget] weekly", Known(official, mine, mineOnly));
        Assert.Equal([official.Id, mineOnly.Id], p.Tags.Select(t => t.Id).ToArray());
    }

    [Fact]
    public void The_same_tag_twice_shows_one_chip_and_the_chip_count_is_capped()
    {
        var twice = MailSubjectTags.Parse("[KPI][kpi] x", Known(Tag("KPI")));
        Assert.Single(twice.Tags);
        var names = Enumerable.Range(1, 8).Select(i => Tag($"T{i}")).ToArray();
        var many = MailSubjectTags.Parse(string.Concat(names.Select(n => $"[{n.Name}]")) + " rest", Known(names));
        Assert.Equal(MailSubjectTags.MaxChips, many.Tags.Count);
        Assert.StartsWith("[T6]", many.Text);
    }

    [Theory]
    [InlineData("KPI", true)]
    [InlineData("Team Alpha", true)]
    [InlineData("  q4-plan  ", true)]
    [InlineData("12345678901234567890", true)]       // 20 characters
    [InlineData("123456789012345678901", false)]     // 21
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("KPI]", false)]
    [InlineData("a<b", false)]
    [InlineData("---", false)]                        // no letter or digit
    [InlineData("a_b", false)]
    public void Tag_names_are_letters_numbers_spaces_and_dashes_up_to_20(string raw, bool ok)
        => Assert.Equal(ok, MailSubjectTags.TryCleanName(raw, out _));

    [Fact]
    public void Colours_come_only_from_the_palette()
    {
        Assert.Equal("#3a86c8", MailSubjectTags.NormalizeColor(" #3A86C8 "));
        Assert.Null(MailSubjectTags.NormalizeColor("#123456"));
        Assert.Null(MailSubjectTags.NormalizeColor("red"));
        Assert.Null(MailSubjectTags.NormalizeColor(null));
    }
}
