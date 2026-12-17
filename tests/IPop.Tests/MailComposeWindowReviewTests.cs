using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Review fixes of PR #94: Directory lookup privacy, template subject with tags, schedule presets in the past, "Not saved".
public sealed class MailComposeWindowReviewTests
{
    // ── member-lookup: no NIK for a normal user, and no searching by NIK ──

    private static (TestDb Db, User A, User B) TwoUsers()
    {
        var t = new TestDb();
        var a = t.AddUser("A1"); a.Name = "Budi Santoso"; a.Position = "Head of ICT"; a.Email = "budi@santos.co.id";
        var b = t.AddUser("B2"); b.Name = "Rina Wijaya"; b.Position = "Finance Manager";
        t.Db.SaveChanges();
        return (t, a, b);
    }

    [Fact]
    public async Task Lookup_by_user_id_gives_a_normal_user_an_empty_Nik_and_no_position()
    {
        var (t, a, _) = TwoUsers();
        using var _t = t;
        var row = Assert.Single(await DirectoryPeople.LookupMembersCore(null, [a.Id], admin: false, t.Db, default));
        Assert.Equal(a.Id, row.UserId);
        Assert.Equal("", row.Nik);
        Assert.Null(row.Position);
        Assert.Equal("Budi Santoso", row.Name);
        Assert.Equal("budi@santos.co.id", row.Email);
    }

    [Fact]
    public async Task A_normal_user_cannot_probe_people_by_NIK_through_the_lookup()
    {
        var (t, a, _) = TwoUsers();
        using var _t = t;
        Assert.Empty(await DirectoryPeople.LookupMembersCore(["A1", "B2"], null, admin: false, t.Db, default));
        // A NIK next to a user id adds nobody for a normal user: only the id is honoured.
        var rows = await DirectoryPeople.LookupMembersCore(["B2"], [a.Id], admin: false, t.Db, default);
        Assert.Equal(a.Id, Assert.Single(rows).UserId);
    }

    [Fact]
    public async Task An_admin_may_look_up_by_NIK_and_gets_the_NIK_and_position()
    {
        var (t, a, b) = TwoUsers();
        using var _t = t;
        var rows = await DirectoryPeople.LookupMembersCore(["A1"], [b.Id], admin: true, t.Db, default);
        Assert.Equal(["A1", "B2"], rows.Select(r => r.Nik).Order());
        Assert.Equal("Head of ICT", rows.Single(r => r.Nik == "A1").Position);
        Assert.Equal(a.Id, rows.Single(r => r.Nik == "A1").UserId);
    }

    [Fact]
    public void Rows_built_from_a_reply_or_an_email_link_carry_the_user_id()
    {
        var sender = Guid.NewGuid();
        var other = Guid.NewGuid();
        var d = ReplyDetail(sender, other);
        var plan = MailAddressing.ForReply(d, "ME", all: true);
        Assert.Equal(sender, Assert.Single(plan.To).UserId);
        Assert.Equal(other, Assert.Single(plan.Cc).UserId);
    }

    private static MailDetail ReplyDetail(Guid senderId, Guid otherId) => new(
        Guid.NewGuid(), senderId, "Rina Wijaya", "N-RINA", "Q4", "<p>x</p>", true, null,
        DateTime.UtcNow, null, null, 1, false, true, "inbox", null, null,
        [new IPop.Web.Services.MailRecipient(Guid.NewGuid(), "Me", "ME", "me@t.co", "to"), new IPop.Web.Services.MailRecipient(otherId, "Agus Pratama", "N-AGUS", "agus@t.co", "cc")],
        [], [])
    { RecipientTotal = 2 };

    // ── template subject ──

    private static readonly MailTagDto Kpi = new(Guid.NewGuid(), "KPI", "#3a86c8", null, true, 10);
    private static readonly MailTagDto Sign = new(Guid.NewGuid(), "SIGN", "#2e9e5b", null, true, 20);
    private static Func<string?, TaggedSubject> Parser() => s => MailSubjectTags.Parse(s, MailSubjectTags.Index([Kpi, Sign], []));

    [Fact]
    public void A_template_subject_with_a_tag_never_doubles_a_picked_chip()
    {
        var (tags, text) = MailSubjectPrefix.FromTemplate([Kpi], "[KPI] Monthly report", Parser());
        Assert.Equal(["KPI"], tags.Select(t => t.Name));
        Assert.Equal("Monthly report", text);
        Assert.Equal("[KPI] Monthly report", MailSubjectPrefix.Build(tags, text));
    }

