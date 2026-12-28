using IPop.Application.Notes;
using IPop.Core.Entities;
using IPop.Infrastructure.Notes;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;
using Xunit.Abstractions;
using Stamp = IPop.Infrastructure.Notes.NoteService.VersionStamp;

namespace IPop.Tests;

/// A14: automatic versions are one per 10 minutes for 24 hours, one per hour up to 7 days, then daily and weekly as before.
/// Named versions and those around a restore stay, and versions from before the Origin column only follow the old rules.
public class NoteVersionThinningTests(ITestOutputHelper output)
{
    private const string Previous = "20261228075209_SmtpOutboxRecovery";
    private const string Auto = NoteVersionOrigins.Auto, Restore = NoteVersionOrigins.Restore;
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    private static NoteService Svc(TestDb t) => new(t.Verify());
    private static Stamp At(DateTime at, string? origin = Auto, bool named = false) => new(Guid.NewGuid(), at, named, origin);
    private static HashSet<Guid> Stale(IEnumerable<Stamp> all, DateTime? now = null) => NoteService.StaleVersions(all.ToList(), now ?? Now).ToHashSet();

    private static async Task<Guid> PageAsync(TestDb t, Guid owner) =>
        (await Svc(t).CreateAsync(owner, new CreateNoteRequest(null, "Page", null, null, null, null), Ct)).Data!.Id;

    private static async Task SaveAsync(TestDb t, Guid user, Guid page, byte[] state, DateTime at, bool? restore = false, bool edit = true)
    {
        if (edit) Assert.True((await Svc(t).AppendUpdateAsync(user, page, [1], Ct)).Success);
        var v = await t.Verify().NotePages.Where(p => p.Id == page).Select(p => p.StateVersion).SingleAsync();
        var r = await Svc(t).SnapshotAsync(user, page, new NoteSnapshotRequest(Convert.ToBase64String(state), v, [], "x", 0, 0, Restore: restore), Ct, at);
        Assert.True(r.Success, r.Error);
    }

    [Fact]
    public void The_last_24_hours_stay_dense_and_older_hours_keep_their_newest()
    {
        var edge = At(Now.AddHours(-24));                       // exactly 24 h: still dense
        var past = At(Now.AddHours(-24).AddTicks(-1));          // just past it: the newest of 11:00-12:00
        var sameHour = At(Now.AddHours(-24).AddMinutes(-10));
        var recent = Enumerable.Range(0, 6).Select(i => At(Now.AddMinutes(-10 * i))).ToList();
        Assert.Equal([sameHour.Id], Stale([edge, past, sameHour, .. recent]));
    }

    [Fact]
    public void The_hourly_step_ends_at_7_days_where_the_daily_one_begins()
    {
        var day = Now.AddDays(-7);
        var edge = At(day);                                     // exactly 7 days: hourly
        var a = At(day.AddMinutes(-10)); var b = At(day.AddMinutes(-20)); var c = At(day.AddHours(-3));   // past it: one for the day
        Assert.Equal(new[] { b.Id, c.Id }.ToHashSet(), Stale([edge, a, b, c]));
    }

    [Fact]
    public void Named_and_restored_versions_stay_at_any_age_and_do_not_use_up_the_hour()
    {
        foreach (var age in new[] { 2, 6, 30, 200 })
        {
            var h = Now.AddDays(-age);
            var named = At(h.AddMinutes(50), named: true); var restored = At(h.AddMinutes(40), Restore);
            var newest = At(h.AddMinutes(30)); var older = At(h.AddMinutes(20));
            Assert.Equal([older.Id], Stale([named, restored, newest, older]));
        }
    }

    [Fact]
    public void The_newest_version_of_a_page_is_never_dropped()
    {
        foreach (var age in new[] { 0, 1, 6, 8, 91, 400 })
        {
            var same = Now.AddDays(-age);
            var all = Enumerable.Range(0, 4).Select(i => At(same.AddMinutes(-i))).Append(At(same)).ToList();   // two share the newest time
            var newest = all.OrderByDescending(v => v.CreatedAt).ThenByDescending(v => v.Id).First();
            Assert.DoesNotContain(newest.Id, Stale(all));
            Assert.Equal(Stale(all), Stale(Enumerable.Reverse(all)));   // whatever order the rows are read in
        }
    }

