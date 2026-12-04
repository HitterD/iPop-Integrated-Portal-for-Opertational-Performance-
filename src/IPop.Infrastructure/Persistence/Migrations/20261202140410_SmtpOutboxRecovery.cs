using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// SMTP outbox recovery, stage 1. Adds nullable bookkeeping columns to "EmailOutbox": the worker lease and in-flight
    /// marker (atomic claim, crash recovery), a final FailureKind (permanent, ambiguous, expired, superseded), ExpiresAt and
    /// SupersedeKey (password-reset links). Additive and idempotent: existing rows keep working (all NULL = "pending").
    /// Rollback: Down fences in-flight, final and time-limited rows (Attempts = 8) before dropping the columns.
    /// This is only a second line of defence; it cannot stop a running consumer. For the required shutdown and
    /// finalization steps see docs/deploy/k3s/08-smtp-outbox.md.
    /// </summary>
    public partial class SmtpOutboxRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE "EmailOutbox" ADD COLUMN IF NOT EXISTS "ClaimedUntil" timestamp with time zone NULL;
                ALTER TABLE "EmailOutbox" ADD COLUMN IF NOT EXISTS "ExpiresAt" timestamp with time zone NULL;
                ALTER TABLE "EmailOutbox" ADD COLUMN IF NOT EXISTS "FailureKind" character varying(20) NULL;
                ALTER TABLE "EmailOutbox" ADD COLUMN IF NOT EXISTS "SendStartedAt" timestamp with time zone NULL;
                ALTER TABLE "EmailOutbox" ADD COLUMN IF NOT EXISTS "SupersedeKey" character varying(80) NULL;
                CREATE INDEX IF NOT EXISTS "IX_EmailOutbox_SupersedeKey" ON "EmailOutbox" ("SupersedeKey");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "EmailOutbox"
                   SET "LastError" = CASE
                           WHEN "FailureKind" IS NOT NULL THEN "LastError"
                           WHEN "SendStartedAt" IS NOT NULL THEN 'rollback-inflight'
                           ELSE 'rollback-expiring-mail' END,
                       "Attempts" = 8
                 WHERE "SentAt" IS NULL AND "Attempts" < 8
                   AND ("FailureKind" IS NOT NULL OR "SendStartedAt" IS NOT NULL OR "ExpiresAt" IS NOT NULL);
                DROP INDEX IF EXISTS "IX_EmailOutbox_SupersedeKey";
                ALTER TABLE "EmailOutbox" DROP COLUMN IF EXISTS "ClaimedUntil";
                ALTER TABLE "EmailOutbox" DROP COLUMN IF EXISTS "ExpiresAt";
                ALTER TABLE "EmailOutbox" DROP COLUMN IF EXISTS "FailureKind";
                ALTER TABLE "EmailOutbox" DROP COLUMN IF EXISTS "SendStartedAt";
                ALTER TABLE "EmailOutbox" DROP COLUMN IF EXISTS "SupersedeKey";
                """);
        }
    }
}
