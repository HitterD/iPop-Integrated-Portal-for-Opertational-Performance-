using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NotificationFocus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "TagMask",
                table: "NotificationRequests",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0);

            migrationBuilder.AddColumn<bool>(
                name: "HideContent",
                table: "NotificationPreferences",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ImportantOnly",
                table: "NotificationPreferences",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastDigestAt",
                table: "NotificationPreferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TagFilter",
                table: "NotificationPreferences",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DoneAt",
                table: "NotificationDeliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Level",
                table: "NotificationDeliveries",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Needs",
                table: "NotificationDeliveries",
                type: "character varying(12)",
                maxLength: 12,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NeedsResolvedAt",
                table: "NotificationDeliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NeedsUntil",
                table: "NotificationDeliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QuietReason",
                table: "NotificationDeliveries",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetKey",
                table: "NotificationDeliveries",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ImportantOnlyOverrides",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Auto = table.Column<bool>(type: "boolean", nullable: false),
                    SetById = table.Column<Guid>(type: "uuid", nullable: true),
                    SetAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportantOnlyOverrides", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_ImportantOnlyOverrides_Users_SetById",
                        column: x => x.SetById,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ImportantOnlyOverrides_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "NotificationSenderRules",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    SenderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Rule = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationSenderRules", x => new { x.UserId, x.SenderId });
                    table.ForeignKey(
                        name: "FK_NotificationSenderRules_Users_SenderId",
                        column: x => x.SenderId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_NotificationSenderRules_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_OpenNeeds",
                table: "NotificationDeliveries",
                columns: new[] { "UserId", "Needs" },
                filter: "\"Needs\" IS NOT NULL AND \"NeedsResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationDeliveries_UserId_TargetKey",
                table: "NotificationDeliveries",
                columns: new[] { "UserId", "TargetKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ImportantOnlyOverrides_SetById",
                table: "ImportantOnlyOverrides",
                column: "SetById");

            migrationBuilder.CreateIndex(
                name: "IX_NotificationSenderRules_SenderId",
                table: "NotificationSenderRules",
                column: "SenderId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ImportantOnlyOverrides");

            migrationBuilder.DropTable(
                name: "NotificationSenderRules");

            migrationBuilder.DropIndex(
                name: "IX_NotificationDeliveries_OpenNeeds",
                table: "NotificationDeliveries");

            migrationBuilder.DropIndex(
                name: "IX_NotificationDeliveries_UserId_TargetKey",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "TagMask",
                table: "NotificationRequests");

            migrationBuilder.DropColumn(
                name: "HideContent",
                table: "NotificationPreferences");

            migrationBuilder.DropColumn(
                name: "ImportantOnly",
                table: "NotificationPreferences");

            migrationBuilder.DropColumn(
                name: "LastDigestAt",
                table: "NotificationPreferences");

            migrationBuilder.DropColumn(
                name: "TagFilter",
                table: "NotificationPreferences");

            migrationBuilder.DropColumn(
                name: "DoneAt",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "Level",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "Needs",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "NeedsResolvedAt",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "NeedsUntil",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "QuietReason",
                table: "NotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "TargetKey",
                table: "NotificationDeliveries");
        }
    }
}
