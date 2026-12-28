using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompanyHolidaySources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExternalUid",
                table: "CompanyHolidays",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsHidden",
                table: "CompanyHolidays",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "SiteId",
                table: "CompanyHolidays",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "CompanyHolidays",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "manual");

            migrationBuilder.CreateIndex(
                name: "IX_CompanyHolidays_SiteId",
                table: "CompanyHolidays",
                column: "SiteId");

            migrationBuilder.AddForeignKey(
                name: "FK_CompanyHolidays_Sites_SiteId",
                table: "CompanyHolidays",
                column: "SiteId",
                principalTable: "Sites",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CompanyHolidays_Sites_SiteId",
                table: "CompanyHolidays");

            migrationBuilder.DropIndex(
                name: "IX_CompanyHolidays_SiteId",
                table: "CompanyHolidays");

            migrationBuilder.DropColumn(
                name: "ExternalUid",
                table: "CompanyHolidays");

            migrationBuilder.DropColumn(
                name: "IsHidden",
                table: "CompanyHolidays");

            migrationBuilder.DropColumn(
                name: "SiteId",
                table: "CompanyHolidays");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "CompanyHolidays");
        }
    }
}
