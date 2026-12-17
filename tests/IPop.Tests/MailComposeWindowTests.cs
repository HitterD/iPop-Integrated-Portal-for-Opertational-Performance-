using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// New Message window (BIGIS 209, PR2): chips with photo + department, site/email only to tell one name apart,
/// no position / NIK for normal users, tag picker + "Sent as", visible Schedule send, drop zone, resizable window.
[Collection("AvatarPhotos")]
public sealed class MailComposeWindowTests
{
    private static MemberSearchRow P(string nik, string name, string? dept, string? site = null, string? email = null, string? position = null, Guid? id = null, string? photo = null)
        => new(nik, name, position, dept, id, email, site, photo);

    // ── who is told apart, and how ──

    [Fact]
    public void Label_unique_name_shows_department_only()
    {
        var rina = P("1", "Rina Wijaya", "Finance", "Sepanjang", "rina@santos.co.id");
        var tell = MailRecipientLabel.For([rina, P("2", "Budi Santoso", "ICT", "Sepanjang")]);
        Assert.Equal("Finance", tell.Sub(rina));
        Assert.False(tell.IsSameName(rina));
    }

    [Fact]
    public void Label_same_name_adds_site_but_not_email_when_the_sites_differ()
    {
        var a = P("1", "Budi Santoso", "ICT", "Sepanjang", "budi.santoso@santos.co.id");
        var b = P("2", "Budi Santoso", "Procurement", "Karawang", "budi.s@santos.co.id");
        var tell = MailRecipientLabel.For([a, b]);
        Assert.Equal("ICT · Sepanjang", tell.Sub(a));
        Assert.Equal("Procurement · Karawang", tell.Sub(b));
        Assert.True(tell.IsSameName(a));
    }

    [Fact]
    public void Label_same_name_at_the_same_site_finally_adds_the_email()
    {
        var a = P("1", "Budi Santoso", "ICT", "Sepanjang", "budi.santoso@santos.co.id");
        var b = P("2", "budi santoso", "Finance", "sepanjang", "budi.s@santos.co.id");
        var tell = MailRecipientLabel.For([a, b]);
        Assert.Equal("ICT · Sepanjang · budi.santoso@santos.co.id", tell.Sub(a));
        Assert.Equal("Finance · sepanjang · budi.s@santos.co.id", tell.Sub(b));
    }

    [Fact]
    public void Label_never_reads_position_and_counts_one_person_once()
    {
        var a = P("1", "Budi Santoso", "ICT", "Sepanjang", position: "Head of ICT");
        var again = a with { };
        var tell = MailRecipientLabel.For([a, again]);
        Assert.False(tell.IsSameName(a));
        Assert.DoesNotContain("Head of ICT", tell.Sub(a));
        Assert.DoesNotContain("Head of ICT", MailRecipientLabel.For([a, P("2", "Budi Santoso", "ICT", "Karawang")]).Sub(a));
    }

    // ── chip identity: the user id, not the NIK ──

    [Fact]
    public void Chip_identity_is_the_user_id_and_the_request_key_is_one_swappable_place()
    {
        var id = Guid.NewGuid();
        var a = P("N-001", "Budi Santoso", "ICT", id: id);
        var sameUserOtherNik = P("N-999", "Budi Santoso", "ICT", id: id);
        var otherUserSameNik = P("N-001", "Budi Santoso", "ICT", id: Guid.NewGuid());
        Assert.Equal(id.ToString("N"), MailRecipientKey.Identity(a));
        Assert.True(MailRecipientKey.Same(a, sameUserOtherNik));
        Assert.False(MailRecipientKey.Same(a, otherUserSameNik));
        // A row that only has a NIK (a draft before Directory fills it in) still matches by NIK.
        Assert.True(MailRecipientKey.Same(a, P("n-001", "Budi Santoso", null)));
        Assert.StartsWith("nik:", MailRecipientKey.Identity(P("N-001", "x", null)));
        // The compose request names people by user id (the server accepts it since #96); a row without an id falls back to its NIK.
        Assert.Equal(id.ToString(), MailRecipientKey.ToRequest(a));
        Assert.Equal("N-001", MailRecipientKey.ToRequest(P("N-001", "x", null)));
        Assert.Equal(id.ToString(), MailRecipientKey.ToMeetingAttendee(a));   // the meeting API takes user ids too
    }

