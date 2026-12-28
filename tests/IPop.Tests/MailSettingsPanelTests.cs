using Bunit;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Web.Services;
using Xunit;
using MailEntity = IPop.Core.Entities.Mail;
using CoreRecipient = IPop.Core.Entities.MailRecipient;

namespace IPop.Tests;

/// Mail settings panel: the routes, the rule preview (what a rule would label, and nothing it should not tell), and small helpers.
public sealed class MailSettingsPanelTests
{
    // ── routes ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("display", "display")]
    [InlineData("signature", "signature")]
    [InlineData("out-of-office", "out-of-office")]
    [InlineData("rules", "rules")]
    [InlineData("labels-tags", "labels-tags")]
    [InlineData("templates", "templates")]
    [InlineData("OOO", "out-of-office")]
    [InlineData("labels", "labels-tags")]
    [InlineData("Rules", "rules")]
    [InlineData("nonsense", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_route_key_maps_to_one_of_the_six_parts_or_to_nothing(string? key, string? canonical)
        => Assert.Equal(canonical, MailSettingsSections.Canonical(key));

    [Fact]
    public void An_unknown_key_shows_Display_and_the_six_parts_come_in_the_mockup_order()
    {
        Assert.Equal("display", MailSettingsSections.Resolve("nonsense").Key);
        Assert.Equal(["display", "signature", "out-of-office", "rules", "labels-tags", "templates"], MailSettingsSections.All.Select(s => s.Key).ToArray());
        Assert.All(MailSettingsSections.All, s => Assert.False(string.IsNullOrWhiteSpace(s.Intro)));
        Assert.Equal("/mail/settings", MailSettingsSections.Href(null));
        Assert.Equal("/mail/settings/out-of-office", MailSettingsSections.Href("ooo"));
    }

    [Fact]
    public void A_template_body_keeps_its_lines_and_never_turns_typed_markup_into_html()
    {
        Assert.Equal("", MailTemplateBody.ToHtml("  "));
        Assert.Equal("<p>Hi,</p><p><br></p><p>5 &lt; 6 &amp; &lt;b&gt;</p>", MailTemplateBody.ToHtml("Hi,\r\n\n5 < 6 & <b>"));
    }

    // ── the tag chip switch ──────────────────────────────────────────────────

    [Fact]
    public void A_part_that_saves_shows_Save_and_a_part_that_applies_each_action_at_once_does_not()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var pane = ctx.Render<IPop.Web.Components.Mail.Settings.MailSettingsPane>(p => p
            .Add(c => c.Part, MailSettingsSections.Resolve("signature"))
            .Add(c => c.Dirty, true).Add(c => c.CanSave, true)
            .Add(c => c.OnSave, () => { }));
        Assert.Contains("Signature", pane.Find("h1").TextContent);
        Assert.NotNull(pane.Find(".ms-sbar .pri"));        // a part that saves shows Save…
        Assert.Contains("Unsaved changes", pane.Find(".ms-sbar small").TextContent);
        var plain = ctx.Render<IPop.Web.Components.Mail.Settings.MailSettingsPane>(p => p.Add(c => c.Part, MailSettingsSections.Resolve("rules")));
        Assert.Empty(plain.FindAll(".ms-sbar"));           // …a part that applies each action at once does not
    }

    // ── rule preview ─────────────────────────────────────────────────────────

    private static (Guid mailId, User sender) Send(TestDb t, string senderNik, string senderName, string senderEmail, Guid to, string subject, DateTime at, string folder = "inbox")
    {
        var s = t.AddUser(senderNik);
        s.Name = senderName; s.Email = senderEmail;
        t.Db.SaveChanges();
        var m = new MailEntity { Id = Guid.NewGuid(), Subject = subject, Body = "b", SenderId = s.Id, SentAt = at, CreatedAt = at };
        t.Db.Mails.Add(m);
        t.Db.MailRecipients.Add(new CoreRecipient { Id = Guid.NewGuid(), MailId = m.Id, UserId = to, RecipientType = "to", Folder = folder, CreatedAt = at });
        t.Db.SaveChanges();
        return (m.Id, s);
    }

    [Fact]
    public async Task The_preview_counts_my_latest_received_messages_a_rule_would_label_and_lists_a_few()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        var now = DateTime.UtcNow;
        Send(t, "H1", "HR Desk", "hr@santos.co.id", me.Id, "Year-end leave", now.AddMinutes(-1));
        Send(t, "H2", "HR Payroll", "hr-payroll@santos.co.id", me.Id, "Payslip", now.AddMinutes(-2));
        Send(t, "F1", "Finance", "finance@santos.co.id", me.Id, "Budget", now.AddMinutes(-3));
        Send(t, "H3", "Hari", "HR-ops@santos.co.id", me.Id, "Case differs", now.AddMinutes(-4));
        Send(t, "H4", "HR Four", "hr4@santos.co.id", me.Id, "Fourth", now.AddMinutes(-5));

        var r = await MailRulePreview.RunAsync(t.Db, me.Id, " hr@ ", default);
        Assert.Equal(5, r.Scanned);
        Assert.Equal(1, r.Matched);                                        // only the address "hr@santos…" contains "hr@"
        var all = await MailRulePreview.RunAsync(t.Db, me.Id, "hr", default);
        Assert.Equal(4, all.Matched);
        Assert.Equal(MailRulePreview.MaxSamples, all.Samples.Count);
        Assert.Equal("Year-end leave", all.Samples[0].Subject);            // newest first
        Assert.Equal(("HR Desk", "hr@santos.co.id"), (all.Samples[0].SenderName, all.Samples[0].SenderEmail));
    }