    /// The rule as it was on main before A14.
    private static IEnumerable<Guid> StaleBefore(IReadOnlyCollection<Stamp> versions, DateTime now)
    {
        var keep = new HashSet<Guid>(); var buckets = new HashSet<string>();
        foreach (var v in versions.OrderByDescending(v => v.CreatedAt))
        {
            var age = now - v.CreatedAt;
            if (v.Named || age <= TimeSpan.FromDays(7)) { keep.Add(v.Id); continue; }
            var d = v.CreatedAt.Date;
            if (buckets.Add(age <= TimeSpan.FromDays(90) ? "d" + d.ToString("yyyyMMdd")
                : "w" + System.Globalization.ISOWeek.GetYear(d) + "-" + System.Globalization.ISOWeek.GetWeekOfYear(d))) keep.Add(v.Id);
        }
        return versions.Where(v => !keep.Contains(v.Id)).Select(v => v.Id);
    }

    [Fact]
    public void Versions_from_before_the_deploy_lose_nothing_more_than_under_the_old_rule()
    {
        var rnd = new Random(14);
        for (var round = 0; round < 200; round++)
        {
            var all = Enumerable.Range(0, 150).Select(_ => At(Now.AddMinutes(-rnd.Next(0, 200 * 24 * 60)).AddTicks(rnd.Next()), null, rnd.Next(10) == 0))
                .Concat(Enumerable.Range(0, 150).Select(_ => At(Now.AddMinutes(-rnd.Next(0, 9 * 24 * 60)).AddTicks(rnd.Next()), null))).ToList();
            Assert.Equal(StaleBefore(all, Now).ToHashSet(), Stale(all));
        }
    }

    [Fact]
    public void Two_editors_cleaning_up_from_different_lists_leave_the_newest_of_every_hour()
    {
        var hour = Now.AddDays(-3);
        var all = Enumerable.Range(0, 6).Select(i => At(hour.AddMinutes(i * 10))).ToList();
        for (var cut = 1; cut < all.Count; cut++)
        {
            var gone = Stale(all.Take(cut)).Union(Stale(all, Now.AddMinutes(3))).ToHashSet();
            Assert.Equal([all[^1].Id], all.Where(v => !gone.Contains(v.Id)).Select(v => v.Id));
        }
    }

    [Fact]
    public async Task A_restore_keeps_the_page_before_and_after_it_even_within_ten_minutes()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var page = await PageAsync(t, a.Id);
        var at = Now.AddDays(-3);
        await SaveAsync(t, a.Id, page, [1], at);
        await SaveAsync(t, a.Id, page, [2], at.AddMinutes(1));                                      // too soon for a version of its own
        await SaveAsync(t, a.Id, page, [2], at.AddMinutes(2), restore: true, edit: false);          // before: nothing new typed
        await SaveAsync(t, a.Id, page, [3], at.AddMinutes(3), restore: true);                       // after
        await SaveAsync(t, a.Id, page, [3], at.AddMinutes(4), restore: true, edit: false);          // next restore starts from the same page: no copy
        var rows = await t.Verify().NoteVersions.OrderBy(v => v.CreatedAt).Select(v => new { v.State, v.Origin, v.Contributors }).ToListAsync();
        Assert.Equal([(1, Auto), (2, Restore), (3, Restore)], rows.Select(r => ((int)r.State[0], r.Origin!)));
        Assert.All(rows, r => Assert.Equal(a.Id.ToString(), r.Contributors));

