using IPop.Api.Endpoints;
using IPop.Core.Entities;
using Xunit;

namespace IPop.Tests;

/// The media view-ticket must follow the same mail rule as download/thumbnail: a recipient of a still-pending
/// (scheduled, not yet delivered) mail cannot stream its files, while the uploader keeps their own pending upload.
public sealed class MailViewTicketAccessTests
{
    private static MailAttachment Att(Guid? mailId, Guid? uploader) => new()
    {
        Id = Guid.NewGuid(), MailId = mailId, UploaderId = uploader, FileName = "a.pdf", FileSize = 1,
        MimeType = "application/pdf", SynologyServer = "local", SynologyPath = "x", CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public async Task Pending_folder_recipient_cannot_get_a_view_ticket_but_delivered_recipient_can()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var c = t.AddUser("C");
        var mail = new Mail { Id = Guid.NewGuid(), Subject = "s", Body = "b", SenderId = a.Id, SentAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };
        t.Db.Mails.Add(mail);
        t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = mail.Id, UserId = b.Id, RecipientType = "to", Folder = "pending", CreatedAt = DateTime.UtcNow });
        t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = mail.Id, UserId = c.Id, RecipientType = "to", Folder = "inbox", CreatedAt = DateTime.UtcNow });
        var att = Att(mail.Id, a.Id);
        t.Db.MailAttachments.Add(att);
        t.Db.SaveChanges();

        await using var v = t.Verify();
        Assert.False(await MediaStreamEndpoints.CanReadMailAsync(v, att, b.Id, default));
        Assert.True(await MediaStreamEndpoints.CanReadMailAsync(v, att, c.Id, default));
    }

    [Fact]
    public async Task Uploader_keeps_access_to_their_own_unlinked_upload()
    {
        using var t = new TestDb();
        var a = t.AddUser("A");
        var b = t.AddUser("B");
        var att = Att(null, a.Id);
        await using var v = t.Verify();
        Assert.True(await MediaStreamEndpoints.CanReadMailAsync(v, att, a.Id, default));
        Assert.False(await MediaStreamEndpoints.CanReadMailAsync(v, att, b.Id, default));
    }
}
