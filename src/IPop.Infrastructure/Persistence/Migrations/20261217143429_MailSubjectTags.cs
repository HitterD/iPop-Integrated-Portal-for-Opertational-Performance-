using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MailSubjectTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MailTags",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Color = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Description = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailTags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MailTags_Users_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "MailTags",
                columns: new[] { "Id", "Color", "CreatedAt", "Description", "IsActive", "Name", "NormalizedName", "OwnerUserId", "SortOrder", "UpdatedAt" },
                values: new object[,]
                {
                    { new Guid("5d1a0001-7a11-4c0e-9a10-6f4d00000001"), "#3a86c8", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "Performance targets and KPI reporting", true, "KPI", "KPI", null, 10, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { new Guid("5d1a0002-7a11-4c0e-9a10-6f4d00000002"), "#2e9e5b", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "Needs a signature or approval", true, "SIGN", "SIGN", null, 20, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { new Guid("5d1a0003-7a11-4c0e-9a10-6f4d00000003"), "#6f8290", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "For your information, no action", true, "INFO", "INFO", null, 30, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { new Guid("5d1a0004-7a11-4c0e-9a10-6f4d00000004"), "#e5372b", new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc), "Needs attention today", true, "URGENT", "URGENT", null, 40, new DateTime(2026, 12, 17, 0, 0, 0, 0, DateTimeKind.Utc) }
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailTags_Official_Name",
                table: "MailTags",
                column: "NormalizedName",
                unique: true,
                filter: "\"OwnerUserId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MailTags_Owner_Name",
                table: "MailTags",
                columns: new[] { "OwnerUserId", "NormalizedName" },
                unique: true,
                filter: "\"OwnerUserId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MailTags");
        }
    }
}