    [Fact]
    public void Label_counts_one_user_once_even_when_two_rows_carry_different_niks()
    {
        var id = Guid.NewGuid();
        var a = P("N-1", "Budi Santoso", "ICT", "Sepanjang", id: id);
        var tell = MailRecipientLabel.For([a, P("N-1b", "Budi Santoso", "ICT", "Sepanjang", id: id)]);
        Assert.False(tell.IsSameName(a));
        Assert.Equal("ICT", tell.Sub(a));
    }

    [Fact]
    public void Photo_url_comes_from_the_photo_id_and_a_missing_photo_means_initials()
    {
        Assert.Equal("http://x.test/api/photos/abc-123", MailRecipientKey.PhotoUrl(new Uri("http://x.test/"), "abc-123"));
        Assert.Null(MailRecipientKey.PhotoUrl(new Uri("http://x.test/"), null));
        Assert.Null(MailRecipientKey.PhotoUrl(null, ""));
    }

    // ── subject prefix ──

    private static readonly MailTagDto Kpi = new(Guid.NewGuid(), "KPI", "#3a86c8", "Performance targets", true, 10);
    private static readonly MailTagDto Sign = new(Guid.NewGuid(), "SIGN", "#2e9e5b", "Needs a signature", true, 20);

    private static Func<string?, TaggedSubject> Parser() => s => MailSubjectTags.Parse(s, MailSubjectTags.Index([Kpi, Sign], []));

    [Theory]
    [InlineData("Q4 target", "[KPI] Q4 target")]
    [InlineData("", "[KPI]")]
    [InlineData("  spaced", "[KPI] spaced")]
    public void Subject_prefix_puts_the_tag_in_front(string text, string expected)
        => Assert.Equal(expected, MailSubjectPrefix.Build([Kpi], text));

    [Fact]
    public void Subject_prefix_keeps_tag_order_and_leaves_an_untagged_subject_alone()
    {
        Assert.Equal("[KPI][SIGN] x", MailSubjectPrefix.Build([Kpi, Sign], "x"));
        Assert.Equal("  as typed ", MailSubjectPrefix.Build([], "  as typed "));
    }

    [Fact]
    public void Subject_split_moves_a_leading_tag_into_a_chip_but_never_reorders_a_reply()
    {
        var (tags, text) = MailSubjectPrefix.Split("[KPI][SIGN] Q4 target", Parser());
        Assert.Equal(["KPI", "SIGN"], tags.Select(t => t.Name));
        Assert.Equal("Q4 target", text);
        var (replyTags, replyText) = MailSubjectPrefix.Split("Re: [KPI] Q4 target", Parser());
        Assert.Empty(replyTags);
        Assert.Equal("Re: [KPI] Q4 target", replyText);
        var (unknown, unknownText) = MailSubjectPrefix.Split("[External] hi", Parser());
        Assert.Empty(unknown);
        Assert.Equal("[External] hi", unknownText);
    }

    // ── Directory lookup: no position or NIK for a normal user ──

    [Fact]
    public async Task Lookup_gives_department_site_and_email_but_position_only_to_an_admin()
    {
        using var t = new TestDb();
        var site = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        var divSite = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Karawang" };
        var dept = new Department { Id = Guid.NewGuid(), Code = "ICT", Name = "ICT" };
        var division = new Division { Id = Guid.NewGuid(), Code = "D1", Name = "Infra", DepartmentId = dept.Id, SiteId = divSite.Id };
        t.Db.AddRange(site, divSite, dept, division);
        var a = t.AddUser("A1"); a.Name = "Budi Santoso"; a.Email = "budi@santos.co.id"; a.Position = "Head of ICT"; a.DepartmentId = dept.Id; a.SiteId = site.Id;
        var b = t.AddUser("B2"); b.Name = "Budi Santoso"; b.Email = "budi.s@santos.co.id"; b.DepartmentId = dept.Id; b.DivisionId = division.Id;
        var gone = t.AddUser("C3", active: false); gone.Name = "Gone";
        t.Db.SaveChanges();

        var user = await DirectoryPeople.LookupMembersCore(null, [a.Id, b.Id, gone.Id, Guid.NewGuid()], admin: false, t.Db, default);
        Assert.Equal(new[] { a.Id, b.Id }.Order(), user.Select(r => r.UserId!.Value).Order());
        Assert.All(user, r => Assert.Null(r.Position));
        Assert.Equal("Sepanjang", user.Single(r => r.UserId == a.Id).Site);
        Assert.Equal("Karawang", user.Single(r => r.UserId == b.Id).Site);   // falls back to the division's site
        Assert.Equal("budi@santos.co.id", user.Single(r => r.UserId == a.Id).Email);
        Assert.Equal("ICT", user.Single(r => r.UserId == a.Id).Department);

        var admin = await DirectoryPeople.LookupMembersCore(["A1"], null, admin: true, t.Db, default);
        Assert.Equal("Head of ICT", Assert.Single(admin).Position);
    }

