using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using Xunit;
using MailEntity = IPop.Core.Entities.Mail;

namespace IPop.Tests;

/// "Load more" continues after the last mail the reader has, so a mail archived/deleted above it meanwhile cannot
/// slide an unseen mail over the page edge (what offset paging did).
public sealed class MailCursorPagingTests
{
    private static List<Guid> Seed(TestDb t, Guid from, Guid to, int n, DateTime start, bool sameTime = false)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < n; i++)
        {
            var at = sameTime ? start : start.AddMinutes(-i);
            var m = new MailEntity { Id = Guid.NewGuid(), Subject = $"m{i}", Body = "b", SenderId = from, SentAt = at, CreatedAt = at };
            t.Db.Mails.Add(m);
            t.Db.MailRecipients.Add(new MailRecipient { Id = Guid.NewGuid(), MailId = m.Id, UserId = to, RecipientType = "to", Folder = "inbox", CreatedAt = at });
            ids.Add(m.Id);
        }
        t.Db.SaveChanges();
        return ids;
    }

    private static async Task<List<Guid>> Walk(TestDb t, Guid reader, int pageSize)
    {
        var seen = new List<Guid>();
        var first = await new MailService(t.Verify()).GetFolderAsync(reader, MailFolder.Inbox, 1, pageSize, null, default);
        seen.AddRange(first.Items.Select(i => i.Id));
        var cursor = first.NextCursor;
        while (cursor is not null)
        {
            var p = await new MailService(t.Verify()).GetFolderAsync(reader, MailFolder.Inbox, 2, pageSize, new MailSearchRequest(After: cursor), default);
            seen.AddRange(p.Items.Select(i => i.Id));
            cursor = p.NextCursor;
        }
        return seen;
    }

    [Fact]
    public async Task Cursor_walk_lists_every_mail_once_in_order()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = Seed(t, a.Id, b.Id, 7, DateTime.UtcNow);
        Assert.Equal(ids, await Walk(t, b.Id, 3));
    }

    [Fact]
    public async Task Mail_removed_above_the_cursor_does_not_make_one_unseen_mail_vanish()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = Seed(t, a.Id, b.Id, 6, DateTime.UtcNow);
        var first = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 3, null, default);
        // Another session archives the newest mail; with page=2 the reader would now skip ids[3].
        var row = t.Db.MailRecipients.Single(r => r.MailId == ids[0] && r.UserId == b.Id);
        row.Folder = "archive"; t.Db.SaveChanges();

        var next = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 2, 3, new MailSearchRequest(After: first.NextCursor), default);
        Assert.Equal(ids.Skip(3).ToList(), next.Items.Select(i => i.Id).ToList());
        Assert.Equal(5, next.TotalCount); // total reflects the whole list, not what is left
    }

    [Fact]
    public async Task Mails_sharing_one_timestamp_are_neither_repeated_nor_dropped()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = Seed(t, a.Id, b.Id, 8, DateTime.UtcNow, sameTime: true);
        var walked = await Walk(t, b.Id, 3);
        Assert.Equal(8, walked.Count);
        Assert.Equal(ids.OrderBy(x => x).ToList(), walked.OrderBy(x => x).ToList());
    }

    [Fact]
    public async Task Pinned_mails_come_first_and_the_cursor_crosses_into_unpinned()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = Seed(t, a.Id, b.Id, 5, DateTime.UtcNow);
        t.Db.MailRecipients.Single(r => r.MailId == ids[4] && r.UserId == b.Id).IsPinned = true; // oldest, pinned: first
        t.Db.SaveChanges();
        var walked = await Walk(t, b.Id, 2);
        Assert.Equal(new[] { ids[4], ids[0], ids[1], ids[2], ids[3] }, walked);
    }

    [Fact]
    public async Task Garbage_cursor_falls_back_to_the_requested_page()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = Seed(t, a.Id, b.Id, 4, DateTime.UtcNow);
        var p = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 2, 2, new MailSearchRequest(After: "nope"), default);
        Assert.Equal(ids.Skip(2).ToList(), p.Items.Select(i => i.Id).ToList());
    }

    [Fact]
    public async Task Last_page_has_no_cursor_even_when_the_count_is_an_exact_multiple_of_the_page_size()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        Seed(t, a.Id, b.Id, 6, DateTime.UtcNow);
        var first = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 1, 3, null, default);
        Assert.NotNull(first.NextCursor);
        var second = await new MailService(t.Verify()).GetFolderAsync(b.Id, MailFolder.Inbox, 2, 3, new MailSearchRequest(After: first.NextCursor), default);
        Assert.Equal(3, second.Items.Count);
        Assert.Null(second.NextCursor);
    }
}
