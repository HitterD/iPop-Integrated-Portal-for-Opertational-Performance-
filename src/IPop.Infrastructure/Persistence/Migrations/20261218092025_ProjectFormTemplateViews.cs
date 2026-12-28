using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProjectFormTemplateViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FormJson",
                table: "ProjectTemplates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ViewsJson",
                table: "ProjectTemplates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InitialStatusOptionId",
                table: "ProjectForms",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FormJson",
                table: "ProjectTemplates");

            migrationBuilder.DropColumn(
                name: "ViewsJson",
                table: "ProjectTemplates");

            migrationBuilder.DropColumn(
                name: "InitialStatusOptionId",
                table: "ProjectForms");
        }
    }
}