    [Fact]
    public void A_template_subject_tag_joins_the_chips_and_plain_text_is_untouched()
    {
        var (tags, text) = MailSubjectPrefix.FromTemplate([Kpi], "[SIGN] Please sign", Parser());
        Assert.Equal(["KPI", "SIGN"], tags.Select(t => t.Name));
        Assert.Equal("Please sign", text);
        var (none, plain) = MailSubjectPrefix.FromTemplate([], "Weekly update", Parser());
        Assert.Empty(none);
        Assert.Equal("Weekly update", plain);
        // An unknown bracket stays text; the chip limit is respected.
        Assert.Equal("[External] hi", MailSubjectPrefix.FromTemplate([], "[External] hi", Parser()).Text);
        var full = Enumerable.Range(0, MailSubjectTags.MaxChips).Select(i => new MailTagDto(Guid.NewGuid(), "T" + i, "#3a86c8", null, false, i)).ToList();
        Assert.Equal(MailSubjectTags.MaxChips, MailSubjectPrefix.FromTemplate(full, "[KPI] x", Parser()).Tags.Count);
    }

    // ── schedule presets are checked when picked ──

    [Theory]
    [InlineData(10, 0, true)]
    [InlineData(14, 59, true)]
    [InlineData(15, 0, false)]
    [InlineData(21, 30, false)]
    public void Later_today_is_offered_only_while_16_00_is_more_than_an_hour_away(int h, int m, bool offered)
        => Assert.Equal(offered, MailSchedulePresets.LaterTodayOffered(new DateTime(2026, 12, 18, h, m, 0)));

    [Fact]
    public void A_preset_that_is_no_longer_in_the_future_is_refused_when_picked()
    {
        var menuOpenedAt = new DateTime(2026, 12, 18, 14, 50, 0);
        Assert.Equal(new DateTime(2026, 12, 18, 16, 0, 0), MailSchedulePresets.Target(MailSchedulePresets.LaterToday, menuOpenedAt));
        // The menu stayed open: at 16:05 "Later today" is in the past and nothing is scheduled.
        Assert.Null(MailSchedulePresets.Target(MailSchedulePresets.LaterToday, new DateTime(2026, 12, 18, 16, 5, 0)));
        Assert.Null(MailSchedulePresets.Target(MailSchedulePresets.LaterToday, new DateTime(2026, 12, 18, 15, 59, 30)));   // under a minute away
        // Tomorrow's presets are always ahead, also late in the evening.
        var late = new DateTime(2026, 12, 18, 23, 59, 0);
        Assert.Equal(new DateTime(2026, 12, 19, 8, 0, 0), MailSchedulePresets.Target(MailSchedulePresets.TomorrowMorning, late));
        Assert.Equal(new DateTime(2026, 12, 19, 13, 0, 0), MailSchedulePresets.Target(MailSchedulePresets.TomorrowAfternoon, late));
    }

    [Fact]
    public void A_custom_time_must_still_be_ahead()
    {
        var now = new DateTime(2026, 12, 18, 10, 0, 0);
        Assert.False(MailSchedulePresets.IsInFuture(now.AddMinutes(-5), now));
        Assert.False(MailSchedulePresets.IsInFuture(now.AddSeconds(30), now));
        Assert.True(MailSchedulePresets.IsInFuture(now.AddHours(2), now));
    }

    // ── draft pill ──

    [Fact]
    public void The_draft_pill_says_Not_saved_after_a_failed_autosave_instead_of_an_old_time()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var failed = ctx.Render<MailDraftPill>(p => p.Add(c => c.SavedAt, new DateTime(2026, 12, 18, 14, 32, 0)).Add(c => c.Failed, true));
        var text = failed.Find(".mc-saved").TextContent;
        Assert.Contains("Not saved", text);
        Assert.DoesNotContain("14:32", text);
        Assert.Contains("failed", failed.Find(".mc-saved").ClassList);
        // Saving still wins while a retry is running; a good save shows the time again.
        Assert.Contains("Saving", ctx.Render<MailDraftPill>(p => p.Add(c => c.Saving, true).Add(c => c.Failed, true)).Find(".mc-saved").TextContent);
        Assert.Contains("14:33", ctx.Render<MailDraftPill>(p => p.Add(c => c.SavedAt, new DateTime(2026, 12, 18, 14, 33, 0))).Find(".mc-saved").TextContent);
    }
}
