using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using Xunit;

namespace IPop.Tests;

/// The author's own copy is never unread (the row stores IsRead=false, as every mail sent before the rule does).
/// Recipients, the Inbox and the badges keep the stored flag.
public class MailOwnCopyUnreadTests
{
    private static MailService Svc(TestDb t) => new(t.Verify());

    private static Task<SendMailResult> Send(TestDb t, User from, User to, string subject, DateTime? at = null)
        => Svc(t).SendAsync(from.Id, new ComposeMailRequest(subject, "<p>x</p>", [to.Nik], [], [], ScheduledAt: at), default);

    private static async Task<MailSummaryDto> Row(TestDb t, User u, MailFolder folder, MailSearchRequest? search = null)
        => Assert.Single((await Svc(t).GetFolderAsync(u.Id, folder, 1, 20, search, default)).Items);

    private static Task<PagedResult<MailSummaryDto>> Unread(TestDb t, User u, MailFolder folder, string? label = null)
        => Svc(t).GetFolderAsync(u.Id, folder, 1, 20, new MailSearchRequest(UnreadOnly: true, Label: label), default);

    [Fact]
    public async Task Own_mail_is_read_in_every_folder_and_is_not_counted_by_the_unread_filter()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var id = (await Send(t, a, b, "Report")).MailId!.Value;
        Assert.False(t.Verify().MailRecipients.Single(r => r.MailId == id && r.UserId == a.Id).IsRead);

        Assert.True((await Row(t, a, MailFolder.Sent)).IsRead);
        Assert.True((await Svc(t).GetAsync(a.Id, id, default))!.IsRead);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Sent)).TotalCount);

        await Svc(t).ToggleStarAsync(a.Id, id, default);
        Assert.True((await Row(t, a, MailFolder.Starred)).IsRead);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Starred)).TotalCount);

        var db = t.Verify();
        var label = new MailLabel { Id = Guid.NewGuid(), UserId = a.Id, Name = "Work", Color = "#000000" };
        db.MailLabels.Add(label);
        db.MailLabelAssignments.Add(new MailLabelAssignment { Id = Guid.NewGuid(), LabelId = label.Id, MailId = id });
        await db.SaveChangesAsync();
        Assert.True((await Row(t, a, MailFolder.Inbox, new MailSearchRequest(Label: "Work"))).IsRead);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Inbox, "Work")).TotalCount);

        await Svc(t).MoveToFolderAsync(a.Id, id, MailFolder.Archive, default);
        Assert.True((await Row(t, a, MailFolder.Archive)).IsRead);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Archive)).TotalCount);

        await Svc(t).MoveToFolderAsync(a.Id, id, MailFolder.Trash, default);
        Assert.True((await Row(t, a, MailFolder.Trash)).IsRead);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Trash)).TotalCount);
    }

    [Fact]
    public async Task Drafts_scheduled_mail_and_out_of_office_replies_are_read_for_their_author()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        t.Db.MailAutoReplySettings.Add(new MailAutoReplySetting { Id = Guid.NewGuid(), UserId = b.Id, IsEnabled = true, Message = "Away" });
        await t.Db.SaveChangesAsync();

        await Svc(t).SaveDraftAsync(a.Id, new ComposeMailRequest("Draft", "<p>d</p>", [b.Nik], [], []), default);
        await Send(t, a, b, "Later", DateTime.UtcNow.AddDays(1));
        await Send(t, a, b, "Now");

        Assert.True((await Row(t, a, MailFolder.Draft)).IsRead);
        Assert.True((await Row(t, a, MailFolder.Scheduled)).IsRead);
        Assert.True((await Row(t, b, MailFolder.Sent)).IsRead);           // the automatic reply, seen by who is away
        Assert.False((await Row(t, a, MailFolder.Inbox)).IsRead);         // ... and unread for who receives it
        Assert.Equal(0, (await Unread(t, a, MailFolder.Draft)).TotalCount);
        Assert.Equal(0, (await Unread(t, a, MailFolder.Scheduled)).TotalCount);
        Assert.Equal(0, (await Unread(t, b, MailFolder.Sent)).TotalCount);
    }

    [Fact]
    public async Task Received_mail_stays_unread_until_opened_in_any_folder_and_badge_and_receipts_keep_their_rules()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var id = (await Send(t, a, b, "Hello")).MailId!.Value;

        Assert.False((await Row(t, b, MailFolder.Inbox)).IsRead);
        Assert.Equal(1, (await Svc(t).GetFolderCountsAsync(b.Id, default)).InboxUnread);
        Assert.Equal(0, (await Svc(t).GetFolderCountsAsync(a.Id, default)).InboxUnread);

        await Svc(t).MoveToFolderAsync(b.Id, id, MailFolder.Archive, default);
        Assert.False((await Row(t, b, MailFolder.Archive)).IsRead);
        Assert.False((await Svc(t).GetAsync(b.Id, id, default))!.IsRead);
        Assert.Equal(1, (await Unread(t, b, MailFolder.Archive)).TotalCount);

        await Svc(t).MarkReadAsync(b.Id, id, default);
        Assert.True((await Row(t, b, MailFolder.Archive)).IsRead);
        Assert.Null(t.Verify().MailRecipients.Single(r => r.MailId == id && r.UserId == b.Id).SeenAt);
        Assert.Null(t.Verify().MailRecipients.Single(r => r.MailId == id && r.UserId == a.Id).ReadAt);
    }

    /// Sending to yourself creates no Inbox row today; imported mail can have one, and it keeps the stored flag.
    [Fact]
    public async Task Own_mail_sitting_in_the_inbox_stays_unread_and_agrees_with_the_badge()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var id = (await Send(t, a, a, "Note to self")).MailId!.Value;
        var db = t.Verify();
        db.MailRecipients.Single(r => r.MailId == id).Folder = "inbox";
        await db.SaveChangesAsync();

        Assert.False((await Row(t, a, MailFolder.Inbox)).IsRead);
        Assert.False((await Svc(t).GetAsync(a.Id, id, default))!.IsRead);
        Assert.Equal(1, (await Unread(t, a, MailFolder.Inbox)).TotalCount);
        Assert.Equal(1, (await Svc(t).GetFolderCountsAsync(a.Id, default)).InboxUnread);
    }
}
