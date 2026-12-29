using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KeptEditDownloaded : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_KeptEdits_DocKey",
                table: "KeptEdits");

            migrationBuilder.AddColumn<DateTime>(
                name: "DownloadedAt",
                table: "KeptEditAuthor",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_KeptEdits_DocKey",
                table: "KeptEdits",
                column: "DocKey",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The old index allows one row per document, open or not.
            migrationBuilder.Sql("""DELETE FROM "KeptEdits" WHERE "ClosedAt" IS NOT NULL;""");

            migrationBuilder.DropIndex(
                name: "IX_KeptEdits_DocKey",
                table: "KeptEdits");

            migrationBuilder.DropColumn(
                name: "DownloadedAt",
                table: "KeptEditAuthor");

            migrationBuilder.CreateIndex(
                name: "IX_KeptEdits_DocKey",
                table: "KeptEdits",
                column: "DocKey",
                unique: true);
        }
    }
}
