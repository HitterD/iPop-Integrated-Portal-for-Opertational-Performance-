using System.Data.Common;
using IPop.Api.Endpoints;
using IPop.Application.Mail;
using IPop.Core.Entities;
using IPop.Infrastructure.Mail;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPop.Tests;

/// "To: ..." and the read count on list rows: only for mail the reader wrote, one fixed set of queries per page.
public class MailOwnRowsTests
{
    private static MailService Svc(TestDb t) => new(t.Verify());

    private static void Track(TestDb t, DateTime since)
    {
        t.Db.AppSettings.Add(new AppSetting { Key = MailReceipts.TrackedSinceKey, ValueJson = System.Text.Json.JsonSerializer.Serialize(since), UpdatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
    }

    private static async Task<Guid> Send(TestDb t, User from, string[] to, string[]? cc = null, string[]? bcc = null, DateTime? at = null, IReadOnlyList<MailGroupRef>? groups = null)
    {
        var r = await Svc(t).SendAsync(from.Id, new ComposeMailRequest("Hi", "<p>x</p>", to, cc ?? [], bcc ?? [], ScheduledAt: at, Groups: groups), default);
        Assert.True(r.Success, r.Error);
        return r.MailId!.Value;
    }

    private static async Task<MailSummaryDto> Row(TestDb t, User u, MailFolder f, MailSearchRequest? s = null)
        => Assert.Single((await Svc(t).GetFolderAsync(u.Id, f, 1, 20, s, default)).Items);

    [Fact]
    public async Task My_mail_shows_recipients_and_reads_in_every_folder_and_nobody_else_gets_them()
    {
        using var t = new TestDb();
        Track(t, DateTime.UtcNow.AddDays(-1));
        var a = t.AddUser("A"); var b = t.AddUser("B"); var c = t.AddUser("C"); var x = t.AddUser("X");
        var id = await Send(t, a, [b.Nik], [c.Nik], [x.Nik]);
        await Svc(t).RecordSeenAsync(b.Id, id, default);
        await Svc(t).MarkReadAsync(c.Id, id, default);                       // the personal flag is not a receipt

        void Check(MailSummaryDto r)
        {
            Assert.Equal(new MailRowToDto("User B", 2), r.To);
            Assert.Equal(new MailRowReadDto(1, 3), r.Read);
        }
        Check(await Row(t, a, MailFolder.Sent));
        var pane = (await Svc(t).GetReceiptsAsync(a.Id, id, default))!;
        Assert.Equal((1, 3), (pane.Read, pane.Total));                       // the row and the reading pane agree
        Check(await Row(t, a, MailFolder.Sent, new MailSearchRequest(Query: "hi")));
        await Svc(t).ToggleStarAsync(a.Id, id, default);
        Check(await Row(t, a, MailFolder.Starred));
        await Svc(t).MoveToFolderAsync(a.Id, id, MailFolder.Archive, default);
        Check(await Row(t, a, MailFolder.Archive));
        await Svc(t).MoveToFolderAsync(a.Id, id, MailFolder.Trash, default);
        Check(await Row(t, a, MailFolder.Trash));

        foreach (var u in new[] { b, c, x })                                 // To, Cc and Bcc people learn nothing
        {
            var r = await Row(t, u, MailFolder.Inbox);
            Assert.Null(r.To);
            Assert.Null(r.Read);
        }
        await Svc(t).MoveToFolderAsync(x.Id, id, MailFolder.Archive, default);
        Assert.Null((await Row(t, x, MailFolder.Archive)).To);
    }

    [Fact]
    public async Task Mail_from_before_receipts_epop_imports_and_scheduled_mail_have_no_read_count()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var old = await Send(t, a, [b.Nik]);
        Assert.Null((await Row(t, a, MailFolder.Sent)).Read);                 // receipts never started
        Track(t, DateTime.UtcNow.AddDays(-1));
        Assert.NotNull((await Row(t, a, MailFolder.Sent)).Read);

        var db = t.Verify();
        var label = new MailLabel { Id = Guid.NewGuid(), UserId = a.Id, Name = MailReceipts.EpopLabel, Color = "#000000" };
        db.MailLabels.Add(label);
        db.MailLabelAssignments.Add(new MailLabelAssignment { Id = Guid.NewGuid(), LabelId = label.Id, MailId = old });
        await db.SaveChangesAsync();
        var imported = await Row(t, a, MailFolder.Sent);
        Assert.Null(imported.Read);
        Assert.Equal("User B", imported.To!.Name);

        await db.MailLabelAssignments.ExecuteDeleteAsync();
        await db.Mails.ExecuteUpdateAsync(m => m.SetProperty(x => x.SentAt, DateTime.UtcNow.AddDays(-9)));
        Assert.Null((await Row(t, a, MailFolder.Sent)).Read);

        await Send(t, a, [b.Nik], at: DateTime.UtcNow.AddDays(2));
        var later = await Row(t, a, MailFolder.Scheduled);
        Assert.Equal(new MailRowToDto("User B", 0), later.To);
        Assert.Null(later.Read);
    }

    [Fact]
    public async Task Outside_epop_addresses_are_named_but_never_counted_as_readers()
    {
        using var t = new TestDb();
        Track(t, DateTime.UtcNow.AddDays(-1));
        var a = t.AddUser("A"); var b = t.AddUser("B"); var ext = t.AddUser(MailReceipts.ExternalNikPrefix + "9");
        await Send(t, a, [b.Nik, ext.Nik]);
        var r = await Row(t, a, MailFolder.Sent);
        Assert.Equal(1, r.To!.More);
        Assert.Equal(new MailRowReadDto(0, 1), r.Read);
    }

    [Fact]
    public async Task A_group_is_named_as_a_group_and_a_recalled_mail_keeps_only_the_number()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var people = Enumerable.Range(0, 4).Select(i => t.AddUser($"G{i}")).ToList(); var cc = t.AddUser("CC1");
        var g = new MailGroup { Id = Guid.NewGuid(), OwnerId = a.Id, Name = "Plant Semarang" };
        t.Db.MailGroups.Add(g);
        t.Db.MailGroupMembers.AddRange(people.Select(p => new MailGroupMember { GroupId = g.Id, UserId = p.Id }));
        await t.Db.SaveChangesAsync();
        var id = await Send(t, a, [], [cc.Nik], groups: [new MailGroupRef("to", "personal", g.Id)]);
        Assert.Equal(new MailRowToDto("Plant Semarang", 1), (await Row(t, a, MailFolder.Sent)).To);

        var db = t.Verify();
        await db.MailRecipients.Where(r => r.MailId == id && r.RecipientType != "from").ExecuteDeleteAsync();
        await db.Mails.Where(m => m.Id == id).ExecuteUpdateAsync(m => m.SetProperty(x => x.RecipientGroupsJson, (string?)null));
        Assert.Equal(new MailRowToDto(null, 5), (await Row(t, a, MailFolder.Sent)).To);
    }

