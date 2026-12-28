using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PushSessionLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SessionFamilyId",
                table: "PushSubscriptions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TabClosedAt",
                table: "AuthSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UntilTabCloses",
                table: "AuthSessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SessionFamilyId",
                table: "PushSubscriptions");

            migrationBuilder.DropColumn(
                name: "TabClosedAt",
                table: "AuthSessions");

            migrationBuilder.DropColumn(
                name: "UntilTabCloses",
                table: "AuthSessions");
        }
    }
}
