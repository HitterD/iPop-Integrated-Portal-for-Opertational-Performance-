using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using Xunit;

namespace IPop.Tests;

/// Official tags as data (BIGIS 473): only what was picked from the Tag menu counts, on every way a mail can leave.
public sealed class MailOfficialTagTests : IDisposable
{
    private static readonly Guid Kpi = MailOfficialTags.Kpi, Sign = MailOfficialTags.Sign, Info = MailOfficialTags.Info, Urgent = MailOfficialTags.Urgent;

    private readonly TestDb t = new();
    private readonly User a, b;
    private readonly MailService svc;

    public MailOfficialTagTests()
    {
        a = t.AddUser("A"); b = t.AddUser("B");
        svc = new MailService(t.Db);
    }

    public void Dispose() => t.Dispose();

    private ComposeMailRequest Req(string subject, params Guid[] tags) => new(subject, "<p>x</p>", [b.Id.ToString()], [], [], OfficialTagIds: tags);
    private async Task<string[]> TagsOf(Guid? mailId)
    {
        await using var db = t.Verify();
        return (await MailTagCatalog.OfficialOnMailAsync(db, mailId!.Value, default)).Select(x => x.Name).ToArray();
    }
    private string SubjectOf(Guid? id) { using var db = t.Verify(); return db.Mails.Single(m => m.Id == id).Subject; }
    private void Switch(Guid id, bool on) { t.Db.MailTags.Single(x => x.Id == id).IsActive = on; t.Db.SaveChanges(); t.Db.ChangeTracker.Clear(); }

    [Fact]
    public async Task The_four_meanings_hang_on_the_seeded_ids_whatever_the_tag_is_called()
    {
        var seeded = await MailTagCatalog.OfficialAsync(t.Db, false, default);
        Assert.Equal([("KPI", Kpi), ("SIGN", Sign), ("INFO", Info), ("URGENT", Urgent)], seeded.Select(x => (x.Name, x.Id)));
        var renamed = seeded.Single(x => x.Id == Urgent) with { Name = "ASAP" };
        var impostor = new MailTagDto(Guid.NewGuid(), "URGENT", "#e5372b", null, true, 1);
        Assert.Equal([Urgent, impostor.Id], MailOfficialTags.StrongestFirst([impostor, renamed]).Select(x => x.Id));
        Assert.True(IPop.Web.Services.MailTagEffect.Of(renamed)!.Hot);
        Assert.Null(IPop.Web.Services.MailTagEffect.Of(impostor));
    }

    // ── send ──

    [Fact]
    public async Task Picked_tags_are_stored_once_strongest_first_and_readers_get_them()
    {
        var r = await svc.SendAsync(a.Id, Req("[KPI][INFO][URGENT] x", Kpi, Info, Urgent, Kpi), default);
        Assert.True(r.Success);
        Assert.Equal(["URGENT", "KPI", "INFO"], await TagsOf(r.MailId));
        Assert.Equal([Urgent, Kpi, Info], (await svc.GetAsync(b.Id, r.MailId!.Value, default))!.OfficialTagIds);
    }

    [Fact]
    public async Task Typed_text_personal_tags_and_an_older_client_store_nothing()
    {
        await new MailTagManager(t.Db).CreateMineAsync(a.Id, "Team", "#d19a2a", default);
        var typed = await svc.SendAsync(a.Id, Req("[URGENT][Team] x"), default);
        var old = await svc.SendAsync(a.Id, Req("[URGENT] x") with { OfficialTagIds = null }, default);
        Assert.Empty(await TagsOf(typed.MailId));
        Assert.Empty(await TagsOf(old.MailId));
        Assert.Equal("[URGENT][Team] x", SubjectOf(typed.MailId));     // what was typed is still sent as typed
    }

    [Fact]
    public async Task A_personal_unknown_or_switched_off_tag_is_refused_and_nothing_is_sent()
    {
        var mine = (await new MailTagManager(t.Db).CreateMineAsync(a.Id, "Team", "#d19a2a", default)).Tag!.Id;
        Switch(Info, false);
        foreach (var bad in new[] { mine, Guid.NewGuid(), Info })
        {
            var r = await svc.SendAsync(a.Id, Req("x", Kpi, bad), default);
            Assert.Equal("invalid_official_tag", r.Error);
            Assert.Contains("no longer available", MailEndpoints.SendErrorMessage(r));
        }
        Assert.Equal("too_many_tags", (await svc.SendAsync(a.Id, Req("x", [.. Enumerable.Range(0, 6).Select(_ => Guid.NewGuid())]), default)).Error);
        Assert.Empty(t.Verify().Mails);
    }

