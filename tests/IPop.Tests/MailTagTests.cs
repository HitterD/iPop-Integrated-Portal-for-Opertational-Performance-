using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Application.Rbac;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using MailEntity = IPop.Core.Entities.Mail;

namespace IPop.Tests;

/// Subject tags ([KPI], [SIGN]…): the parser, the tag rules (official vs personal, unique per user, who may touch what),
/// the tag filter on the folder list and the Admin-only endpoints.
public sealed class MailTagTests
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

    // ── the official seed ────────────────────────────────────────────────────

    [Fact]
    public async Task KPI_SIGN_INFO_URGENT_are_seeded_as_official_tags()
    {
        using var t = new TestDb();
        var official = await MailTagCatalog.OfficialAsync(t.Db, false, default);
        Assert.Equal(["KPI", "SIGN", "INFO", "URGENT"], official.Select(o => o.Name).ToArray());
        Assert.All(official, o => Assert.True(o.IsOfficial && o.IsActive && o.Description is { Length: > 0 }));
        Assert.All(official, o => Assert.NotNull(MailSubjectTags.NormalizeColor(o.Color)));
    }

    // ── personal tags ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_person_can_create_rename_recolour_and_delete_their_own_tag()
    {
        using var t = new TestDb();
        var me = t.AddUser("U1");
        var svc = new MailTagManager(t.Db);
        var made = await svc.CreateMineAsync(me.Id, "Team", "#d19a2a", default);
        Assert.True(made.Ok);
        Assert.False(made.Tag!.IsOfficial);

        var renamed = await svc.UpdateMineAsync(me.Id, made.Tag.Id, "Squad", "#1f8fa6", default);
        Assert.True(renamed.Ok);
        Assert.Equal(("Squad", "#1f8fa6"), (renamed.Tag!.Name, renamed.Tag.Color));
        Assert.Equal("SQUAD", t.Verify().MailTags.Single(x => x.Id == made.Tag.Id).NormalizedName);

        Assert.True(await svc.DeleteMineAsync(me.Id, made.Tag.Id, default));
        Assert.Empty(t.Verify().MailTags.Where(x => x.OwnerUserId == me.Id));
    }

    [Fact]
    public async Task A_name_is_unique_per_person_ignoring_case_but_two_people_may_share_it()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var svc = new MailTagManager(t.Db);
        Assert.True((await svc.CreateMineAsync(a.Id, "Team", "#d19a2a", default)).Ok);
        var dup = await svc.CreateMineAsync(a.Id, "TEAM", "#d19a2a", default);
        Assert.Equal("duplicate", dup.Code);
        Assert.True((await svc.CreateMineAsync(b.Id, "team", "#d19a2a", default)).Ok);
    }

    [Fact]
    public async Task A_personal_tag_cannot_take_an_official_name_even_when_renaming()
    {
        using var t = new TestDb();
        var me = t.AddUser("U1");
        var svc = new MailTagManager(t.Db);
        Assert.Equal("official_name", (await svc.CreateMineAsync(me.Id, "kpi", "#d19a2a", default)).Code);
        var ok = await svc.CreateMineAsync(me.Id, "Mine", "#d19a2a", default);
        Assert.Equal("official_name", (await svc.UpdateMineAsync(me.Id, ok.Tag!.Id, "Urgent", null, default)).Code);
    }

    [Theory]
    [InlineData("bad_name", "#d19a2a", "invalid_name")]
    [InlineData("", "#d19a2a", "invalid_name")]
    [InlineData("A name that is far too long", "#d19a2a", "invalid_name")]
    [InlineData("Fine", "#000000", "invalid_color")]
    [InlineData("Fine", null, "invalid_color")]
    public async Task Bad_names_and_colours_are_refused(string name, string? color, string code)
    {
        using var t = new TestDb();
        var me = t.AddUser("U1");
        var r = await new MailTagManager(t.Db).CreateMineAsync(me.Id, name, color, default);
        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
    }

    [Fact]
    public async Task A_person_has_a_limited_number_of_tags()
    {
        using var t = new TestDb();
        var me = t.AddUser("U1");
        var svc = new MailTagManager(t.Db);
        for (var i = 0; i < MailSubjectTags.MaxPersonalTags; i++) Assert.True((await svc.CreateMineAsync(me.Id, $"Tag {i}", "#d19a2a", default)).Ok);
        Assert.Equal("too_many", (await svc.CreateMineAsync(me.Id, "One more", "#d19a2a", default)).Code);
    }

    [Fact]
    public async Task Nobody_can_read_change_or_delete_another_persons_tag()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var svc = new MailTagManager(t.Db);
        var theirs = (await svc.CreateMineAsync(a.Id, "Secret", "#d19a2a", default)).Tag!;

        var seenByB = await svc.ListAsync(b.Id, default);
        Assert.DoesNotContain(seenByB.Mine, x => x.Id == theirs.Id);
        Assert.DoesNotContain(seenByB.Official, x => x.Id == theirs.Id);
        Assert.False(MailSubjectTags.Parse("[Secret] hi", await MailTagCatalog.KnownAsync(t.Db, b.Id, default)).Tags.Any());

        Assert.Equal("not_found", (await svc.UpdateMineAsync(b.Id, theirs.Id, "Mine now", null, default)).Code);
        Assert.False(await svc.DeleteMineAsync(b.Id, theirs.Id, default));
        Assert.Equal("Secret", t.Verify().MailTags.Single(x => x.Id == theirs.Id).Name);
        // The official-only calls never touch a personal tag either.
        Assert.Equal("not_found", (await svc.UpdateOfficialAsync(theirs.Id, "x", null, null, false, default)).Code);
    }

    // ── official tags (admin side) ───────────────────────────────────────────

    [Fact]
    public async Task Admin_adds_an_official_tag_that_everyone_sees_and_can_switch_it_off()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var svc = new MailTagManager(t.Db);
        var made = await svc.CreateOfficialAsync("FINANCE", "Money matters", "#8a5fd0", default);
        Assert.True(made.Ok && made.Tag!.IsOfficial);
        Assert.Equal("duplicate", (await svc.CreateOfficialAsync("finance", null, "#8a5fd0", default)).Code);
        Assert.Contains(made.Tag!.Id, (await svc.ListAsync(a.Id, default)).Official.Select(x => x.Id));
        Assert.Contains(made.Tag.Id, (await svc.ListAsync(b.Id, default)).Official.Select(x => x.Id));

        var off = await svc.UpdateOfficialAsync(made.Tag.Id, "Money", "#c4568a", 5, false, default);
        Assert.True(off.Ok);
        Assert.Equal(("FINANCE", "Money", "#c4568a", 5, false), (off.Tag!.Name, off.Tag.Description, off.Tag.Color, off.Tag.SortOrder, off.Tag.IsActive));
        Assert.DoesNotContain(made.Tag.Id, (await svc.ListAsync(a.Id, default)).Official.Select(x => x.Id));
        Assert.Empty(MailSubjectTags.Parse("[FINANCE] x", await MailTagCatalog.KnownAsync(t.Db, a.Id, default)).Tags);
        // The admin table still lists it so it can be switched back on.
        Assert.Contains(made.Tag.Id, (await svc.ListOfficialAsync(default)).Select(x => x.Tag.Id));
    }

    [Fact]
    public async Task Admin_edits_reject_bad_colours_and_long_meanings()
    {
        using var t = new TestDb();
        var svc = new MailTagManager(t.Db);
        var kpi = (await MailTagCatalog.OfficialAsync(t.Db, false, default)).First(x => x.Name == "KPI");
        Assert.Equal("invalid_color", (await svc.UpdateOfficialAsync(kpi.Id, null, "#010101", null, null, default)).Code);
        Assert.Equal("invalid_description", (await svc.UpdateOfficialAsync(kpi.Id, new string('x', 201), null, null, null, default)).Code);
        Assert.Equal("invalid_name", (await svc.CreateOfficialAsync("no_good", null, "#3a86c8", default)).Code);
    }

    [Fact]
    public async Task The_admin_table_counts_mail_sent_in_the_last_30_days()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        void Add(string subject, int daysAgo) => t.Db.Mails.Add(new MailEntity { Id = Guid.NewGuid(), Subject = subject, Body = "b", SenderId = a.Id, SentAt = DateTime.UtcNow.AddDays(-daysAgo), CreatedAt = DateTime.UtcNow.AddDays(-daysAgo) });
        Add("[KPI] one", 1); Add("[kpi][sign] two", 5); Add("[KPI] too old", 45); Add("about [KPI]", 1);
        t.Db.SaveChanges();
        var rows = await new MailTagManager(t.Db).ListOfficialAsync(default);
        Assert.Equal(2, rows.Single(r => r.Tag.Name == "KPI").Used30Days);
        Assert.Equal(1, rows.Single(r => r.Tag.Name == "SIGN").Used30Days);
    }

    // ── list filter and counts ───────────────────────────────────────────────

    private static void SendMail(TestDb t, Guid from, Guid to, string subject, DateTime at, bool read = false, string folder = "inbox")
    {
        var m = new MailEntity { Id = Guid.NewGuid(), Subject = subject, Body = "b", SenderId = from, SentAt = at, CreatedAt = at };
        t.Db.Mails.Add(m);
        t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = m.Id, UserId = to, RecipientType = "to", Folder = folder, IsRead = read, CreatedAt = at });
        t.Db.SaveChanges();
    }

    [Fact]
    public async Task The_tag_filter_lists_only_mail_with_that_tag_anywhere_in_the_leading_run()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var now = DateTime.UtcNow;
        SendMail(t, a.Id, b.Id, "[KPI] Q4 target", now.AddMinutes(-1));
        SendMail(t, a.Id, b.Id, "[URGENT][SIGN] PR-2291", now.AddMinutes(-2));
        SendMail(t, a.Id, b.Id, "[External] [KPI] not a tag run", now.AddMinutes(-3));   // same words, different meaning
        SendMail(t, a.Id, b.Id, "Weekly [KPI] notes", now.AddMinutes(-4));
        SendMail(t, a.Id, b.Id, "Re: [kpi] Q4 target", now.AddMinutes(-5));
        SendMail(t, a.Id, b.Id, "Plain", now.AddMinutes(-6));

        var svc = new MailService(t.Verify());
        var kpi = await svc.GetFolderAsync(b.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Tag: "kpi"), default);
        Assert.Equal(["[KPI] Q4 target", "Re: [kpi] Q4 target"], kpi.Items.Select(i => i.Subject).ToArray());
        Assert.Equal(2, kpi.TotalCount);

        var sign = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Tag: "SIGN"), default);
        Assert.Equal("[URGENT][SIGN] PR-2291", Assert.Single(sign.Items).Subject);   // the second tag counts too
    }

    [Fact]
    public async Task The_tag_filter_pages_by_cursor_without_repeating_or_skipping_and_keeps_subjects_untouched()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var now = DateTime.UtcNow;
        var expected = new List<string>();
        for (var i = 0; i < 14; i++)
        {
            // Many look-alikes between the real ones, so each page needs several batches.
            for (var j = 0; j < 30; j++) SendMail(t, a.Id, b.Id, $"[External] [KPI] noise {i}-{j}", now.AddSeconds(-(i * 40 + j)));
            var subject = $"[KPI] real {i}";
            SendMail(t, a.Id, b.Id, subject, now.AddSeconds(-(i * 40 + 35)));
            expected.Add(subject);
        }
        var seen = new List<string>();
        var first = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 5, new MailSearchRequest(Tag: "KPI"), default);
        seen.AddRange(first.Items.Select(i => i.Subject));
        Assert.Equal(14, first.TotalCount);
        var cursor = first.NextCursor;
        while (cursor is not null)
        {
            var next = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 2, 5, new MailSearchRequest(After: cursor, Tag: "KPI"), default);
            Assert.True(next.Items.Count <= 5);
            seen.AddRange(next.Items.Select(i => i.Subject));
            cursor = next.NextCursor;
        }
        Assert.Equal(expected, seen);
        Assert.Equal(14 * 31, t.Verify().Mails.Count());
        Assert.Equal(14, t.Verify().Mails.Count(m => m.Subject.StartsWith("[KPI] real")));   // the database subjects are as sent
    }

    [Fact]
    public async Task The_tag_filter_ignores_tags_the_reader_does_not_have_and_unknown_names()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        await new MailTagManager(t.Db).CreateMineAsync(a.Id, "Secret", "#d19a2a", default);
        SendMail(t, a.Id, b.Id, "[Secret] hi", DateTime.UtcNow);
        var viaB = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Tag: "Secret"), default);
        Assert.Empty(viaB.Items);
        var viaA = await new MailService(t.Verify()).GetFolderAsync(a.Id, MailFolder.Sent, 1, 20, new MailSearchRequest(Tag: "Nope"), default);
        Assert.Empty(viaA.Items);
    }

    [Fact]
    public async Task The_sidebar_counts_unread_inbox_mail_per_tag_for_the_reader_only()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var now = DateTime.UtcNow;
        SendMail(t, a.Id, b.Id, "[KPI] one", now);
        SendMail(t, a.Id, b.Id, "[KPI][SIGN] two", now);
        SendMail(t, a.Id, b.Id, "[KPI] read already", now, read: true);
        SendMail(t, a.Id, b.Id, "[KPI] archived", now, folder: "archive");
        SendMail(t, a.Id, a.Id, "[KPI] someone else's", now);
        var list = await new MailTagManager(t.Verify()).ListAsync(b.Id, default);
        var id = (string n) => list.Official.Single(o => o.Name == n).Id;
        Assert.Equal(2, list.Unread[id("KPI")]);
        Assert.Equal(1, list.Unread[id("SIGN")]);
        Assert.False(list.Unread.ContainsKey(id("INFO")));
    }

    // ── endpoints: who may call what ─────────────────────────────────────────

    [Fact]
    public async Task Official_tag_management_is_for_admins_only_and_personal_tags_stay_private()
    {
        using var t = new TestDb();
        var admin = t.AddUser("ADM"); var user = t.AddUser("USR"); var other = t.AddUser("OTH");
        await using var host = await Host.StartAsync(t);
        var kpi = (await MailTagCatalog.OfficialAsync(t.Db, false, default)).First(x => x.Name == "KPI");

        // A normal user: refused on every admin call, nothing changes.
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", user.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Post, "/api/admin/mail/tags", user.Id, "User", new { name = "HACK", color = "#3a86c8" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Send(HttpMethod.Put, $"/api/admin/mail/tags/{kpi.Id}", user.Id, "User", new { isActive = false })).StatusCode);
        // Not signed in at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Send(HttpMethod.Get, "/api/mail/tags", null, null)).StatusCode);
        Assert.True(t.Verify().MailTags.Single(x => x.Id == kpi.Id).IsActive);
        Assert.DoesNotContain(t.Verify().MailTags, x => x.Name == "HACK");

        // An admin can.
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Get, "/api/admin/mail/tags", admin.Id, "Admin")).StatusCode);
        var made = await host.Send(HttpMethod.Post, "/api/admin/mail/tags", admin.Id, "Admin", new { name = "FINANCE", description = "Money", color = "#8a5fd0" });
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Put, $"/api/admin/mail/tags/{kpi.Id}", admin.Id, "Admin", new { isActive = false })).StatusCode);
        Assert.False(t.Verify().MailTags.Single(x => x.Id == kpi.Id).IsActive);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.Send(HttpMethod.Post, "/api/admin/mail/tags", admin.Id, "Admin", new { name = "bad_name", color = "#8a5fd0" })).StatusCode);

        // Users manage their own tags; another user never sees or touches them.
        var mine = await host.Send(HttpMethod.Post, "/api/mail/tags", user.Id, "User", new { name = "Team", color = "#d19a2a" });
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        var mineTag = (await mine.Content.ReadFromJsonAsync<MailTagDto>())!;
        var otherView = await (await host.Send(HttpMethod.Get, "/api/mail/tags", other.Id, "User")).Content.ReadFromJsonAsync<MailTagListDto>();
        Assert.Empty(otherView!.Mine);
        Assert.DoesNotContain(otherView.Official, x => x.Name == "KPI");   // admin switched it off for everyone
        Assert.Contains(otherView.Official, x => x.Name == "FINANCE");
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send(HttpMethod.Delete, $"/api/mail/tags/{mineTag.Id}", other.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Send(HttpMethod.Put, $"/api/mail/tags/{mineTag.Id}", other.Id, "User", new { name = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Send(HttpMethod.Delete, $"/api/mail/tags/{mineTag.Id}", user.Id, "User")).StatusCode);
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<MailTagManager>();
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization(o => o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));   // as in Program.cs
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMailTags();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
        }

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, Guid? userId, string? role, object? body = null)
        {
            var req = new HttpRequestMessage(method, path);
            if (userId is not null) { req.Headers.Add("X-Test-Sub", userId.Value.ToString()); req.Headers.Add("X-Test-Role", role); }
            if (body is not null) req.Content = JsonContent.Create(body);
            return client.SendAsync(req);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Sub", out var sub)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, sub.ToString()), new(ClaimTypes.Role, Request.Headers["X-Test-Role"].ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
