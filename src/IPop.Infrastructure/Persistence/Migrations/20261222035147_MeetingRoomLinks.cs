using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MeetingRoomLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MeetingCode",
                table: "Meetings",
                type: "character varying(9)",
                maxLength: 9,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RoomLockedAt",
                table: "Meetings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RoomLockedById",
                table: "Meetings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoomPasswordPrevious",
                table: "Meetings",
                type: "character varying(6)",
                maxLength: 6,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Meetings_MeetingCode",
                table: "Meetings",
                column: "MeetingCode",
                unique: true);

            // Every hall-room booking that is not over yet gets its Meeting ID now (a booking past its end has no link to
            // open). A passcode is filled by RoomPasswordBackfill at startup as before; that pass also fills Meeting IDs
            // for rows an older API writes during the rollout. random() is enough: the ID is not a secret, the passcode is.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                migrationBuilder.Sql(BackfillSql);
        }

        internal const string BackfillSql = """
            DO $$
            DECLARE r record; c text;
            BEGIN
              FOR r IN SELECT "Id" FROM "Meetings"
                       WHERE "MeetingCode" IS NULL AND "Status" <> 'cancelled' AND "EndAt" > now() AND "Location" LIKE 'SJA Hall%'
              LOOP
                LOOP
                  c := (100000000 + floor(random() * 900000000))::bigint::text;
                  EXIT WHEN NOT EXISTS (SELECT 1 FROM "Meetings" WHERE "MeetingCode" = c);
                END LOOP;
                UPDATE "Meetings" SET "MeetingCode" = c WHERE "Id" = r."Id";
              END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Meetings_MeetingCode",
                table: "Meetings");

            migrationBuilder.DropColumn(
                name: "MeetingCode",
                table: "Meetings");

            migrationBuilder.DropColumn(
                name: "RoomLockedAt",
                table: "Meetings");

            migrationBuilder.DropColumn(
                name: "RoomLockedById",
                table: "Meetings");

            migrationBuilder.DropColumn(
                name: "RoomPasswordPrevious",
                table: "Meetings");
        }
    }
}