    [Fact]
    public async Task Lookup_by_user_id_needs_no_NIK_and_returns_the_photo_id()
    {
        using var t = new TestDb();
        var a = t.AddUser("A1"); a.Name = "Budi"; a.PhotoPath = "photo-guid-1";
        var b = t.AddUser("B2"); b.Name = "Rina";
        t.Db.SaveChanges();
        var rows = await DirectoryPeople.LookupMembersCore(null, [a.Id], admin: false, t.Db, default);
        var row = Assert.Single(rows);
        Assert.Equal(a.Id, row.UserId);
        Assert.Equal("photo-guid-1", row.PhotoId);
        // Both keys together: each person once.
        Assert.Equal(2, (await DirectoryPeople.LookupMembersCore(["B2"], [a.Id], true, t.Db, default)).Length);
    }

    [Fact]
    public async Task Lookup_is_capped_and_empty_input_is_empty()
    {
        using var t = new TestDb();
        Assert.Empty(await DirectoryPeople.LookupMembersCore(null, null, false, t.Db, default));
        Assert.Empty(await DirectoryPeople.LookupMembersCore([], [], false, t.Db, default));
        for (var i = 0; i < DirectoryPeople.MemberLookupMax + 20; i++) t.AddUser($"U{i:000}");
        var niks = Enumerable.Range(0, DirectoryPeople.MemberLookupMax + 20).Select(i => $"U{i:000}").ToArray();
        Assert.Equal(DirectoryPeople.MemberLookupMax, (await DirectoryPeople.LookupMembersCore(niks, null, true, t.Db, default)).Length);
    }

