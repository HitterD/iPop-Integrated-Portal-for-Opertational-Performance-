using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// Second half of LiveSessionAndQuietDeliveryIndexes, on its own so that a repeat after a timeout never touches the new
    /// index. By now the session check has IX_AuthSessions_FamilyId_ExpiresAt. CONCURRENTLY for the same reason as there.
    public partial class DropOldSessionFamilyIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            Run(migrationBuilder, "DROP INDEX CONCURRENTLY IF EXISTS \"IX_AuthSessions_FamilyId\";");
            Run(migrationBuilder, "CREATE INDEX CONCURRENTLY \"IX_AuthSessions_FamilyId\" ON \"AuthSessions\" (\"FamilyId\");");
        }

        private static void Run(MigrationBuilder migrationBuilder, string sql) => migrationBuilder.Sql(sql, suppressTransaction: true);
    }
}