    [Fact]
    public async Task A_tag_switched_off_later_no_longer_counts()
    {
        var r = await svc.SendAsync(a.Id, Req("[SIGN] x", Sign), default);
        Switch(Sign, false);
        Assert.Empty(await TagsOf(r.MailId));
    }

    [Fact]
    public async Task A_mass_mail_carries_its_tag()
    {
        var many = Enumerable.Range(0, 51).Select(i => t.AddUser($"M{i}").Id.ToString()).ToList();
        var req = Req("[INFO] all", Info) with { To = many };
        Assert.Equal("confirm_required", (await svc.SendAsync(a.Id, req, default)).Error);
        var r = await svc.SendAsync(a.Id, req with { ConfirmedRecipientCount = 51 }, default);
        Assert.Equal(["INFO"], await TagsOf(r.MailId));
    }

    // ── reply, forward ──

    [Theory]
    [InlineData("Re: [URGENT] x", "Re: x")]
    [InlineData("Re: [KPI][urgent] x", "Re: [KPI] x")]
    [InlineData("Re: [URGENT][KPI] x", "Re: [KPI] x")]
    [InlineData("Fwd: Re: [ URGENT ] x", "Fwd: Re: x")]
    [InlineData("[URGENT] Re: [URGENT] x", "[URGENT] Re: x")]       // picked again for the reply: that one is its own
    [InlineData("Re: [SIGN] Re: [URGENT] x", "Re: [SIGN] Re: x")]
    [InlineData("Re: [URGENT]", "Re:")]
    [InlineData("Re: [External][URGENT] x", "Re: [External] x")]
    [InlineData("Re: is [URGENT] a tag?", "Re: is [URGENT] a tag?")]
    [InlineData("[URGENT] x", "[URGENT] x")]
    [InlineData("Re: x", "Re: x")]
    public void Urgent_behind_a_reply_prefix_is_taken_out(string subject, string expected)
        => Assert.Equal(expected, MailSubjectTags.WithoutInheritedUrgent(subject));

    [Fact]
    public async Task A_reply_or_forward_inherits_no_official_tag_and_drops_URGENT_from_the_subject()
    {
        var first = (await svc.SendAsync(a.Id, Req("[URGENT][KPI] x", Urgent, Kpi), default)).MailId!.Value;
        // As the quick reply, the Notifier popup and older clients send it: no tag field, the subject copied.
        var reply = await svc.SendAsync(b.Id, new ComposeMailRequest("Re: [URGENT][KPI] x", "<p>ok</p>", [a.Id.ToString()], [], [], InReplyToId: first), default);
        var fwd = await svc.ForwardAsync(b.Id, first, new ComposeMailRequest("Fwd: [URGENT][KPI] x", "<p>ok</p>", [a.Id.ToString()], [], []), default);
        Assert.Equal("Re: [KPI] x", SubjectOf(reply.MailId));
        Assert.Equal("Fwd: [KPI] x", SubjectOf(fwd.MailId));
        Assert.Empty(await TagsOf(reply.MailId));
        Assert.Empty(await TagsOf(fwd.MailId));
        // Picked for the reply itself: stored, and the original's KPI chip still shows next to it.
        var own = await svc.SendAsync(b.Id, new ComposeMailRequest("[URGENT] Re: [KPI] x", "<p>ok</p>", [a.Id.ToString()], [], [], InReplyToId: first, OfficialTagIds: [Urgent]), default);
        Assert.Equal(["URGENT"], await TagsOf(own.MailId));
        var known = await MailTagCatalog.KnownAsync(t.Db, a.Id, default);
        Assert.Equal(["URGENT", "KPI"], MailSubjectTags.Parse(SubjectOf(own.MailId), known).Tags.Select(x => x.Name));
    }

