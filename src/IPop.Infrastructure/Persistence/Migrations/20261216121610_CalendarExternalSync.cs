using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CalendarExternalSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Source",
                table: "CalendarEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "ExternalId",
                table: "CalendarEvents",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ExternalAccountId",
                table: "CalendarEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalCalendarName",
                table: "CalendarEvents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CalendarIcsFeeds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IncludeDetails = table.Column<bool>(type: "boolean", nullable: false),
                    LastFetchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalendarIcsFeeds", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CalendarIcsFeeds_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ExternalCalendarAccounts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AccountEmail = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    ProtectedSecret = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    CalendarsJson = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: false),
                    DefaultPrivate = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    IsInvalid = table.Column<bool>(type: "boolean", nullable: false),
                    LastError = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    InvalidatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalCalendarAccounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExternalCalendarAccounts_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CalendarEvents_ExternalAccountId",
                table: "CalendarEvents",
                column: "ExternalAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CalendarIcsFeeds_TokenHash",
                table: "CalendarIcsFeeds",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CalendarIcsFeeds_UserId",
                table: "CalendarIcsFeeds",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ExternalCalendarAccounts_UserId",
                table: "ExternalCalendarAccounts",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_ExternalCalendarAccounts_UserId_Provider_AccountEmail",
                table: "ExternalCalendarAccounts",
                columns: new[] { "UserId", "Provider", "AccountEmail" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CalendarEvents_ExternalCalendarAccounts_ExternalAccountId",
                table: "CalendarEvents",
                column: "ExternalAccountId",
                principalTable: "ExternalCalendarAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CalendarEvents_ExternalCalendarAccounts_ExternalAccountId",
                table: "CalendarEvents");

            migrationBuilder.DropTable(
                name: "CalendarIcsFeeds");

            migrationBuilder.DropTable(
                name: "ExternalCalendarAccounts");

            migrationBuilder.DropIndex(
                name: "IX_CalendarEvents_ExternalAccountId",
                table: "CalendarEvents");

            migrationBuilder.DropColumn(
                name: "ExternalAccountId",
                table: "CalendarEvents");

            migrationBuilder.DropColumn(
                name: "ExternalCalendarName",
                table: "CalendarEvents");

            migrationBuilder.AlterColumn<string>(
                name: "Source",
                table: "CalendarEvents",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "ExternalId",
                table: "CalendarEvents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(512)",
                oldMaxLength: 512,
                oldNullable: true);
        }
    }
}
