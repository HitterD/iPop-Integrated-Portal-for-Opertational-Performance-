using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using MailEntity = IPop.Core.Entities.Mail;

namespace IPop.Tests;

/// Review of PR #90 (subject tags): the filter and the chips parse the same way, an official name does not silently
/// kill a personal tag, and two people saving one name at once get a 422-style "already exists", not a crash.
public sealed class MailTagReviewFixTests
{
    private static void SendMail(TestDb t, Guid from, Guid to, string subject, DateTime at)
    {
        var m = new MailEntity { Id = Guid.NewGuid(), Subject = subject, Body = "b", SenderId = from, SentAt = at, CreatedAt = at };
        t.Db.Mails.Add(m);
        t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = m.Id, UserId = to, RecipientType = "to", Folder = "inbox", CreatedAt = at });
        t.Db.SaveChanges();
    }

    // ── 1. chips and filter agree ────────────────────────────────────────────

    [Theory]
    [InlineData("[ KPI ] spaced")]
    [InlineData("[kpi]lower")]
    [InlineData("Re: [  Kpi ] reply")]
    public async Task A_subject_that_shows_a_chip_also_shows_up_when_filtering_by_that_tag(string subject)
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        SendMail(t, a.Id, b.Id, subject, DateTime.UtcNow);
        var known = await MailTagCatalog.KnownAsync(t.Db, b.Id, default);
        Assert.Single(MailSubjectTags.Parse(subject, known).Tags);        // the chip is drawn…

        var page = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Tag: "KPI"), default);
        Assert.Equal(subject, Assert.Single(page.Items).Subject);          // …so the filter finds it,
        Assert.Equal(1, page.TotalCount);                                  // …and the count says one.
    }

    [Fact]
    public async Task A_personal_tag_with_a_space_in_its_name_is_found_whatever_the_spacing_in_the_subject()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        Assert.True((await new MailTagManager(t.Db).CreateMineAsync(b.Id, "Big team", "#d19a2a", default)).Ok);
        SendMail(t, a.Id, b.Id, "[Big   team] x", DateTime.UtcNow);
        SendMail(t, a.Id, b.Id, "[ BIG TEAM ] y", DateTime.UtcNow.AddMinutes(-1));
        SendMail(t, a.Id, b.Id, "[Big] not it", DateTime.UtcNow.AddMinutes(-2));
        var page = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Tag: "big team"), default);
        Assert.Equal(["[Big   team] x", "[ BIG TEAM ] y"], page.Items.Select(i => i.Subject).ToArray());
    }

    // ── 2. an official name vs personal tags of the same name ────────────────

    [Fact]
    public async Task Creating_an_official_tag_switches_off_personal_tags_of_the_same_name_and_says_how_many()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B"); var c = t.AddUser("C");
        var svc = new MailTagManager(t.Db);
        var mineA = (await svc.CreateMineAsync(a.Id, "Finance", "#d19a2a", default)).Tag!;
        await svc.CreateMineAsync(b.Id, "finance", "#1f8fa6", default);
        await svc.CreateMineAsync(c.Id, "Budget", "#1f8fa6", default);

        var made = await svc.CreateOfficialAsync("FINANCE", "Money matters", "#3a86c8", default);
        Assert.True(made.Ok);
        Assert.Equal(2, made.Replaced);                                   // Admin is told: two people had one

        var rows = t.Verify().MailTags.Where(x => x.OwnerUserId != null).ToList();
        Assert.Equal(2, rows.Count(x => !x.IsActive));                    // kept, not deleted…
        Assert.True(rows.Single(x => x.Name == "Budget").IsActive);       // …and nobody else touched
        var known = await MailTagCatalog.KnownAsync(t.Db, a.Id, default);
        Assert.True(MailSubjectTags.Parse("[Finance] x", known).Tags.Single().IsOfficial);   // the official tag answers the subject
        Assert.False((await svc.ListAsync(a.Id, default)).Mine.Single().IsActive);            // and the list can say "replaced"

        // They can rename it (works again) or delete it.
        var renamed = await svc.UpdateMineAsync(a.Id, mineA.Id, "Finance team", null, default);
        Assert.True(renamed.Ok && renamed.Tag!.IsActive);
        Assert.True(await svc.DeleteMineAsync(b.Id, t.Verify().MailTags.Single(x => x.OwnerUserId == b.Id).Id, default));
    }

    [Fact]
    public async Task A_recolour_does_not_bring_a_replaced_personal_tag_back_to_life()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var svc = new MailTagManager(t.Db);
        var mine = (await svc.CreateMineAsync(a.Id, "Finance", "#d19a2a", default)).Tag!;
        await svc.CreateOfficialAsync("Finance", null, "#3a86c8", default);
        Assert.True((await svc.UpdateMineAsync(a.Id, mine.Id, "FINANCE", "#1f8fa6", default)).Ok);   // same name, new colour
        Assert.False(t.Verify().MailTags.Single(x => x.OwnerUserId == a.Id).IsActive);
    }

    // ── 3. a race on one name ends as "already exists" ───────────────────────

    /// Runs a rival insert just before the save, standing in for a second request that got through the same existence check.
    private sealed class RivalInsert(Func<IPopDbContext> rival, Action<IPopDbContext> add) : SaveChangesInterceptor
    {
        private bool done;
        public override InterceptionResult<int> SavingChanges(DbContextEventData e, InterceptionResult<int> result) { Fire(); return result; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default) { Fire(); return new(result); }
        private void Fire()
        {
            if (done) return;
            done = true;
            using var other = rival();
            add(other);
            other.SaveChanges();
        }
    }

    private static MailTagManager Racing(TestDb t, Action<IPopDbContext> rivalAdds)
    {
        var opts = new DbContextOptionsBuilder<IPopDbContext>(t.Options)
            .AddInterceptors(new RivalInsert(() => new IPopDbContext(t.Options), rivalAdds)).Options;
        return new MailTagManager(new IPopDbContext(opts));
    }

    private static MailTag Tag(Guid? owner, string name) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = owner, Name = name, NormalizedName = name.ToUpperInvariant(), Color = "#d19a2a",
        SortOrder = 100, IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task Two_saves_of_one_personal_name_at_once_end_as_duplicate_not_a_crash()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var res = await Racing(t, db => db.MailTags.Add(Tag(a.Id, "Team"))).CreateMineAsync(a.Id, "Team", "#d19a2a", default);
        Assert.False(res.Ok);
        Assert.Equal("duplicate", res.Code);
        Assert.Single(t.Verify().MailTags.Where(x => x.OwnerUserId == a.Id));
    }

    [Fact]
    public async Task Two_saves_of_one_official_name_at_once_end_as_duplicate_not_a_crash()
    {
        using var t = new TestDb();
        var res = await Racing(t, db => db.MailTags.Add(Tag(null, "FINANCE"))).CreateOfficialAsync("Finance", null, "#3a86c8", default);
        Assert.Equal("duplicate", res.Code);
    }

    [Fact]
    public async Task A_rename_racing_another_rename_ends_as_duplicate()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var mine = (await new MailTagManager(t.Db).CreateMineAsync(a.Id, "Team", "#d19a2a", default)).Tag!;
        var res = await Racing(t, db => db.MailTags.Add(Tag(a.Id, "Squad"))).UpdateMineAsync(a.Id, mine.Id, "Squad", null, default);
        Assert.Equal("duplicate", res.Code);
    }
}
