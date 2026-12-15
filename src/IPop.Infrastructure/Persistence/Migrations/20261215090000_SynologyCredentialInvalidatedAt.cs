using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// BIGIS #55: records when a stored NAS credential was marked invalid, so a repair can target the rows
    /// invalidated in a known window. Schema only, no data change; IF NOT EXISTS keeps it safe to re-run.
    /// </summary>
    public partial class SynologyCredentialInvalidatedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "SynologyCredentials" ADD COLUMN IF NOT EXISTS "InvalidatedAt" timestamp with time zone NULL;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "SynologyCredentials" DROP COLUMN IF EXISTS "InvalidatedAt";""");
        }
    }
}
