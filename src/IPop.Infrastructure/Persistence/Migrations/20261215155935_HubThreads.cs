using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HubThreads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Event",
                table: "HubPosts",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EventNote",
                table: "HubPosts",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Holding",
                table: "HubPosts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplyToId",
                table: "HubPosts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "HubAccessRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TopicId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    DecidedById = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubAccessRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HubAccessRequests_HubTopics_TopicId",
                        column: x => x.TopicId,
                        principalTable: "HubTopics",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HubAccessRequests_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HubAgreements",
                columns: table => new
                {
                    TopicId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubAgreements", x => new { x.TopicId, x.UserId });
                    table.ForeignKey(
                        name: "FK_HubAgreements_HubTopics_TopicId",
                        column: x => x.TopicId,
                        principalTable: "HubTopics",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HubAgreements_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HubReactions",
                columns: table => new
                {
                    PostId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Emoji = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubReactions", x => new { x.PostId, x.UserId, x.Emoji });
                    table.ForeignKey(
                        name: "FK_HubReactions_HubPosts_PostId",
                        column: x => x.PostId,
                        principalTable: "HubPosts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HubReactions_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HubResolutionChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TopicId = table.Column<Guid>(type: "uuid", nullable: false),
                    PointId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Action = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Summary = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Before = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubResolutionChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HubResolutionChanges_HubTopics_TopicId",
                        column: x => x.TopicId,
                        principalTable: "HubTopics",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HubResolutionPoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TopicId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    PicUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DueDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourcePostId = table.Column<Guid>(type: "uuid", nullable: true),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    CreatedById = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedById = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HubResolutionPoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HubResolutionPoints_HubTopics_TopicId",
                        column: x => x.TopicId,
                        principalTable: "HubTopics",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HubAccessRequests_TopicId_Decision",
                table: "HubAccessRequests",
                columns: new[] { "TopicId", "Decision" });

            migrationBuilder.CreateIndex(
                name: "IX_HubAccessRequests_UserId",
                table: "HubAccessRequests",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_HubAgreements_UserId",
                table: "HubAgreements",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_HubReactions_UserId",
                table: "HubReactions",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_HubResolutionChanges_TopicId_At",
                table: "HubResolutionChanges",
                columns: new[] { "TopicId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_HubResolutionPoints_TopicId",
                table: "HubResolutionPoints",
                column: "TopicId");

            // ── Data (BIGIS 68). Additive only: no existing row or column is changed or removed, except that
            //    legacy replies-to-replies get ReplyToId = ParentId and legacy system lines get an Event tag.
            //    Membership is untouched, so every topic stays private to the same people. ──
            migrationBuilder.Sql(HubThreadsData.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(HubThreadsData.Down);
            migrationBuilder.DropTable(
                name: "HubAccessRequests");

            migrationBuilder.DropTable(
                name: "HubAgreements");

            migrationBuilder.DropTable(
                name: "HubReactions");

            migrationBuilder.DropTable(
                name: "HubResolutionChanges");

            migrationBuilder.DropTable(
                name: "HubResolutionPoints");

            migrationBuilder.DropColumn(
                name: "Event",
                table: "HubPosts");

            migrationBuilder.DropColumn(
                name: "EventNote",
                table: "HubPosts");

            migrationBuilder.DropColumn(
                name: "Holding",
                table: "HubPosts");

            migrationBuilder.DropColumn(
                name: "ReplyToId",
                table: "HubPosts");
        }
    }

    /// The data part of HubThreads, kept apart so HubMigrationTests can read it.
    public static class HubThreadsData
    {
        public const string Up = """
            -- 1. The opening post becomes a real post (reactions, Noted, files, replies). The Need column stays.
            INSERT INTO "HubPosts" ("Id", "TopicId", "AuthorId", "ParentId", "Body", "Kind", "CreatedAt", "Holding")
            SELECT gen_random_uuid(), t."Id", t."CreatedById", NULL, t."Need", 'op', t."CreatedAt", false
            FROM "HubTopics" t
            WHERE NOT EXISTS (SELECT 1 FROM "HubPosts" p WHERE p."TopicId" = t."Id" AND p."Kind" = 'op');

            -- 2. The old written answer (SolvedSummary without its "[tasks]" suffix) becomes the first resolution point.
            INSERT INTO "HubResolutionPoints" ("Id", "TopicId", "Kind", "Text", "Position", "CreatedById", "CreatedAt", "UpdatedById", "UpdatedAt")
            SELECT gen_random_uuid(), t."Id", 'dec', left(btrim(split_part(t."SolvedSummary", E'\n[tasks]', 1)), 2000), 0,
                   COALESCE(t."SolvedById", t."CreatedById"), COALESCE(t."SolvedAt", t."UpdatedAt"),
                   COALESCE(t."SolvedById", t."CreatedById"), COALESCE(t."SolvedAt", t."UpdatedAt")
            FROM "HubTopics" t
            WHERE t."SolvedSummary" IS NOT NULL AND btrim(split_part(t."SolvedSummary", E'\n[tasks]', 1)) <> ''
              AND NOT EXISTS (SELECT 1 FROM "HubResolutionPoints" r WHERE r."TopicId" = t."Id");

            -- 3. Each "taskId|projectId" in the "[tasks]" suffix becomes an Action item linked to that task.
            INSERT INTO "HubResolutionPoints" ("Id", "TopicId", "Kind", "Text", "PicUserId", "DueDate", "TaskId", "ProjectId", "Position",
                                               "CreatedById", "CreatedAt", "UpdatedById", "UpdatedAt")
            SELECT gen_random_uuid(), x."TopicId", 'act', left(COALESCE(k."Title", 'Follow-up task in Projects'), 2000),
                   (SELECT a."UserId" FROM "ProjectTaskAssignees" a WHERE a."TaskId" = x.task_id ORDER BY a."UserId" LIMIT 1),
                   k."DueDate", x.task_id, x.project_id, x.ord, x.by_id, x.at, x.by_id, x.at
            FROM (
                SELECT t."Id" AS "TopicId", COALESCE(t."SolvedById", t."CreatedById") AS by_id, COALESCE(t."SolvedAt", t."UpdatedAt") AS at,
                       CASE WHEN s.item ~ '^[0-9a-fA-F-]{36}[|][0-9a-fA-F-]{36}$' THEN split_part(s.item, '|', 1)::uuid END AS task_id,
                       CASE WHEN s.item ~ '^[0-9a-fA-F-]{36}[|][0-9a-fA-F-]{36}$' THEN split_part(s.item, '|', 2)::uuid END AS project_id,
                       s.ord::int AS ord
                FROM "HubTopics" t
                CROSS JOIN LATERAL regexp_split_to_table(split_part(t."SolvedSummary", E'\n[tasks]', 2), ',') WITH ORDINALITY AS s(item, ord)
                WHERE position(E'\n[tasks]' in COALESCE(t."SolvedSummary", '')) > 0
            ) x
            LEFT JOIN "ProjectTasks" k ON k."Id" = x.task_id
            WHERE x.task_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM "HubResolutionPoints" r WHERE r."TopicId" = x."TopicId" AND r."TaskId" = x.task_id);

            -- 4. History: the carried-over points show who wrote them.
            INSERT INTO "HubResolutionChanges" ("Id", "TopicId", "PointId", "UserId", "At", "Action", "Summary")
            SELECT gen_random_uuid(), r."TopicId", r."Id", r."CreatedById", r."CreatedAt", 'added',
                   CASE WHEN r."Kind" = 'act' THEN 'added the follow-up task when the topic was solved'
                        ELSE 'wrote the answer when the topic was solved' END
            FROM "HubResolutionPoints" r
            WHERE NOT EXISTS (SELECT 1 FROM "HubResolutionChanges" c WHERE c."PointId" = r."Id");

            -- 5. Replies to replies: "Replying to" points at the post they hang under.
            UPDATE "HubPosts" SET "ReplyToId" = "ParentId" WHERE "ParentId" IS NOT NULL AND "ReplyToId" IS NULL;

            -- 6. Older system lines get an icon tag (their text is unchanged). BestPostId stays: it is the pinned answer.
            UPDATE "HubPosts" SET "Event" = CASE
                    WHEN "Body" LIKE '% reopened the topic.' THEN 'reopened'
                    WHEN "Body" LIKE '% marked the topic as solved.%' THEN 'solved'
                    WHEN "Body" LIKE '% removed the best answer.' THEN 'unpinned'
                    WHEN "Body" LIKE '% as the best answer.' THEN 'pinned'
                    WHEN "Body" LIKE '% added % They can read the whole topic.' THEN 'added'
                    ELSE NULL END
            WHERE "Kind" = 'system' AND "Event" IS NULL;
            """;

        /// Rolling back removes only what Up added (the opening posts; the old code shows the Need itself and would show
        /// an "op" row a second time as a reply), without leaving anything pointing at them: files on an opening post
        /// stay in the topic (unlinked, listed under Details by the old code), questions asked in it go (the old code
        /// had none there), Noted cascades. The new tables and columns are dropped by EF after this.
        public const string Down = """
            UPDATE "HubAttachments" SET "PostId" = NULL WHERE "PostId" IN (SELECT "Id" FROM "HubPosts" WHERE "Kind" = 'op');
            DELETE FROM "HubAsks" WHERE "PostId" IN (SELECT "Id" FROM "HubPosts" WHERE "Kind" = 'op');
            UPDATE "HubTopics" SET "BestPostId" = NULL WHERE "BestPostId" IN (SELECT "Id" FROM "HubPosts" WHERE "Kind" = 'op');
            DELETE FROM "HubPosts" WHERE "Kind" = 'op';
            """;
    }
}
