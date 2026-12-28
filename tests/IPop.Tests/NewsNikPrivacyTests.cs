using System.Text.Json;
using IPop.Application.News;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.News;
using IPop.Infrastructure.Search.Providers;
using IPop.Api.Endpoints;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Item 241 (BIGIS 229), NIK privacy step B for News & Memos. Office rule: NIK and position go to
/// the Admin role only, but a user still sees their own NIK. "user" audience targets take a user id,
/// a NIK still works, and replies carry the user id plus name and email/site, never a NIK.
public class NewsNikPrivacyTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record World(TestDb T, User Hr, User Admin, User Reader, User TwinA, User TwinB) : IDisposable
    {
        public void Dispose() => T.Dispose();
    }

    /// HR (news manager, not Admin), an Admin, a reader, and two people who share a name but have
    /// different email addresses and sites. Every NIK is distinctive so a leak is easy to spot.
    private static World Seed()
    {
        var t = new TestDb();
        var hr = t.AddHr("NIKHR9001");
        var admin = t.AddAdmin("NIKADM9002");
        var reader = t.AddUser("NIKRDR9003");
        var a = t.AddUser("NIKTWA9004");
        var b = t.AddUser("NIKTWB9005");
        var sepanjang = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang", IsActive = true };
        var karawang = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Karawang", IsActive = true };
        t.Db.Sites.AddRange(sepanjang, karawang);
        // TestDb names people "User {nik}" with a NIK-based email; real names and emails here, so a NIK in a reply is a leak.
        foreach (var (u, name, mail) in new[] { (hr, "Hana HR", "hana@t.co"), (admin, "Adi Admin", "adi@t.co"), (reader, "Rina Reader", "rina@t.co") })
        {
            var row = t.Db.Users.Single(x => x.Id == u.Id);
            row.Name = name; row.Email = mail;
        }
        foreach (var (u, site, mail) in new[] { (a, sepanjang, "budi.s@t.co"), (b, karawang, "budi.k@t.co") })
        {
            var row = t.Db.Users.Single(x => x.Id == u.Id);
            row.Name = "Budi Santoso"; row.SiteId = site.Id; row.Email = mail;
        }
        t.Db.SaveChanges();
        // Re-read so the records carry the new names.
        User Fresh(User u) => t.Verify().Users.AsNoTracking().Single(x => x.Id == u.Id);
        return new World(t, Fresh(hr), Fresh(admin), Fresh(reader), Fresh(a), Fresh(b));
    }

    private static string[] AllNiks(World w) => [w.Hr.Nik, w.Admin.Nik, w.Reader.Nik, w.TwinA.Nik, w.TwinB.Nik];

    private static void AssertNoNik(object? payload, params string[] niks)
    {
        var json = JsonSerializer.Serialize(payload, Web);
        foreach (var nik in niks) Assert.DoesNotContain(nik, json);
        // No position field carries a value either (the DTOs only ever send null).
        Assert.DoesNotMatch("\"(hrisPosition|position)\":\"", json);
    }

    private static async Task<Guid> PublishToAsync(World w, string type, params NewsTargetInput[] targets)
    {
        var res = await new NewsService(w.T.Verify()).CreateAsync(w.Hr.Id, new CreateNewsRequest(
            type, "Privacy memo", "Body text", RequiresAcknowledgement: true, Targets: targets, Mode: "publish"), default);
        Assert.True(res.Success, res.Error);
        return res.News!.Id;
    }

    [Fact]
    public async Task User_target_by_user_id_is_stored_as_the_nik_and_reaches_the_person()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "memo", new NewsTargetInput("user", w.Reader.Id.ToString()));

        // The row keeps the NIK, so Dashboard and Calendar (which match on NIK) keep working.
        var row = await w.T.Verify().NewsTargets.SingleAsync(x => x.NewsPostId == id);
        Assert.Equal(w.Reader.Nik, row.Value);

        Assert.NotNull(await new NewsService(w.T.Verify()).GetAsync(id, w.Reader.Id, default));
        Assert.Null(await new NewsService(w.T.Verify()).GetAsync(id, w.TwinA.Id, default));
        var feed = await new NewsService(w.T.Verify()).ListAsync(w.Reader.Id, new NewsListFilter(Page: 1, PageSize: 20), default);
        Assert.Contains(feed.Items, x => x.Id == id);
    }

    [Fact]
    public async Task Legacy_nik_target_still_works_and_comes_back_as_the_user_id()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "memo", new NewsTargetInput("user", w.Reader.Nik));

        var detail = await new NewsService(w.T.Verify()).GetAsync(id, w.Reader.Id, default);
        Assert.NotNull(detail);
        var target = Assert.Single(detail!.Targets);
        Assert.Equal(w.Reader.Id.ToString("D"), target.Value);
        Assert.Equal(w.Reader.Name, target.Label);
        Assert.Equal(1, detail.AckTotal);
    }

    [Fact]
    public async Task A_row_holding_a_user_id_is_matched_too()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "news", new NewsTargetInput("department", "NONE"));
        // Rows written by a future client or by hand may hold the user id directly.
        var db = w.T.Verify();
        db.NewsTargets.Add(new NewsTarget { Id = Guid.NewGuid(), NewsPostId = id, Kind = "user", Value = w.TwinB.Id.ToString("D") });
        await db.SaveChangesAsync();

        Assert.NotNull(await new NewsService(w.T.Verify()).GetAsync(id, w.TwinB.Id, default));
        Assert.Null(await new NewsService(w.T.Verify()).GetAsync(id, w.TwinA.Id, default));
        var visible = await NewsService.VisiblePostIdsAsync(w.T.Verify(), w.TwinB.Id, default);
        Assert.Contains(id, visible);
    }

    [Fact]
    public async Task Reader_list_detail_counts_discussion_and_search_carry_no_one_elses_nik()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "memo",
            new NewsTargetInput("user", w.Reader.Id.ToString()), new NewsTargetInput("user", w.TwinA.Nik),
            new NewsTargetInput("user", w.TwinB.Id.ToString()));
        var db = w.T.Verify();
        db.NewsComments.Add(new NewsComment { Id = Guid.NewGuid(), NewsPostId = id, AuthorId = w.TwinA.Id, Body = "Noted", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var svc = new NewsService(w.T.Verify());
        var others = AllNiks(w).Where(n => n != w.Reader.Nik).ToArray();

        AssertNoNik(await svc.ListAsync(w.Reader.Id, new NewsListFilter(Page: 1, PageSize: 20), default), others);
        AssertNoNik(await new NewsService(w.T.Verify()).GetAsync(id, w.Reader.Id, default), others);
        AssertNoNik(await new NewsService(w.T.Verify()).GetCountsAsync(w.Reader.Id, default), others);
        AssertNoNik(await NewsEndpoints.GetDiscussionAsync(w.T.Verify(), id, w.Reader.Id, default), others);
        AssertNoNik(await new NewsService(w.T.Verify()).AcknowledgeAsync(w.Reader.Id, id, default), others);
        var search = await new NewsSearchProvider(w.T.Verify(), new NewsService(w.T.Verify()))
            .SearchAsync(new SearchQuery(w.Reader.Id, "privacy", 1, 20), default);
        Assert.NotEmpty(search.Items);
        AssertNoNik(search, others);
    }

    [Fact]
    public async Task Author_nik_goes_to_the_author_and_admin_only()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "news");

        Assert.Equal("", (await new NewsService(w.T.Verify()).GetAsync(id, w.Reader.Id, default))!.AuthorNik);
        Assert.Equal(w.Hr.Nik, (await new NewsService(w.T.Verify()).GetAsync(id, w.Hr.Id, default))!.AuthorNik);
        Assert.Equal(w.Hr.Nik, (await new NewsService(w.T.Verify()).GetAsync(id, w.Admin.Id, default))!.AuthorNik);
    }

    [Fact]
    public async Task Ack_report_shows_niks_to_admin_but_not_to_an_hr_manager()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "memo",
            new NewsTargetInput("user", w.Reader.Id.ToString()), new NewsTargetInput("user", w.TwinA.Id.ToString()));

        var hrView = await new NewsService(w.T.Verify()).GetAckReportAsync(w.Hr.Id, id, default);
        Assert.NotNull(hrView);
        Assert.Equal(2, hrView!.Total);
        Assert.All(hrView.Entries, e => { Assert.Null(e.Nik); Assert.Null(e.Position); });
        AssertNoNik(hrView, AllNiks(w));
        // Each row still has a key: the user id (avatars and duplicate names use it).
        Assert.Contains(hrView.Entries, e => e.UserId == w.Reader.Id);

        var adminView = await new NewsService(w.T.Verify()).GetAckReportAsync(w.Admin.Id, id, default);
        Assert.Contains(adminView!.Entries, e => e.Nik == w.Reader.Nik);
        Assert.All(adminView.Entries, e => Assert.Null(e.Position));

        Assert.Null(await new NewsService(w.T.Verify()).GetAckReportAsync(w.Reader.Id, id, default));
    }

    [Fact]
    public async Task Same_name_targets_carry_email_hints_so_they_can_be_told_apart()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "news",
            new NewsTargetInput("user", w.TwinA.Id.ToString()), new NewsTargetInput("user", w.TwinB.Nik));

        var detail = await new NewsService(w.T.Verify()).GetAsync(id, w.Hr.Id, default);
        var a = Assert.Single(detail!.Targets, x => x.Value == w.TwinA.Id.ToString("D"));
        var b = Assert.Single(detail.Targets, x => x.Value == w.TwinB.Id.ToString("D"));
        Assert.Equal("Budi Santoso", a.Label);
        Assert.Equal("Budi Santoso", b.Label);
        Assert.Equal("budi.s@t.co", a.Hint);
        Assert.Equal("budi.k@t.co", b.Hint);
        AssertNoNik(detail.Targets, AllNiks(w));
    }

    [Fact]
    public async Task Hint_falls_back_to_the_site_when_there_is_no_email()
    {
        using var w = Seed();
        var row = w.T.Db.Users.Single(x => x.Id == w.TwinA.Id); row.Email = ""; w.T.Db.SaveChanges();
        var people = await NewsUserTargets.LookupAsync(w.T.Verify(), [("user", w.TwinA.Nik)], default);
        var dto = NewsUserTargets.ToDto("user", w.TwinA.Nik, people);
        Assert.Equal("Sepanjang", dto.Hint);
        Assert.Equal(w.TwinA.Id.ToString("D"), dto.Value);
    }

    [Fact]
    public async Task An_unmatched_nik_is_never_echoed_back()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "news", new NewsTargetInput("user", "NIKGONE9999"));

        var detail = await new NewsService(w.T.Verify()).GetAsync(id, w.Hr.Id, default);
        var target = Assert.Single(detail!.Targets);
        Assert.Equal(NewsUserTargets.UnknownMarker, target.Value);
        AssertNoNik(detail, "NIKGONE9999");
    }

    [Fact]
    public async Task Composer_draft_stores_nik_but_returns_user_id_with_name()
    {
        using var w = Seed();
        var composer = new NewsComposerService(w.T.Verify(), new NewsService(w.T.Verify()));
        var created = await composer.CreateDraftAsync(w.Hr.Id, new CreateNewsDraftRequest(), default);
        Assert.True(created.Success, created.Error);
        var draft = created.Draft!;

        var saved = await new NewsComposerService(w.T.Verify(), new NewsService(w.T.Verify())).SaveDraftAsync(w.Hr.Id, draft.Id,
            new SaveNewsDraftRequest(draft.Version, new NewsDraftSnapshotDto(Type: "memo", Title: "Draft", Body: "x",
                Targets: [new NewsTargetInput("user", w.TwinB.Id.ToString(), "client label", "client hint"),
                          new NewsTargetInput("user", w.Reader.Nik)])), default);
        Assert.True(saved.Success, saved.Error);

        var stored = await w.T.Verify().NewsComposerDrafts.AsNoTracking().SingleAsync(d => d.Id == draft.Id);
        Assert.Contains(w.TwinB.Nik, stored.TargetsJson);
        Assert.DoesNotContain("client label", stored.TargetsJson);

        var back = await new NewsComposerService(w.T.Verify(), new NewsService(w.T.Verify())).GetDraftAsync(w.Hr.Id, draft.Id, default);
        var targets = back.Draft!.Snapshot.Targets!;
        Assert.Contains(targets, x => x.Value == w.TwinB.Id.ToString("D") && x.Label == "Budi Santoso" && x.Hint == "budi.k@t.co");
        Assert.Contains(targets, x => x.Value == w.Reader.Id.ToString("D"));
        AssertNoNik(back, AllNiks(w).Where(n => n != w.Hr.Nik).ToArray());

        // Publishing the draft gives the live post NIK rows the targeted people can see.
        var promoted = await new NewsComposerService(w.T.Verify(), new NewsService(w.T.Verify()))
            .PromoteDraftAsync(w.Hr.Id, draft.Id, new PromoteNewsDraftRequest(back.Draft.Version, Mode: "publish"), default);
        Assert.True(promoted.Success, promoted.Error);
        var postId = promoted.News!.Id;
        var rows = await w.T.Verify().NewsTargets.Where(x => x.NewsPostId == postId).Select(x => x.Value).ToListAsync();
        Assert.Equal([w.Reader.Nik, w.TwinB.Nik], rows.Order().ToList());
        Assert.NotNull(await new NewsService(w.T.Verify()).GetAsync(postId, w.TwinB.Id, default));
    }

    [Fact]
    public async Task Update_accepts_user_ids_too()
    {
        using var w = Seed();
        var id = await PublishToAsync(w, "news", new NewsTargetInput("user", w.Reader.Nik));
        var upd = await new NewsService(w.T.Verify()).UpdateAsync(w.Hr.Id, id,
            new UpdateNewsRequest(Targets: [new NewsTargetInput("user", w.TwinA.Id.ToString())]), default);
        Assert.True(upd.Success, upd.Error);
        Assert.Null(await new NewsService(w.T.Verify()).GetAsync(id, w.Reader.Id, default));
        Assert.NotNull(await new NewsService(w.T.Verify()).GetAsync(id, w.TwinA.Id, default));
        Assert.Equal(w.TwinA.Nik, (await w.T.Verify().NewsTargets.SingleAsync(x => x.NewsPostId == id)).Value);
    }
}
