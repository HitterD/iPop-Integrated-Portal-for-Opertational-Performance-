using System.Data.Common;
using IPop.Application.Notes;
using IPop.Infrastructure.Notes;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IPop.Tests;

/// Every batch of keystrokes is one update. Storing it (like saving a title or the lock) only needs the lock and the
/// contributor list, so it must not read the page's document (up to 16 MB) or its text back from the database.
public class NoteTypingReadTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static NoteService Svc(TestDb t) => new(t.Verify());

    private sealed class Reads : DbCommandInterceptor
    {
        public readonly List<string> Sql = [];
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r)
        { Sql.Add(c.CommandText); return r; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e,
            InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { Sql.Add(c.CommandText); return ValueTask.FromResult(r); }

        public void AssertNoContentRead()
        {
            Assert.NotEmpty(Sql);
            Assert.DoesNotContain(Sql, s => s.Contains("\"YState\"") || s.Contains("\"PlainText\""));
        }
    }

    private static NoteService Spied(TestDb t, Reads reads) =>
        new(new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(reads).Options));

    private static async Task<Guid> PageAsync(TestDb t, Guid owner)
    {
        var page = (await Svc(t).CreateAsync(owner, new CreateNoteRequest(null, "P", null, null, null, null), Ct)).Data!.Id;
        await t.Verify().NotePages.Where(p => p.Id == page)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.YState, new byte[64 * 1024]).SetProperty(p => p.PlainText, "body"));
        return page;
    }

    [Fact]
    public async Task Storing_a_keystroke_update_does_not_read_the_page_content()
    {
        using var t = new TestDb();
        var a = t.AddUser("a");
        var page = await PageAsync(t, a.Id);

        var reads = new Reads();
        var stored = await Spied(t, reads).AppendUpdateAsync(a.Id, page, [1], Ct);

        Assert.True(stored.Success, stored.Error);
        reads.AssertNoContentRead();
    }

    [Fact]
    public async Task Saving_a_title_or_the_lock_does_not_read_the_page_content()
    {
        using var t = new TestDb();
        var a = t.AddUser("a");
        var page = await PageAsync(t, a.Id);

        var reads = new Reads();
        var titled = await Spied(t, reads).UpdateMetaAsync(a.Id, page, new UpdateNoteMetaRequest("New title", null, null, null, null, null, null), Ct);
        Assert.Equal("New title", titled.Data!.Title);
        Assert.NotNull((await Spied(t, reads).SetLockedAsync(a.Id, page, true, Ct)).Data!.LockedAt);

        reads.AssertNoContentRead();
        var row = await t.Verify().NotePages.AsNoTracking().SingleAsync(p => p.Id == page);
        Assert.Equal((64 * 1024, "body"), (row.YState!.Length, row.PlainText));
    }

    [Fact]
    public async Task Everyone_who_typed_is_kept_once_as_a_contributor()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var b = t.AddUser("b");
        var page = await PageAsync(t, a.Id);
        await Svc(t).AddShareAsync(a.Id, page, new AddNoteShareRequest(b.Id, null, NoteLevels.Edit), Ct);

        foreach (var who in new[] { a.Id, b.Id, a.Id, b.Id, b.Id })
        {
            Assert.True((await Svc(t).AppendUpdateAsync(who, page, [1], Ct)).Success);
            var now = await t.Verify().NotePages.AsNoTracking().SingleAsync(p => p.Id == page);
            Assert.Equal(who, now.UpdatedById);
        }

        var row = await t.Verify().NotePages.AsNoTracking().SingleAsync(p => p.Id == page);
        Assert.Equal($"{a.Id},{b.Id}", row.PendingContributors);
        Assert.Equal(5, await t.Verify().NoteUpdates.CountAsync(u => u.PageId == page));
    }

    /// Runs something once, after an update has read the page and just before its write transaction starts.
    private sealed class Between(Func<Task> other) : DbTransactionInterceptor
    {
        private bool done;
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection c,
            TransactionStartingEventData e, InterceptionResult<DbTransaction> r, CancellationToken ct = default)
        {
            if (!done) { done = true; await other(); }
            return r;
        }
    }

    [Fact]
    public async Task Two_people_starting_to_type_at_the_same_moment_are_both_kept()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var b = t.AddUser("b");
        var page = await PageAsync(t, a.Id);
        await Svc(t).AddShareAsync(a.Id, page, new AddNoteShareRequest(b.Id, null, NoteLevels.Edit), Ct);
        var second = new Between(async () => Assert.True((await Svc(t).AppendUpdateAsync(b.Id, page, [2], Ct)).Success));
        var first = new NoteService(new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>(t.Options).AddInterceptors(second).Options));

        Assert.True((await first.AppendUpdateAsync(a.Id, page, [1], Ct)).Success);

        var row = await t.Verify().NotePages.AsNoTracking().SingleAsync(p => p.Id == page);
        Assert.Equal($"{b.Id},{a.Id}", row.PendingContributors);
    }

    [Fact]
    public async Task Access_taken_away_while_typing_refuses_the_very_next_update()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var b = t.AddUser("b");
        var page = await PageAsync(t, a.Id);
        await Svc(t).AddShareAsync(a.Id, page, new AddNoteShareRequest(b.Id, null, NoteLevels.Edit), Ct);
        async Task<string?> Type() => (await Svc(t).AppendUpdateAsync(b.Id, page, [1], Ct)).Error;
        Assert.Null(await Type());

        await Svc(t).SetLockedAsync(a.Id, page, true, Ct);
        Assert.Equal("locked", await Type());
        await Svc(t).SetLockedAsync(a.Id, page, false, Ct);

        var share = (await Svc(t).GetSharesAsync(a.Id, page, Ct)).Data!.Shares.Single();
        await t.Verify().NoteShares.Where(s => s.Id == share.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Level, NoteLevels.View));
        Assert.Equal("forbidden", await Type());
        await Svc(t).RemoveShareAsync(a.Id, page, share.Id, Ct);
        Assert.Equal("not_found", await Type());

        await Svc(t).TrashAsync(a.Id, page, Ct);
        Assert.Equal("not_found", (await Svc(t).AppendUpdateAsync(a.Id, page, [1], Ct)).Error);
        Assert.Equal(1, await t.Verify().NoteUpdates.CountAsync(u => u.PageId == page));
    }

    [Fact]
    public async Task The_update_size_limit_is_still_512_KB()
    {
        using var t = new TestDb();
        var a = t.AddUser("a");
        var page = await PageAsync(t, a.Id);

        Assert.True((await Svc(t).AppendUpdateAsync(a.Id, page, new byte[512 * 1024], Ct)).Success);
        Assert.Equal("invalid_update", (await Svc(t).AppendUpdateAsync(a.Id, page, new byte[512 * 1024 + 1], Ct)).Error);
    }
}