    [Fact]
    public async Task Hydrating_chips_fills_in_only_the_people_that_have_no_details_yet()
    {
        var handler = new Json(r => r.RequestUri!.AbsolutePath == "/api/directory/member-lookup"
            ? JsonContent.Create(new[] { P("2", "Budi Santoso", "Procurement", "Karawang", "budi.s@santos.co.id") }) : null);
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = new AuthState(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") }, ctx.JSInterop.JSRuntime);
        var budiId = Guid.NewGuid();
        var rows = new List<MemberSearchRow> { P("1", "Rina Wijaya", "Finance", "Sepanjang"), P("2", "Budi Santoso", null, id: budiId) };
        var filled = await MailRecipientLookup.FillAsync(auth, rows);
        Assert.Contains(budiId.ToString(), handler.LastBody);
        Assert.DoesNotContain("\"2\"", handler.LastBody);      // a person with an id is asked for by id, not by NIK
        Assert.Equal("Finance", filled[0].Department);
        Assert.Equal("Procurement", filled[1].Department);
        Assert.Equal("Karawang", filled[1].Site);
        Assert.Equal(1, handler.Calls);
        // Everybody already known: no call at all.
        Assert.Equal(1, (await MailRecipientLookup.FillAsync(auth, [rows[0]])).Count);
        Assert.Equal(1, handler.Calls);
    }

    // ── the window itself ──

    private sealed class Json(Func<HttpRequestMessage, HttpContent?> answer) : HttpMessageHandler
    {
        public int Calls;
        public string LastBody = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            LastBody = request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult() ?? "";
            var body = answer(request);
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }

    private static async Task<BunitContext> Context(bool phone, bool withTags = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = new Json(r => withTags && r.RequestUri!.AbsolutePath == "/api/mail/tags"
            ? JsonContent.Create(new MailTagListDto([Kpi, Sign], [new MailTagDto(Guid.NewGuid(), "Team", "#d19a2a", null, false, 100)], new Dictionary<Guid, int>()))
            : null);
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var ph = new PhoneState(ctx.JSInterop.JSRuntime);
        ph.OnPhoneChanged(phone);
        var tags = new MailTagService(auth);
        if (withTags) await tags.LoadAsync();
        ctx.Services.AddSingleton(ph);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(tags);
        ctx.Services.AddSingleton(new MailService(auth, http));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    [Fact]
    public async Task Schedule_send_is_a_visible_button_beside_Send_with_the_presets()
    {
        using var ctx = await Context(false);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        Assert.Empty(cut.FindAll(".send-arrow"));
        Assert.Contains("Send", cut.Find(".split-send .send-main").TextContent);
        var schedule = cut.Find(".mc-sched-btn");
        Assert.Contains("Schedule send", schedule.TextContent);
        Assert.Empty(cut.FindAll(".mc-sched-menu"));
        schedule.Click();
        var menu = cut.Find(".mc-sched-menu").TextContent;
        Assert.Contains("Tomorrow morning", menu);
        Assert.Contains("Tomorrow afternoon", menu);
        Assert.Contains("Pick date", menu);
        Assert.Contains("Waits in Scheduled", menu);
        Assert.Equal(DateTime.Now.Hour < 15, menu.Contains("Later today"));
    }

    [Fact]
    public async Task Pick_date_and_time_opens_the_existing_schedule_dialog()
    {
        using var ctx = await Context(false);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        cut.Find(".mc-sched-btn").Click();
        cut.FindAll(".mc-sched-menu .send-dropdown-item").Last().Click();
        Assert.Contains("Schedule Send", cut.Find(".syno-picker-dialog").TextContent);
        Assert.Empty(cut.FindAll(".mc-sched-menu"));
    }

    [Fact]
    public async Task Desktop_window_has_a_drop_zone_with_the_limits_and_a_resize_handle_with_reset()
    {
        using var ctx = await Context(false);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        var dz = cut.Find(".mc-dz").TextContent;
        Assert.Contains("Drop files here to attach", dz);
        Assert.Contains("Release to attach", dz);
        Assert.Contains("Up to 20 files", dz);
        Assert.Contains("500 MB each", dz);
        Assert.Contains("browse this computer", dz);
        Assert.Contains("iPop Files", dz);
        Assert.Single(cut.FindAll(".mc-file-input"));
        Assert.Single(cut.FindAll(".mcw-rsz"));
        Assert.Equal("Reset size", cut.Find(".mcw-reset").TextContent.Trim());
        Assert.Empty(cut.FindAll(".m-mail-camera-input"));
    }

    [Fact]
    public async Task Phone_window_stays_full_screen_with_attach_tiles_instead_of_the_drop_zone_and_no_resize()
    {
        using var ctx = await Context(true);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        Assert.Empty(cut.FindAll(".mcw-rsz"));
        var tiles = cut.Find(".mc-tiles").TextContent;
        foreach (var label in new[] { "Photos", "Camera", "Files", "iPop Files" }) Assert.Contains(label, tiles);
        Assert.Single(cut.FindAll(".m-mail-camera-input"));
        Assert.Single(cut.FindAll(".m-mail-photo-input"));
        Assert.Single(cut.FindAll(".mc-file-input"));
        Assert.Empty(cut.FindAll(".mrte-bar button[aria-label='Photo']"));
        // Schedule send is visible on the phone too: next to Send in the top bar (and still in the keyboard toolbar).
        Assert.Single(cut.FindAll(".m-mail-compose-nav button[aria-label='Schedule send']"));
        Assert.Single(cut.FindAll(".m-mail-compose-nav button[aria-label='Send']"));
    }

    [Fact]
    public async Task Tag_picker_lists_official_then_my_tags_and_adds_the_prefix_with_a_Sent_as_line()
    {
        using var ctx = await Context(false, withTags: true);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        Assert.Empty(cut.FindAll(".mc-sent"));
        await cut.Find(".mc-tagbtn").ClickAsync(new());
        var pop = cut.Find(".mc-tagpop");
        Assert.True(pop.TextContent.IndexOf("Official tags", StringComparison.Ordinal) < pop.TextContent.IndexOf("My tags", StringComparison.Ordinal));
        Assert.Contains("Performance targets", pop.TextContent);
        Assert.Contains("Team", pop.TextContent);
        await cut.FindAll(".mc-tagpop-it").First(b => b.TextContent.Contains("KPI")).ClickAsync(new());
        await cut.Find("input.subject-input").InputAsync(new() { Value = "Q4 target" });
        Assert.Equal("Sent as: “[KPI] Q4 target”", cut.Find(".mc-sent").TextContent.Trim());
        Assert.Equal("KPI", cut.Find(".mc-subj-in .mtag").TextContent.Trim());   // the chip; the subject itself stays plain text
        Assert.Equal("Q4 target", cut.Find("input.subject-input").GetAttribute("value"));
        // Removing the chip takes the prefix away again.
        await cut.Find(".mc-subj-x").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.True(cut.FindAll(".mc-sent").Count == 0, "still there: " + cut.Find(".mc-subj").OuterHtml));
    }

    [Fact]
    public async Task A_draft_that_starts_with_a_tag_opens_with_the_chip_and_a_reply_subject_is_left_alone()
    {
        using var ctx = await Context(false, withTags: true);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        await cut.InvokeAsync(() => cut.Instance.OpenNew(initialSubject: "[KPI] Q4 target"));
        Assert.Equal("KPI", cut.Find(".mc-subj-in .mtag").TextContent.Trim());
        Assert.Equal("Q4 target", cut.Find("input.subject-input").GetAttribute("value"));
        await cut.InvokeAsync(() => cut.Instance.OpenNew(initialSubject: "Re: [KPI] Q4 target"));
        Assert.Empty(cut.FindAll(".mc-subj-in .mtag"));
        Assert.Equal("Re: [KPI] Q4 target", cut.Find("input.subject-input").GetAttribute("value"));
    }

    [Fact]
    public async Task Recipient_chips_show_department_and_tell_two_budis_apart_by_site_without_position_or_nik()
    {
        using var ctx = await Context(false);
        var cut = ctx.Render<MailComposer>(p => p.Add(c => c.IsOpen, true));
        var rows = new List<MemberSearchRow>
        {
            P("N-RINA-001", "Rina Wijaya", "Finance", "Sepanjang", "rina@santos.co.id", id: Guid.NewGuid(), photo: "photo-rina"),
            P("N-BUDI-002", "Budi Santoso", "ICT", "Sepanjang", "budi.santoso@santos.co.id", id: Guid.NewGuid()),
            P("N-BUDI-003", "Budi Santoso", "Procurement", "Karawang", "budi.s@santos.co.id", id: Guid.NewGuid()),
        };
        await cut.InvokeAsync(() => cut.Instance.OpenNew(initialTo: rows));
        var chips = cut.FindAll(".mc-pc");
        Assert.Equal(3, chips.Count);
        Assert.Equal("Finance", chips[0].QuerySelector("small")!.TextContent);
        Assert.Equal("ICT · Sepanjang", chips[1].QuerySelector("small")!.TextContent);
        Assert.Equal("Procurement · Karawang", chips[2].QuerySelector("small")!.TextContent);
        Assert.DoesNotContain("budi.s@santos.co.id", cut.Markup);       // email only when the site is the same too
        Assert.DoesNotContain("N-BUDI", cut.Markup);                     // the NIK is never shown
        Assert.Equal(3, cut.FindAll(".mc-pc .pav").Count);               // photo (or initials) on every chip
        Assert.Contains("/api/photos/photo-rina", cut.Markup);           // the photo comes from the photo id
    }

    [Fact]
    public async Task Draft_pill_says_nothing_until_something_was_saved()
    {
        using var ctx = await Context(false);
        var empty = ctx.Render<MailDraftPill>();
        Assert.Empty(empty.FindAll(".mc-saved"));
        var saved = ctx.Render<MailDraftPill>(p => p.Add(c => c.SavedAt, new DateTime(2026, 12, 18, 14, 32, 0)));
        Assert.Equal("Draft saved · 14:32", saved.Find(".mc-saved").TextContent.Trim());
        var saving = ctx.Render<MailDraftPill>(p => p.Add(c => c.Saving, true).Add(c => c.SavedAt, DateTime.Now));
        Assert.Contains("Saving", saving.Find(".mc-saved").TextContent);
    }
}