    [Fact]
    public async Task Mail_with_only_cc_or_bcc_people_names_one_of_them_and_the_pane_agrees_on_the_first_person()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B"); var c = t.AddUser("C");
        await Send(t, a, [], [b.Nik], [c.Nik]);
        Assert.Equal(new MailRowToDto("User B", 1), (await Row(t, a, MailFolder.Sent)).To);

        var many = Enumerable.Range(0, 12).Select(i => t.AddUser($"P{i}").Nik).ToArray();
        var id = await Send(t, a, many);
        var row = (await Svc(t).GetFolderAsync(a.Id, MailFolder.Sent, 1, 20, null, default)).Items.Single(i => i.Id == id);
        var pane = (await Svc(t).GetAsync(a.Id, id, default))!.Recipients.First(r => r.RecipientType == "to");
        Assert.Equal(new MailRowToDto(pane.Name, 11), row.To);
    }

    [Fact]
    public async Task Drafts_name_the_first_recipient_by_id_or_nik_and_say_when_there_is_none()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B"); var c = t.AddUser("C");
        var g = new MailGroup { Id = Guid.NewGuid(), OwnerId = a.Id, Name = "Team" };
        t.Db.MailGroups.Add(g);
        t.Db.MailGroupMembers.Add(new MailGroupMember { GroupId = g.Id, UserId = c.Id });
        await t.Db.SaveChangesAsync();
        async Task<MailRowToDto?> To(string[] to, string[] cc, IReadOnlyList<MailGroupRef>? groups = null)
        {
            var id = (await Svc(t).SaveDraftAsync(a.Id, new ComposeMailRequest("D", "<p>d</p>", to, cc, [], Groups: groups), default)).MailId!.Value;
            return (await Svc(t).GetFolderAsync(a.Id, MailFolder.Draft, 1, 20, null, default)).Items.Single(i => i.Id == id).To;
        }
        Assert.Equal(new MailRowToDto("User B", 1), await To([b.Id.ToString(), c.Nik], []));
        Assert.Equal(new MailRowToDto("User C", 0), await To([], [c.Nik]));
        Assert.Equal(new MailRowToDto("Team", 1), await To([], [b.Nik], [new MailGroupRef("to", "personal", g.Id)]));
        Assert.Equal(new MailRowToDto(null, 0), await To([], []));
    }

    [Fact]
    public async Task Scheduled_lists_what_leaves_first_on_top_across_pages()
    {
        using var t = new TestDb();
        var a = t.AddUser("A"); var b = t.AddUser("B");
        var ids = new Dictionary<int, Guid>();
        foreach (var d in new[] { 9, 2, 30, 1, 5 }) ids[d] = await Send(t, a, [b.Nik], at: DateTime.UtcNow.AddDays(d));
        var seen = new List<Guid>();
        string? after = null;
        do
        {
            var page = await Svc(t).GetFolderAsync(a.Id, MailFolder.Scheduled, 1, 2, new MailSearchRequest(After: after), default);
            seen.AddRange(page.Items.Select(i => i.Id));
            after = page.NextCursor;
        } while (after is not null);
        Assert.Equal(new[] { 1, 2, 5, 9, 30 }.Select(d => ids[d]), seen);
    }

    private sealed class Count : DbCommandInterceptor
    {
        public int N;
        public readonly List<string> Sql = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { N++; Sql.Add(c.CommandText); return ValueTask.FromResult(r); }
    }

    [Fact]
    public async Task The_number_of_queries_does_not_grow_with_the_rows_and_an_inbox_costs_none()
    {
        using var t = new TestDb();
        Track(t, DateTime.UtcNow.AddDays(-1));
        var a = t.AddUser("A"); var b = t.AddUser("B");
        async Task<int> Queries(User u, MailFolder f)
        {
            var n = new Count();
            await using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(n).Options);
            await new MailService(db).GetFolderAsync(u.Id, f, 1, 50, null, default);
            Assert.DoesNotContain(n.Sql, q => q.Contains("ROW_NUMBER"));   // would number every recipient in the table
            Assert.DoesNotContain(n.Sql, q => System.Text.RegularExpressions.Regex.IsMatch(q, @"\(\s*SELECT COUNT"));   // counts: one join, no subquery per mail
            if (f == MailFolder.Inbox) Assert.DoesNotContain(n.Sql, q => q.Contains("DraftState") || q.Contains("AppSettings") || q.Contains("RecipientGroupsJson"));
            return n.N;
        }
        await Send(t, a, [b.Nik]);
        var one = await Queries(a, MailFolder.Sent);
        var inbox = await Queries(b, MailFolder.Inbox);
        for (var i = 0; i < 20; i++) await Send(t, a, [b.Nik]);
        Assert.Equal(one, await Queries(a, MailFolder.Sent));
        Assert.Equal(inbox, await Queries(b, MailFolder.Inbox));
        Assert.Equal(inbox + 1, one);
    }

    [Fact]
    public void Nik_redaction_keeps_the_new_fields_and_they_hold_no_nik()
    {
        var me = Guid.NewGuid();
        var row = new MailSummaryDto(Guid.NewGuid(), Guid.NewGuid(), "X", "N9", "s", "p", null, true, false, false, 0, true, null,
            To: new MailRowToDto("User B", 1), Read: new MailRowReadDto(1, 2));
        var red = (PagedResult<MailSummaryDto>)MailNikRedaction.Apply(new PagedResult<MailSummaryDto>([row], 1, 1, 20), me)!;
        Assert.Equal("", red.Items[0].SenderNik);
        Assert.Equal(row.To, red.Items[0].To);
        Assert.False(MailNikRedaction.CarriesNik(typeof(MailRowToDto)) || MailNikRedaction.CarriesNik(typeof(MailRowReadDto)));
    }
}
