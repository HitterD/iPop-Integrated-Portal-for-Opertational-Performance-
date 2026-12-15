using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

/// HubThreads (BIGIS 68) is additive and keeps every old row: the opening post becomes a post, SolvedSummary becomes
/// the first resolution point, its "[tasks]" suffix becomes linked action items, BestPostId stays the pinned answer,
/// and membership (who can see a topic) is untouched.
public class HubMigrationTests(ITestOutputHelper output)
{
    private const string Previous = "20261215090000_SynologyCredentialInvalidatedAt";

    [Fact]
    public void Schema_part_only_adds_tables_columns_and_indexes()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_HubThreads")));
        var ops = migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;
        Assert.All(ops, op => Assert.True(op is AddColumnOperation or CreateTableOperation or CreateIndexOperation or SqlOperation, op.GetType().Name));
        Assert.All(ops.OfType<AddColumnOperation>(), c => Assert.True(c.IsNullable || c.DefaultValue is not null || c.ClrType == typeof(bool), c.Name));
        Assert.Equal(new[] { "HubAccessRequests", "HubAgreements", "HubReactions", "HubResolutionChanges", "HubResolutionPoints" },
            ops.OfType<CreateTableOperation>().Select(t => t.Name).Order());
        var sql = Assert.Single(ops.OfType<SqlOperation>()).Sql;
        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"HubMembers\"", sql);
    }

    /// Runs the real migration on a throwaway Postgres database. Set IPOP_TEST_PG to a server connection string
    /// (e.g. Host=127.0.0.1;Port=55468;Username=ipop;Password=…); without it this test only says it was skipped.
    [Fact]
    public async Task Data_carries_over_on_postgres()
    {
        var server = Environment.GetEnvironmentVariable("IPOP_TEST_PG");
        if (string.IsNullOrWhiteSpace(server)) { output.WriteLine("SKIPPED: IPOP_TEST_PG is not set."); return; }
        var name = "hub68_mig_" + Guid.NewGuid().ToString("N")[..8];
        var opts = new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql($"{server};Database={name}").Options;
        await using var db = new IPopDbContext(opts);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous);
            var s = await SeedLegacyAsync(db);
            await migrator.MigrateAsync();
            db.ChangeTracker.Clear();

            // Opening posts: one per topic, the Need text, by the starter.
            var ops = await db.HubPosts.Where(p => p.Kind == "op").ToListAsync();
            Assert.Equal(3, ops.Count);
            Assert.All(ops, op => Assert.Equal(s.Need[op.TopicId], op.Body));
            Assert.All(ops, op => Assert.Equal(s.Rina, op.AuthorId));
            Assert.Equal(s.PostCount + 3, await db.HubPosts.CountAsync());

            // Solved with summary + [tasks]: decision + two linked action items (one task title, one placeholder).
            var a = await db.HubResolutionPoints.Where(p => p.TopicId == s.SolvedWithTasks).OrderBy(p => p.Position).ToListAsync();
            Assert.Equal(3, a.Count);
            Assert.Equal(("dec", "Stop in June; cancel the carton order."), (a[0].Kind, a[0].Text));
            Assert.Equal(s.Dedi, a[0].CreatedById);
            Assert.Equal(("act", "Cancel PO-2611873", s.Task, s.Project, s.Dedi), (a[1].Kind, a[1].Text, a[1].TaskId!.Value, a[1].ProjectId!.Value, a[1].PicUserId!.Value));
            Assert.Equal(s.TaskDue, a[1].DueDate);
            Assert.Equal(("act", "Follow-up task in Projects", s.MissingTask), (a[2].Kind, a[2].Text, a[2].TaskId!.Value));
            // Solved with a plain summary; the open topic gets no points.
            Assert.Equal("Agreed by phone.", (await db.HubResolutionPoints.SingleAsync(p => p.TopicId == s.SolvedPlain)).Text);
            Assert.False(await db.HubResolutionPoints.AnyAsync(p => p.TopicId == s.Open));
            Assert.Equal(4, await db.HubResolutionChanges.CountAsync());

            // Nothing old changed: summaries, pinned answer, solved state, members.
            var topics = await db.HubTopics.AsNoTracking().ToDictionaryAsync(t => t.Id);
            Assert.Equal(s.Summary, topics[s.SolvedWithTasks].SolvedSummary);
            Assert.Equal(s.Best, topics[s.Open].BestPostId);
            Assert.NotNull(topics[s.SolvedPlain].SolvedAt);
            Assert.Equal(s.Members, await db.HubMembers.CountAsync());

            // Legacy kids point at their parent; legacy system lines get an icon tag.
            Assert.Equal(s.Best, (await db.HubPosts.SingleAsync(p => p.Id == s.Kid)).ReplyToId);
            Assert.Equal("added", (await db.HubPosts.SingleAsync(p => p.Id == s.AddedLine)).Event);
            Assert.Equal("reopened", (await db.HubPosts.SingleAsync(p => p.Id == s.ReopenedLine)).Event);

            // The new service reads a migrated topic: resolution with the linked task, pinned answer, still private.
            var core = new IPop.Infrastructure.Hub.HubCore(db, new HubWorld.Gateway(), new HubWorld.Realtime(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<IPop.Infrastructure.Hub.HubCore>.Instance);
            var hub = new IPop.Infrastructure.Hub.HubService(db, core, new IPop.Infrastructure.Hub.HubTopicBuilder(core));
            var solved = (await hub.GetAsync(s.Rina, s.SolvedWithTasks, false, default)).Value!;
            Assert.Equal(IPop.Application.Hub.HubStatus.Solved, solved.Status);
            Assert.Equal(["dec", "act", "act"], solved.Resolution.Points.Select(p => p.Kind));
            Assert.Equal("Task in Packaging", solved.Resolution.Points[1].TaskLabel);
            Assert.Equal("Dedi Prakoso", solved.Resolution.Points[1].Pic!.Name);
            var open = (await hub.GetAsync(s.Dedi, s.Open, false, default)).Value!;
            Assert.Equal(s.Best, open.PinnedPostId);
            Assert.True(open.Posts.Single(p => p.Id == s.Best).Pinned);
            Assert.Equal("Send it after 16:00.", open.Posts.Single(p => p.Id == s.Kid).ReplyQuote);
            Assert.Equal("not_found", (await hub.GetAsync(Guid.NewGuid(), s.Open, false, default)).Error);
            db.ChangeTracker.Clear();

            // Running the data step again changes nothing.
            await db.Database.ExecuteSqlRawAsync(HubThreadsData.Up.Replace("{", "{{").Replace("}", "}}"));   // raw SQL, not a format string
            Assert.Equal(s.PostCount + 3, await db.HubPosts.CountAsync());
            Assert.Equal(4, await db.HubResolutionPoints.CountAsync());
            output.WriteLine($"Migrated {topics.Count} legacy topics on {name}: 3 opening posts, 4 resolution points, 4 history rows.");

            // Rolling back (Down) with things hanging off an opening post: a file, a question, Noted, a reaction.
            var opA = (await db.HubPosts.SingleAsync(p => p.Kind == "op" && p.TopicId == s.SolvedWithTasks)).Id;
            var fileId = Guid.NewGuid();
            db.Attachments.Add(new Attachment { Id = fileId, FileName = "plan.pdf", ContentType = "application/pdf", Size = 1, Sha256 = "x", StoragePath = "p", UploaderId = s.Rina, Area = "hub", CreatedAt = DateTime.UtcNow });
            db.HubAttachments.Add(new HubAttachment { TopicId = s.SolvedWithTasks, AttachmentId = fileId, PostId = opA, UploaderId = s.Rina, CreatedAt = DateTime.UtcNow });
            db.HubAsks.Add(new HubAsk { Id = Guid.NewGuid(), TopicId = s.SolvedWithTasks, PostId = opA, ToUserId = s.Dedi, AskedById = s.Rina, Question = "?", CreatedAt = DateTime.UtcNow });
            db.HubNotes.Add(new HubNote { PostId = opA, UserId = s.Dedi, CreatedAt = DateTime.UtcNow });
            db.HubReactions.Add(new HubReaction { PostId = opA, UserId = s.Dedi, Emoji = "👍", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await db.GetService<IMigrator>().MigrateAsync(Previous);
            var conn = db.Database.GetDbConnection();
            async Task<long> Count(string sql) { await using var c = conn.CreateCommand(); c.CommandText = sql; return (long)(await c.ExecuteScalarAsync())!; }
            await db.Database.OpenConnectionAsync();
            Assert.Equal(0, await Count("SELECT count(*) FROM \"HubPosts\" WHERE \"Kind\" = 'op'"));
            Assert.Equal(s.PostCount, await Count("SELECT count(*) FROM \"HubPosts\""));                  // the old code sees exactly the old posts
            Assert.Equal(0, await Count("SELECT count(*) FROM \"HubAsks\" a WHERE NOT EXISTS (SELECT 1 FROM \"HubPosts\" p WHERE p.\"Id\" = a.\"PostId\")"));
            Assert.Equal(0, await Count("SELECT count(*) FROM \"HubNotes\" n WHERE NOT EXISTS (SELECT 1 FROM \"HubPosts\" p WHERE p.\"Id\" = n.\"PostId\")"));
            Assert.Equal(0, await Count("SELECT count(*) FROM \"HubAttachments\" l WHERE l.\"PostId\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"HubPosts\" p WHERE p.\"Id\" = l.\"PostId\")"));
            Assert.Equal(1, await Count($"SELECT count(*) FROM \"HubAttachments\" WHERE \"AttachmentId\" = '{fileId}' AND \"PostId\" IS NULL"));   // the file stays in the topic
            Assert.Equal(s.Members, await Count("SELECT count(*) FROM \"HubMembers\""));
            await db.Database.CloseConnectionAsync();
            // …and forward again.
            await db.GetService<IMigrator>().MigrateAsync();
            Assert.Equal(3, await db.HubPosts.CountAsync(p => p.Kind == "op"));
            output.WriteLine("Down: opening posts removed, no orphan asks/notes/file links, the file stayed in its topic; Up again re-created 3 opening posts.");
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private sealed record Seeded(Guid Rina, Guid Dedi, Guid SolvedWithTasks, Guid SolvedPlain, Guid Open, Guid Task, Guid MissingTask, Guid Project,
        DateTime TaskDue, string Summary, Guid Best, Guid Kid, Guid AddedLine, Guid ReopenedLine, int PostCount, int Members, Dictionary<Guid, string> Need);

    private static Npgsql.NpgsqlParameter Uuid(Guid? v) => new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)v ?? DBNull.Value };

    /// The database as it was before HubThreads, written with the old columns only.
    private static async Task<Seeded> SeedLegacyAsync(IPopDbContext db)
    {
        var now = DateTime.UtcNow;
        User U(string nik, string n) => new() { Id = Guid.NewGuid(), Nik = nik, Name = n, Email = $"{nik}@t.co", IsActive = true, CreatedAt = now, UpdatedAt = now };
        var rina = U("9001", "Rina Wulandari"); var dedi = U("9002", "Dedi Prakoso");
        db.Users.AddRange(rina, dedi);
        var project = new Project { Id = Guid.NewGuid(), Name = "Packaging", Status = "active", OwnerId = dedi.Id, CreatedAt = now, UpdatedAt = now };
        var group = new ProjectGroup { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "To do" };
        var due = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var task = new ProjectTask { Id = Guid.NewGuid(), ProjectId = project.Id, GroupId = group.Id, Title = "Cancel PO-2611873", Status = "todo", DueDate = due, CreatedById = dedi.Id, CreatedAt = now, UpdatedAt = now };
        db.AddRange(project, group, task, new ProjectTaskAssignee { TaskId = task.Id, UserId = dedi.Id });
        var missing = Guid.NewGuid();
        var summary = $"Stop in June; cancel the carton order.\n[tasks]{task.Id}|{project.Id},{missing}|{project.Id},garbage";
        HubTopic T(string title, string need, DateTime? solved, string? sum) => new()
        {
            Id = Guid.NewGuid(), Kind = "change", Title = title, Need = need, CreatedById = rina.Id, CreatedAt = now.AddDays(-5), UpdatedAt = now,
            LastActivityAt = now, HasReply = true, SolvedAt = solved, SolvedById = solved is null ? null : dedi.Id, SolvedSummary = sum,
        };
        var a = T("Mocca 25g stops", "How much packaging is left?", now.AddDays(-1), summary);
        var b = T("Printer quota", "Per department?", now.AddDays(-2), "Agreed by phone.");
        var c = T("VPN drops", "Router log?", null, null);
        db.HubTopics.AddRange(a, b, c);
        foreach (var t in new[] { a, b, c })
            db.HubMembers.AddRange(new HubMember { TopicId = t.Id, UserId = rina.Id, AddedAt = now }, new HubMember { TopicId = t.Id, UserId = dedi.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var best = Guid.NewGuid(); var kid = Guid.NewGuid(); var added = Guid.NewGuid(); var reopened = Guid.NewGuid();
        async Task Post(Guid id, Guid topic, Guid? author, Guid? parent, string body, string kind) =>
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"HubPosts\" (\"Id\",\"TopicId\",\"AuthorId\",\"ParentId\",\"Body\",\"Kind\",\"CreatedAt\") VALUES ({0},{1},{2},{3},{4},{5},{6})",
                id, topic, Uuid(author), Uuid(parent), body, kind, now);
        await Post(best, c.Id, dedi.Id, null, "Send it after 16:00.", "reply");
        await Post(kid, c.Id, rina.Id, best, "Thanks.", "reply");
        await Post(added, c.Id, null, null, "Rina added Dedi Prakoso. They can read the whole topic.", "system");
        await Post(reopened, b.Id, null, null, "Dedi reopened the topic.", "system");
        await db.Database.ExecuteSqlRawAsync("UPDATE \"HubTopics\" SET \"BestPostId\" = {0} WHERE \"Id\" = {1}", best, c.Id);
        return new Seeded(rina.Id, dedi.Id, a.Id, b.Id, c.Id, task.Id, missing, project.Id, due, summary, best, kid, added, reopened, 4, 6,
            new() { [a.Id] = a.Need, [b.Id] = b.Need, [c.Id] = c.Need });
    }
}
