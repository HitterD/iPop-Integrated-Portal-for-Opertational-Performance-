using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Where a note version came from ("auto" or "restore"). Additive: existing rows stay NULL = unknown and are not thinned to one
    /// per hour. The previous image keeps working on this schema (its inserts leave NULL), so an image rollback needs no Down;
    /// Down drops the marks, after which kept restores follow the ordinary clean-up.
    /// </summary>
    public partial class NoteVersionOrigin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "NoteVersions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Origin",
                table: "NoteVersions");
        }
    }
}
