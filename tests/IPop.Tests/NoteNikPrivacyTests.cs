using System.Text.Json;
using IPop.Application.Notes;
using IPop.Core.Entities;
using IPop.Infrastructure.Notes;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Item 242 (Privacy NIK, step B): nothing the Notes service returns to a signed-in person carries anyone's NIK or
/// position, whoever asks (the owner, an editor, a plain viewer); people are told apart by user id, department,
/// site and email. The *Nik/*Position fields stay in the DTO shape (so a tab that has not reloaded still parses
/// the payload) but are never filled.
public class NoteNikPrivacyTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static NoteService Svc(TestDb t) => new(t.Verify());
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static User Person(TestDb t, string nik, string name, Guid? site = null)
    {
        var u = t.AddUser(nik);
        u.Name = name; u.Email = name.ToLowerInvariant().Replace(" ", ".") + "." + Guid.NewGuid().ToString("N")[..4] + "@t.co"; u.Position = "Head of Secrets " + nik; u.HrisPosition = "HRIS " + nik; u.SiteId = site;
        t.Db.SaveChanges();
        return u;
    }

    private static void AssertNoNikOrPosition(object? dto, params User[] people)
    {
        var json = JsonSerializer.Serialize(dto, Web);
        foreach (var p in people)
        {
            Assert.DoesNotContain(p.Nik, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Head of Secrets", json);
            Assert.DoesNotContain("HRIS " + p.Nik, json);
        }
    }

    [Fact]
    public async Task Page_sidebar_shares_comments_and_viewers_never_carry_a_nik_or_position()
    {
        using var t = new TestDb();
        var owner = Person(t, "NK-OWN-1001", "Olive Owner");
        var editor = Person(t, "NK-EDT-2002", "Edgar Editor");
        var viewer = Person(t, "NK-VWR-3003", "Vera Viewer");
        var page = (await Svc(t).CreateAsync(owner.Id, new CreateNoteRequest(null, "Plan", null, null, null, null), Ct)).Data!.Id;
        await Svc(t).AddShareAsync(owner.Id, page, new AddNoteShareRequest(editor.Id, null, NoteLevels.Edit), Ct);
        await Svc(t).AddShareAsync(owner.Id, page, new AddNoteShareRequest(viewer.Id, null, NoteLevels.Comment), Ct);
        Assert.True((await Svc(t).CreateThreadAsync(editor.Id, page, new CreateNoteThreadRequest("q", "a", "Hello", null), Ct)).Success);
        var all = new[] { owner, editor, viewer };

        foreach (var who in all)
        {
            var seen = await Svc(t).GetPageAsync(who.Id, page, Ct);
            Assert.True(seen.Success, seen.Error);
            Assert.Equal(owner.Id, seen.Data!.OwnerId);
            Assert.Equal("Olive Owner", seen.Data.OwnerName);
            Assert.Equal(string.Empty, seen.Data.OwnerNik);   // not null: a tab that has not reloaded calls .Equals on it
            AssertNoNikOrPosition(seen.Data, all);

            var side = await Svc(t).GetSidebarAsync(who.Id, Ct);
            Assert.Equal(owner.Id, side.Pages.Single(p => p.Id == page).OwnerId);
            AssertNoNikOrPosition(side, all);

            AssertNoNikOrPosition((await Svc(t).GetThreadsAsync(who.Id, page, Ct)).Data, all);
        }

        var shares = (await Svc(t).GetSharesAsync(owner.Id, page, Ct)).Data!;
        Assert.Equal(owner.Id, shares.OwnerId);
        Assert.Equal(string.Empty, shares.OwnerNik);
        Assert.Equal(new[] { editor.Id, viewer.Id }.OrderBy(x => x), shares.Shares.Select(s => s.UserId!.Value).OrderBy(x => x));
        AssertNoNikOrPosition(shares, all);

        var threads = (await Svc(t).GetThreadsAsync(owner.Id, page, Ct)).Data!;
        Assert.Equal(editor.Id, threads.Single().Comments.Single().AuthorId);
        Assert.Equal(string.Empty, threads.Single().Comments.Single().AuthorNik);
        var viewers = (await Svc(t).GetViewersAsync(owner.Id, page, Ct)).Data!;
        Assert.Contains(viewers, v => v.UserId == viewer.Id);
        AssertNoNikOrPosition(viewers, all);
    }

    [Fact]
    public async Task People_search_tells_twins_apart_by_user_id_site_and_email_not_by_nik()
    {
        using var t = new TestDb();
        var sepanjang = new Site { Id = Guid.NewGuid(), Code = "SPJ", Name = "Sepanjang" };
        var karawang = new Site { Id = Guid.NewGuid(), Code = "KRW", Name = "Karawang" };
        t.Db.Sites.AddRange(sepanjang, karawang);
        t.Db.SaveChanges();
        var a = Person(t, "NK-TW-4001", "Budi Santoso", sepanjang.Id);
        var b = Person(t, "NK-TW-4002", "Budi Santoso", karawang.Id);
        var asker = Person(t, "NK-ASK-5005", "Asker One");

        var rows = await Svc(t).SearchPeopleAsync("budi santoso", Ct, asker.Id);
        Assert.Equal(2, rows.Count);
        Assert.NotEqual(rows[0].Id, rows[1].Id);
        Assert.All(rows, r => Assert.Equal(r.Id.ToString(), r.Nik));   // never the NIK; an old tab still gets a non-null, distinct key
        Assert.Equal("Sepanjang", rows.Single(r => r.Id == a.Id).Site);
        Assert.Equal("Karawang", rows.Single(r => r.Id == b.Id).Site);
        Assert.Equal(a.Email, rows.Single(r => r.Id == a.Id).Email);
        AssertNoNikOrPosition(rows, a, b, asker);

        // The picker line: Department · Site, with the email added because the two names are the same.
        Assert.EndsWith(a.Email, NotePersonLabel.Sub(rows.Single(r => r.Id == a.Id), rows));
        Assert.StartsWith("Sepanjang", NotePersonLabel.Sub(rows.Single(r => r.Id == a.Id), rows));
    }

    [Fact]
    public void Picker_line_adds_the_email_only_for_twin_names()
    {
        var one = new NotePersonDto(Guid.NewGuid(), null, "Rina", null, "ICT", null, "rina@t.co", "Sepanjang");
        var other = new NotePersonDto(Guid.NewGuid(), null, "Adi", null, "Finance", null, "adi@t.co", null);
        Assert.Equal("ICT · Sepanjang", NotePersonLabel.Sub(one, [one, other]));
        Assert.Equal("Finance", NotePersonLabel.Sub(other, [one, other]));
        var twin = one with { Id = Guid.NewGuid(), Email = "rina2@t.co" };
        Assert.Equal("ICT · Sepanjang · rina@t.co", NotePersonLabel.Sub(one, [one, twin]));
    }
}