        await SaveAsync(t, a.Id, page, [4], at.AddMinutes(30));
        await SaveAsync(t, a.Id, page, [5], Now.AddDays(300));
        Assert.Equal([2, 3, 4, 5], await StatesAsync(t, page));
    }

    [Fact]
    public async Task An_ordinary_version_that_already_is_the_page_is_marked_instead_of_copied()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var page = await PageAsync(t, a.Id);
        await SaveAsync(t, a.Id, page, [1], Now);
        await SaveAsync(t, a.Id, page, [1], Now.AddMinutes(1), restore: true, edit: false);
        Assert.Equal(Restore, (await t.Verify().NoteVersions.SingleAsync()).Origin);
    }

    [Fact]
    public async Task An_older_editor_leaves_the_origin_unknown_and_a_removed_name_makes_a_version_automatic()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var page = await PageAsync(t, a.Id);
        await SaveAsync(t, a.Id, page, [1], Now, restore: null);
        Assert.Null((await t.Verify().NoteVersions.SingleAsync()).Origin);
        var v = (await Svc(t).SaveNamedVersionAsync(a.Id, page, "Keep", Ct)).Data!;
        Assert.True((await Svc(t).NameVersionAsync(a.Id, page, v.Id, "", Ct)).Success);
        var row = await t.Verify().NoteVersions.SingleAsync(x => x.Id == v.Id);
        Assert.Equal((null, Auto), (row.Name, row.Origin));
    }

    [Fact]
    public async Task A_page_edited_all_week_shrinks_and_its_files_stay()
    {
        using var t = new TestDb();
        var a = t.AddUser("a"); var page = await PageAsync(t, a.Id); var other = await PageAsync(t, a.Id);
        var file = Guid.NewGuid();
        t.Db.Attachments.Add(new Attachment { Id = file, UploaderId = a.Id, Sha256 = "", Area = "notes", FileName = "a.png", ContentType = "image/png", Size = 1, StoragePath = "x/a.png", CreatedAt = Now });
        t.Db.NoteAttachments.Add(new NoteAttachment { AttachmentId = file, PageId = page });
        await t.Db.SaveChangesAsync();
        await t.Verify().NotePages.Where(p => p.Id == page).ExecuteUpdateAsync(s => s.SetProperty(p => p.ThumbnailId, file).SetProperty(p => p.CoverImageId, file));

        // 8 hours a day for the 6 days before today, every 10 minutes, 20 KB each. Every one of them refers to the file.
        const int size = 20_000;
        var state = new byte[size];
        System.Text.Encoding.ASCII.GetBytes(file.ToString("D")).CopyTo(state, 0);
        foreach (var target in new[] { page, other })
            for (var d = 6; d >= 1; d--)
                for (var i = 0; i < 48; i++)
                    t.Db.NoteVersions.Add(new NoteVersion { Id = Guid.NewGuid(), PageId = target, State = state, Title = "Page", CreatedAt = Now.Date.AddDays(-d).AddHours(1).AddMinutes(i * 10), Origin = Auto });
        await t.Db.SaveChangesAsync();
        var (rows0, bytes0) = await SizeAsync(t, page);

        await SaveAsync(t, a.Id, page, state, Now);
        var (rows1, bytes1) = await SizeAsync(t, page);
        output.WriteLine($"before {rows0} rows / {bytes0 / 1024} KB, after {rows1} rows / {bytes1 / 1024} KB");
        Assert.Equal(288, rows0);
        Assert.Equal(6 * 8 + 1, rows1);                        // one per worked hour, plus the new one
        Assert.Equal(rows1 * (long)size, bytes1);
        Assert.Equal(288, (await SizeAsync(t, other)).Rows);   // cleaned per page, when that page is edited

        var db = t.Verify();
        Assert.Null((await db.Attachments.SingleAsync(x => x.Id == file)).DeletedAt);
        Assert.True(await db.NoteAttachments.AnyAsync(x => x.PageId == page && x.AttachmentId == file));
        var p = await db.NotePages.SingleAsync(x => x.Id == page);
        Assert.Equal((file, file), (p.ThumbnailId!.Value, p.CoverImageId!.Value));
        Assert.True(await new NotesAttachmentPolicy(t.Verify(), Svc(t)).CanReadAsync(file, a.Id, Ct));
    }

    [Fact]
    public void The_migration_only_adds_one_nullable_column_after_the_live_one()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations, x => x.Key.EndsWith("_NoteVersionOrigin"));
        Assert.True(string.CompareOrdinal(entry.Key, Previous) > 0);
        var column = Assert.IsType<AddColumnOperation>(Assert.Single(migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations));
        Assert.True(column is { Table: "NoteVersions", Name: "Origin", IsNullable: true, DefaultValue: null, DefaultValueSql: null });
    }

    /// Real migration on a throwaway Postgres (IPOP_TEST_PG; without it this test only says it was skipped): the rows are the same
    /// before and after, the first save afterwards deletes nothing extra, and the previous image can keep writing.
    [Fact]
    public async Task Deploying_deletes_nothing_on_postgres()
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) { output.WriteLine("SKIPPED: IPOP_TEST_PG is not set."); return; }
        var opts = new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql($"{server};Database=a14_mig_{Guid.NewGuid().ToString("N")[..8]};Pooling=false").Options;
        await using var db = new IPopDbContext(opts);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous);
            var user = new User { Id = Guid.NewGuid(), Nik = "a", Name = "A", Email = "a@t.co", IsActive = true, CreatedAt = Now, UpdatedAt = Now };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var page = (await new NoteService(new IPopDbContext(opts)).CreateAsync(user.Id, new CreateNoteRequest(null, "P", null, null, null, null), Ct)).Data!.Id;
            // What prod can hold today: 6 dense days, every 9th named, one row per older day.
            const string insert = """
                INSERT INTO "NoteVersions" ("Id","PageId","State","Title","CreatedAt","Name")
                SELECT gen_random_uuid(), {0}, decode(repeat(md5(d || '-' || i), 200), 'hex'), 'P',
                       {1}::timestamptz - d * interval '1 day' - i * interval '10 minutes', CASE WHEN i % 9 = 4 THEN 'n' || i END
                """;
            await db.Database.ExecuteSqlRawAsync(insert + " FROM generate_series(0, 6) d, generate_series(0, 47) i", page, Now.AddHours(-1));
            await db.Database.ExecuteSqlRawAsync(insert + " FROM generate_series(10, 60) d, generate_series(0, 0) i", page, Now);
            var before = await FingerprintAsync(db);

            await migrator.MigrateAsync();
            var after = await FingerprintAsync(db);
            output.WriteLine($"before migration: {before}\nafter migration:  {after}");
            Assert.Equal(before, after);
            Assert.Equal(0, await db.NoteVersions.CountAsync(v => v.Origin != null));

            await new NoteService(new IPopDbContext(opts)).AppendUpdateAsync(user.Id, page, [1], Ct);
            var saved = await new NoteService(new IPopDbContext(opts)).SnapshotAsync(user.Id, page, new NoteSnapshotRequest("AQ==", 0, [], "x", 0, 0, Restore: false), Ct, Now);
            Assert.True(saved.Success, saved.Error);
            await db.NoteVersions.Where(v => v.Origin == Auto).ExecuteDeleteAsync();   // set the new version aside, then compare the old rows
            var edited = await FingerprintAsync(db);
            output.WriteLine($"after first save: {edited}");
            Assert.Equal(before, edited);

            // The previous image does not know the column: its insert leaves it empty.
            await db.Database.ExecuteSqlRawAsync(insert + " FROM generate_series(0, 0) d, generate_series(0, 0) i", page, Now);
            Assert.Equal(before.Rows + 1, await db.NoteVersions.CountAsync(v => v.Origin == null));
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private sealed record Print(long Rows, long Bytes, string Hash);

    private static async Task<Print> FingerprintAsync(IPopDbContext db) => await db.Database.SqlQueryRaw<Print>("""
        SELECT count(*) AS "Rows", sum(length("State"))::bigint AS "Bytes",
               md5(string_agg(concat_ws('|', "Id", "PageId", md5("State"), "Title", "Contributors", "CreatedAt", "Name", "NamedById"), ',' ORDER BY "Id")) AS "Hash"
        FROM "NoteVersions"
        """).SingleAsync();

    private static async Task<(int Rows, long Bytes)> SizeAsync(TestDb t, Guid page)
    {
        var sizes = await t.Verify().NoteVersions.Where(v => v.PageId == page).Select(v => v.State.Length).ToListAsync();
        return (sizes.Count, sizes.Sum(x => (long)x));
    }

    private static async Task<List<int>> StatesAsync(TestDb t, Guid page) =>
        (await t.Verify().NoteVersions.Where(v => v.PageId == page).OrderBy(v => v.CreatedAt).Select(v => v.State).ToListAsync()).Select(s => (int)s[0]).ToList();
}