    /// 320,000 characters of "[URGENT]" used to keep one request busy for 12 s: the length limit has to come first.
    [Fact]
    public async Task An_overlong_subject_is_refused_right_away_on_send_reply_and_forward()
    {
        var first = (await svc.SendAsync(a.Id, Req("x"), default)).MailId!.Value;
        var req = new ComposeMailRequest("Fwd: " + string.Concat(Enumerable.Repeat("[URGENT]", 40_000)), "<p>x</p>", [a.Id.ToString()], [], []);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("subject_too_long", (await svc.ForwardAsync(b.Id, first, req, default)).Error);
        Assert.Equal("subject_too_long", (await svc.SendAsync(b.Id, req with { InReplyToId = first }, default)).Error);
        Assert.Equal("subject_too_long", (await svc.SendAsync(b.Id, req, default)).Error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task An_official_tag_the_subject_does_not_show_is_not_stored()
    {
        var hidden = await svc.SendAsync(a.Id, Req("[KPI] x", Kpi, Urgent), default);
        Assert.True(hidden.Success);
        Assert.Equal(["KPI"], await TagsOf(hidden.MailId));
        // Behind "Re:" it is the original's URGENT: taken out of the subject, so it does not count for the reply either.
        var reply = await svc.SendAsync(b.Id, new ComposeMailRequest("Re: [URGENT] x", "<p>ok</p>", [a.Id.ToString()], [], [], InReplyToId: hidden.MailId, OfficialTagIds: [Urgent]), default);
        Assert.Equal("Re: x", SubjectOf(reply.MailId));
        Assert.Empty(await TagsOf(reply.MailId));
    }

    [Fact]
    public async Task An_out_of_office_reply_to_an_urgent_mail_is_not_urgent()
    {
        t.Db.MailAutoReplySettings.Add(new MailAutoReplySetting { Id = Guid.NewGuid(), UserId = b.Id, IsEnabled = true, Message = "Away" });
        t.Db.SaveChanges();
        await svc.SendAsync(a.Id, Req("[URGENT] x", Urgent), default);
        var auto = t.Verify().Mails.Single(m => m.Signature == "auto-reply");
        Assert.Equal("Re: x", auto.Subject);
        Assert.Empty(await TagsOf(auto.Id));
    }

    // ── drafts, scheduled send ──

    [Fact]
    public async Task A_draft_remembers_the_picked_tags_and_each_save_replaces_them()
    {
        var id = (await svc.SaveDraftAsync(a.Id, Req("[KPI][URGENT] x", Kpi, Urgent), default)).MailId!.Value;
        Assert.Equal([Urgent, Kpi], (await svc.GetAsync(a.Id, id, default))!.OfficialTagIds);
        await svc.UpdateDraftAsync(a.Id, id, Req("[KPI][SIGN] x", Kpi, Sign), default);
        Assert.Equal(["SIGN", "KPI"], await TagsOf(id));
        await svc.UpdateDraftAsync(a.Id, id, Req("x"), default);
        Assert.Empty(await TagsOf(id));
    }

    [Fact]
    public async Task An_autosave_never_fails_over_a_tag_and_leaves_out_the_ones_that_are_not_official()
    {
        var r = await svc.SaveDraftAsync(a.Id, Req("[KPI] x", Kpi, Guid.NewGuid()), default);
        Assert.True(r.Success);
        Assert.Equal(["KPI"], await TagsOf(r.MailId));
    }

    [Fact]
    public async Task An_older_client_saving_the_draft_keeps_the_tags_its_subject_still_shows()
    {
        var id = (await svc.SaveDraftAsync(a.Id, Req("[KPI][SIGN] x", Kpi, Sign), default)).MailId!.Value;
        await svc.UpdateDraftAsync(a.Id, id, Req("[SIGN] x, edited") with { OfficialTagIds = null }, default);
        Assert.Equal(["SIGN"], await TagsOf(id));
        await svc.UpdateDraftAsync(a.Id, id, Req("[SIGN][URGENT] x") with { OfficialTagIds = null }, default);
        Assert.Equal(["SIGN"], await TagsOf(id));                      // typed there: still not picked
    }

    [Fact]
    public async Task A_scheduled_mail_keeps_its_tags_when_delivered_and_when_cancelled_back_to_a_draft()
    {
        var at = DateTime.UtcNow.AddHours(2);
        var sent = (await svc.SendAsync(a.Id, Req("[SIGN] x", Sign) with { ScheduledAt = at }, default)).MailId!.Value;
        var cancelled = (await svc.SendAsync(a.Id, Req("[KPI] y", Kpi) with { ScheduledAt = at }, default)).MailId!.Value;
        Assert.True((await svc.SendScheduledImmediatelyAsync(a.Id, sent, default)).Success);
        Assert.True((await svc.CancelScheduleAsync(a.Id, cancelled, default)).Success);
        Assert.Equal(["SIGN"], await TagsOf(sent));
        Assert.Equal([Kpi], (await svc.GetAsync(a.Id, cancelled, default))!.OfficialTagIds);
    }
}
