using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// The migrate Job runs while the previous API still serves everyone, and every request reads AuthSessions. A plain DROP INDEX
    /// waits behind a running pg_dump and holds up all readers meanwhile; CONCURRENTLY blocks neither reads nor writes. It cannot
    /// run in a transaction, so each step can be repeated: a failed build leaves an invalid index, which the next run drops first.
    /// The old index goes last, so the session check always has one.
    public partial class LiveSessionAndQuietDeliveryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId_ExpiresAt\";");
            Run(migrationBuilder, "CREATE INDEX CONCURRENTLY \"IX_AuthSessions_FamilyId_ExpiresAt\" ON \"AuthSessions\" (\"FamilyId\", \"ExpiresAt\") WHERE \"RevokedAt\" IS NULL;");
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_NotificationDeliveries_DeliveredAt\";");
            Run(migrationBuilder, "CREATE INDEX CONCURRENTLY \"IX_NotificationDeliveries_DeliveredAt\" ON \"NotificationDeliveries\" (\"DeliveredAt\") WHERE \"QuietReason\" IS NOT NULL AND \"DoneAt\" IS NULL;");
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId\";");
            Run(migrationBuilder, "CREATE INDEX CONCURRENTLY \"IX_AuthSessions_FamilyId\" ON \"AuthSessions\" (\"FamilyId\");");
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_NotificationDeliveries_DeliveredAt\";");
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId_ExpiresAt\";");
        }

        private static void Run(MigrationBuilder migrationBuilder, string sql) => migrationBuilder.Sql(sql, suppressTransaction: true);
    }
}
