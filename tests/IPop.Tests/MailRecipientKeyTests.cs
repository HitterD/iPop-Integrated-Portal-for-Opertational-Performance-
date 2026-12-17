using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Mail addresses people by user id so a normal user never needs a colleague's NIK (office rule:
/// NIK is admin-only). A NIK still works for older clients and stored drafts.
public class MailRecipientKeyTests
{
    private static ComposeMailRequest Req(IReadOnlyList<string> to, IReadOnlyList<string>? cc = null, IReadOnlyList<string>? bcc = null,
        IReadOnlyList<MailGroupRef>? groups = null)
        => new("Hello", "<p>x</p>", to, cc ?? [], bcc ?? [], Groups: groups);

    [Fact]
    public async Task Send_accepts_user_ids_nik_and_a_mix_with_one_row_per_person()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var c = t.AddUser("C");
        var d = t.AddUser("D");

        var res = await new MailService(t.Verify()).SendAsync(a.Id,
            Req([b.Id.ToString(), c.Nik], [d.Id.ToString("N")], [b.Nik]), default);

        Assert.True(res.Success, res.Error);
        var rows = await t.Verify().MailRecipients.Where(r => r.MailId == res.MailId && r.RecipientType != "from").ToListAsync();
        Assert.Equal(3, rows.Count);                                   // b typed twice (id + NIK) is still one person
        Assert.Equal("to", rows.Single(r => r.UserId == b.Id).RecipientType);
        Assert.Equal("to", rows.Single(r => r.UserId == c.Id).RecipientType);
        Assert.Equal("cc", rows.Single(r => r.UserId == d.Id).RecipientType);
    }

    [Fact]
    public async Task Send_rejects_an_unknown_or_inactive_user_id()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var gone = t.AddUser("GONE", active: false);
        var svc = new MailService(t.Verify());

        Assert.Equal("recipient_not_found", (await svc.SendAsync(a.Id, Req([Guid.NewGuid().ToString()]), default)).Error);
        Assert.Equal("recipient_not_found", (await svc.SendAsync(a.Id, Req([gone.Id.ToString()]), default)).Error);
    }

    [Fact]
    public async Task Preview_reports_unknown_keys_as_invalid_and_counts_ids()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var ghost = Guid.NewGuid().ToString();

        var p = await new MailService(t.Verify()).PreviewRecipientsAsync(a.Id, Req([b.Id.ToString(), ghost]), default);

        Assert.Equal(1, p.Total);
        Assert.Equal(ghost, Assert.Single(p.Invalid));
    }

    [Fact]
    public async Task A_draft_keeps_recipient_ids_and_reopens_with_them()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var saved = await new MailService(t.Verify()).SaveDraftAsync(a.Id, Req([b.Id.ToString()]), default);
        Assert.True(saved.Success, saved.Error);

        var detail = await new MailService(t.Verify()).GetAsync(a.Id, saved.MailId!.Value, default);

        var r = Assert.Single(detail!.Recipients.Where(x => x.RecipientType == "to"));
        Assert.Equal(b.Id, r.UserId);
    }

    [Fact]
    public async Task Skipped_members_and_readers_carry_the_user_id()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var gone = t.AddUser("GONE", active: false);
        var g = new DirGroup { Id = Guid.NewGuid(), Name = "HSE" };
        t.Db.DirGroups.Add(g);
        foreach (var u in new[] { b, gone }) t.Db.Add(new UserDirGroup { UserId = u.Id, DirGroupId = g.Id });
        t.Db.SaveChanges();
        var svc = new MailService(t.Verify());

        var preview = await svc.PreviewRecipientsAsync(a.Id, Req([], groups: [new("to", "shared", g.Id)]), default);
        Assert.Equal(gone.Id, Assert.Single(preview.Skipped).UserId);

        var sent = await svc.SendAsync(a.Id, Req([b.Id.ToString()]), default);
        await new MailService(t.Verify()).MarkReadAsync(b.Id, sent.MailId!.Value, default);
        var readers = await new MailService(t.Verify()).GetReadersAsync(a.Id, sent.MailId.Value, read: true, 1, 20, default);
        Assert.Equal(b.Id, Assert.Single(readers!.Items).UserId);
    }

    [Fact]
    public async Task Folder_sender_filter_takes_a_user_id_or_a_nik()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var c = t.AddUser("C");
        await new MailService(t.Verify()).SendAsync(a.Id, Req([c.Id.ToString()]), default);
        await new MailService(t.Verify()).SendAsync(b.Id, Req([c.Id.ToString()]), default);

        var byId = await new MailService(t.Verify()).GetFolderAsync(c.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(SenderNik: a.Id.ToString()), default);
        var byNik = await new MailService(t.Verify()).GetFolderAsync(c.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(SenderNik: a.Nik), default);

        Assert.Equal(a.Id, Assert.Single(byId.Items).SenderId);
        Assert.Equal(a.Id, Assert.Single(byNik.Items).SenderId);
    }

    [Fact]
    public async Task Search_text_matches_a_senders_nik_only_when_the_caller_is_allowed_to()
    {
        using var t = new TestDb();
        var a = t.AddUser("7710042");
        a.Name = "Alice";   // the test user's default name contains the NIK
        t.Db.SaveChanges();
        var c = t.AddUser("C");
        await new MailService(t.Verify()).SendAsync(a.Id, Req([c.Id.ToString()]), default);

        var user = await new MailService(t.Verify()).GetFolderAsync(c.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Query: "7710042"), default);
        var admin = await new MailService(t.Verify()).GetFolderAsync(c.Id, MailFolder.Inbox, 1, 20, new MailSearchRequest(Query: "7710042", IncludeNik: true), default);

        Assert.Empty(user.Items);
        Assert.Single(admin.Items);
    }
}

public class MailGroupKeyTests
{
    [Fact]
    public async Task Personal_group_members_can_be_picked_by_user_id_or_nik()
    {
        using var t = new TestDb();
        var b = t.AddUser("B");
        var c = t.AddUser("C");
        var gone = t.AddUser("GONE", active: false);

        var ids = await IPop.Api.Endpoints.MailGroupEndpoints.ResolveMembersAsync(t.Verify(), [b.Id.ToString(), c.Nik, gone.Id.ToString()], default);

        Assert.Equal(new[] { b.Id, c.Id }.OrderBy(x => x), ids!.OrderBy(x => x));
    }
}