    [Fact]
    public async Task The_preview_looks_only_at_my_own_received_inbox_and_an_empty_needle_matches_nothing()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME"); var other = t.AddUser("OTHER");
        var now = DateTime.UtcNow;
        Send(t, "H1", "HR Desk", "hr@santos.co.id", other.Id, "Someone else's mail", now);               // another person's inbox
        Send(t, "H2", "HR Desk", "hr@santos.co.id", me.Id, "In my trash", now.AddMinutes(-1), "trash");   // not the Inbox
        Send(t, "H3", "HR Desk", "hr@santos.co.id", me.Id, "Mine", now.AddMinutes(-2));
        var r = await MailRulePreview.RunAsync(t.Db, me.Id, "hr@", default);
        Assert.Equal((1, 1), (r.Scanned, r.Matched));
        Assert.Equal("Mine", Assert.Single(r.Samples).Subject);
        Assert.Equal(0, (await MailRulePreview.RunAsync(t.Db, me.Id, "  ", default)).Matched);
        Assert.Equal(0, (await MailRulePreview.RunAsync(t.Db, me.Id, new string('x', MailRulePreview.MaxNeedle + 1), default)).Matched);
    }

    [Fact]
    public async Task The_preview_cannot_be_used_to_probe_a_senders_NIK()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        Send(t, "9876543", "Budi Santoso", "budi@santos.co.id", me.Id, "Hello", DateTime.UtcNow);
        var r = await MailRulePreview.RunAsync(t.Db, me.Id, "9876543", default);
        Assert.Equal(0, r.Matched);                                        // a NIK is not something the preview answers to
        var json = System.Text.Json.JsonSerializer.Serialize(await MailRulePreview.RunAsync(t.Db, me.Id, "budi", default));
        Assert.DoesNotContain("9876543", json);
        Assert.DoesNotContain("nik", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_preview_scans_at_most_the_latest_200_messages()
    {
        using var t = new TestDb();
        var me = t.AddUser("ME");
        var s = t.AddUser("S");
        var now = DateTime.UtcNow;
        for (var i = 0; i < MailRulePreview.Window + 5; i++)
        {
            var m = new MailEntity { Id = Guid.NewGuid(), Subject = $"m{i}", Body = "b", SenderId = s.Id, SentAt = now.AddMinutes(-i), CreatedAt = now };
            t.Db.Mails.Add(m);
            t.Db.MailRecipients.Add(new CoreRecipient { Id = Guid.NewGuid(), MailId = m.Id, UserId = me.Id, RecipientType = "to", Folder = "inbox", CreatedAt = now });
        }
        t.Db.SaveChanges();
        var r = await MailRulePreview.RunAsync(t.Db, me.Id, "S", default);
        Assert.Equal(MailRulePreview.Window, r.Scanned);
    }
}
