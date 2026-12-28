using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace IPop.Tests;

/// Migrations written during the 2026-11 audit (hand-made: no EF tooling on the prod host). The model, the last
/// migration's target model and the snapshot must agree, or the next "dotnet ef migrations add" would re-emit them.
public class AuditMigrationTests
{
    private static IPopDbContext Db() => new(new DbContextOptionsBuilder<IPopDbContext>()
        .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);

    [Fact]
    public void Model_has_no_changes_beyond_the_last_migration()
    {
        using var db = Db();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void PushJob_kind_ref_index_migration_adds_only_that_index()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_PushJobKindRefIndex")));
        var op = Assert.Single(migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations);
        var index = Assert.IsType<CreateIndexOperation>(op);
        Assert.Equal("PushJobs", index.Table);
        Assert.Equal(["Kind", "RefId"], index.Columns);
    }

    [Fact]
    public void Hall_room_overlap_migration_adds_the_named_exclusion_constraint()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_HallRoomNoOverlap")));
        var sql = Assert.IsType<SqlOperation>(Assert.Single(migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations)).Sql;
        Assert.Contains(IPop.Api.Endpoints.MeetingEndpoints.HallRoomNoOverlapConstraint, sql);
        Assert.Contains("EXCLUDE USING gist", sql);
        Assert.Contains("'[)'", sql);   // back-to-back bookings stay allowed
    }

    [Fact]
    public void ChatMessage_deleted_at_migration_adds_the_column_and_backfills()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_ChatMessageDeletedAt")));
        var ops = migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations;
        var col = Assert.Single(ops.OfType<AddColumnOperation>());
        Assert.Equal(("ChatMessages", "DeletedAt", true), (col.Table, col.Name, col.IsNullable));
        Assert.Single(ops.OfType<SqlOperation>());
    }

    [Fact]
    public void Search_trigram_migration_indexes_chat_content_and_mail_subject_body()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_SearchTrigramIndexes")));
        var sql = Assert.IsType<SqlOperation>(Assert.Single(migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations)).Sql;
        Assert.Contains("\"ChatMessages\" USING gin (\"Content\" gin_trgm_ops)", sql);
        Assert.Contains("lower(\"Body\") gin_trgm_ops", sql);
        Assert.Contains("lower(\"Subject\") gin_trgm_ops", sql);
    }

    [Fact]
    public void Audit_log_action_entity_index_migration_adds_only_that_index()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_AuditLogActionEntityIndex")));
        var index = Assert.IsType<CreateIndexOperation>(Assert.Single(migrations.CreateMigration(entry.Value, db.Database.ProviderName!).UpOperations));
        Assert.Equal("AuditLogs", index.Table);
        Assert.Equal(["Action", "EntityId"], index.Columns);
    }

    /// They run while the previous API serves everyone: nothing in them may lock AuthSessions, a failed run must be repeatable,
    /// and the session check must keep an index throughout.
    [Fact]
    public void Live_session_index_migrations_never_block_readers_and_can_be_repeated()
    {
        using var db = Db();
        var migrations = db.GetService<IMigrationsAssembly>();
        List<string> Sql(string name)
        {
            var migration = migrations.CreateMigration(Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith(name))).Value, db.Database.ProviderName!);
            foreach (var ops in new[] { migration.UpOperations, migration.DownOperations })
                Assert.All(ops, op =>
                {
                    var sql = Assert.IsType<SqlOperation>(op);
                    Assert.True(sql.SuppressTransaction);
                    Assert.Matches("^(CREATE INDEX CONCURRENTLY|DROP INDEX CONCURRENTLY IF EXISTS) ", sql.Sql);
                });
            return migration.UpOperations.Cast<SqlOperation>().Select(o => o.Sql).ToList();
        }
        // A repeat starts at the first step, which drops the new index. So the old one goes in a migration of its own, later:
        // repeating that one leaves the new index alone.
        const string dropOld = "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId\";";
        var add = Sql("_LiveSessionAndQuietDeliveryIndexes");
        Assert.DoesNotContain(dropOld, add);
        Assert.Equal([dropOld], Sql("_DropOldSessionFamilyIndex"));
        var order = migrations.Migrations.Keys.ToList();
        Assert.True(order.FindIndex(k => k.EndsWith("_LiveSessionAndQuietDeliveryIndexes")) < order.FindIndex(k => k.EndsWith("_DropOldSessionFamilyIndex")));
        // Written by hand, so compare with what the model says.
        var made = add.Where(s => s.StartsWith("CREATE")).ToList();
        Assert.Equal(2, made.Count);
        foreach (var (entity, column) in new[] { (typeof(AuthSession), "FamilyId"), (typeof(NotificationDelivery), "DeliveredAt") })
        {
            var index = Assert.Single(db.Model.FindEntityType(entity)!.GetIndexes().Where(i => i.Properties[0].Name == column));
            var columns = string.Join(", ", index.Properties.Select(p => $"\"{p.Name}\""));
            Assert.Contains($"CREATE INDEX CONCURRENTLY \"{index.GetDatabaseName()}\" ON \"{index.DeclaringEntityType.GetTableName()}\" ({columns}) WHERE {index.GetFilter()};", made);
        }
    }
}
