using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CalendarEventTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CustomTypeId",
                table: "CalendarEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CalendarEventTypes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Slug = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Icon = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Color = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CountsAsBusy = table.Column<bool>(type: "boolean", nullable: false),
                    AutoAllDay = table.Column<bool>(type: "boolean", nullable: false),
                    ShowLabelToColleagues = table.Column<bool>(type: "boolean", nullable: false),
                    SetChatOnLeave = table.Column<bool>(type: "boolean", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsBuiltIn = table.Column<bool>(type: "boolean", nullable: false),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalendarEventTypes", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "CalendarEventTypes",
                columns: new[] { "Id", "AutoAllDay", "Color", "CountsAsBusy", "CreatedAt", "Icon", "IsBuiltIn", "IsEnabled", "Name", "SetChatOnLeave", "ShowLabelToColleagues", "Slug", "SortOrder" },
                values: new object[,]
                {
                    { new Guid("6c0f5a7e-2d1b-4c8e-9a11-0000000000a1"), true, "#e8590c", true, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "palmtree", true, true, "Cuti", true, true, "cuti", 1 },
                    { new Guid("6c0f5a7e-2d1b-4c8e-9a11-0000000000a2"), false, "#e0315a", true, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "heart-pulse", true, true, "Sakit", false, false, "sakit", 2 },
                    { new Guid("6c0f5a7e-2d1b-4c8e-9a11-0000000000a3"), false, "#0c8599", true, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "briefcase", true, true, "Dinas luar", false, false, "dinas-luar", 3 },
                    { new Guid("6c0f5a7e-2d1b-4c8e-9a11-0000000000a4"), false, "#2f9e44", false, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "home", true, true, "WFH", false, false, "wfh", 4 }
                });

            migrationBuilder.CreateIndex(
                name: "IX_CalendarEvents_CustomTypeId",
                table: "CalendarEvents",
                column: "CustomTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_CalendarEventTypes_Slug",
                table: "CalendarEventTypes",
                column: "Slug",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CalendarEvents_CalendarEventTypes_CustomTypeId",
                table: "CalendarEvents",
                column: "CustomTypeId",
                principalTable: "CalendarEventTypes",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CalendarEvents_CalendarEventTypes_CustomTypeId",
                table: "CalendarEvents");

            migrationBuilder.DropTable(
                name: "CalendarEventTypes");

            migrationBuilder.DropIndex(
                name: "IX_CalendarEvents_CustomTypeId",
                table: "CalendarEvents");

            migrationBuilder.DropColumn(
                name: "CustomTypeId",
                table: "CalendarEvents");
        }
    }
}
