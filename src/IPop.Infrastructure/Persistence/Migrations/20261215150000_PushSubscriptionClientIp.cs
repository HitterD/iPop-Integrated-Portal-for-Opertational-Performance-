using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BIGIS 71: Web Push remembers the address each browser registered from, so a Windows browser is only paused when
    /// the iPop Notifier runs on the same PC (not on any of the user's other Windows PCs). Schema only, no data
    /// change; old rows stay NULL (= unknown, which keeps the earlier "pause every Windows browser" behaviour).
    /// </summary>
    public partial class PushSubscriptionClientIp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "PushSubscriptions" ADD COLUMN IF NOT EXISTS "ClientIp" character varying(64) NULL;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "PushSubscriptions" DROP COLUMN IF EXISTS "ClientIp";""");
        }
    }
}
