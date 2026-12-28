using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ChatAttachmentVideoMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" ADD COLUMN IF NOT EXISTS "Width" integer NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" ADD COLUMN IF NOT EXISTS "Height" integer NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" ADD COLUMN IF NOT EXISTS "DurationSeconds" double precision NULL;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" DROP COLUMN IF EXISTS "DurationSeconds";""");
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" DROP COLUMN IF EXISTS "Height";""");
            migrationBuilder.Sql("""ALTER TABLE "ChatAttachments" DROP COLUMN IF EXISTS "Width";""");
        }
    }
}
