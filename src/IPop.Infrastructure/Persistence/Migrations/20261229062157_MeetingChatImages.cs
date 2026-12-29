using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MeetingChatImages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "MeetingChatMessages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "KeepUntil",
                table: "MeetingChatMessages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MeetingChatImages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                    MeetingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    FileName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    FileSize = table.Column<long>(type: "bigint", nullable: false),
                    MimeType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StorageServer = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    StoragePath = table.Column<string>(type: "text", nullable: false),
                    ThumbnailPath = table.Column<string>(type: "text", nullable: true),
                    Width = table.Column<int>(type: "integer", nullable: false),
                    Height = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MeetingChatImages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MeetingChatImages_MeetingId",
                table: "MeetingChatImages",
                column: "MeetingId");

            migrationBuilder.CreateIndex(
                name: "IX_MeetingChatImages_MessageId_Position",
                table: "MeetingChatImages",
                columns: new[] { "MessageId", "Position" });

            // Chat of recorded meetings used to live as long as the recording (90 days) and now counts 30 days from the
            // meeting. What is there today gets 30 days from this release, so the release itself deletes nothing.
            migrationBuilder.Sql("""
                UPDATE "MeetingChatMessages" SET "KeepUntil" = now() + interval '30 days' WHERE "RecordingId" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MeetingChatImages");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "MeetingChatMessages");

            migrationBuilder.DropColumn(
                name: "KeepUntil",
                table: "MeetingChatMessages");
        }
    }
}
