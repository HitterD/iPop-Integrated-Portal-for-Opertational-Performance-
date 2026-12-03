using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IPop.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// SMTP outbox recovery, stage 1. Adds nullable bookkeeping columns to "EmailOutbox": the worker lease and in-flight
    /// marker (atomic claim, crash recovery), a final FailureKind (permanent, ambiguous, expired, superseded), ExpiresAt and
    /// SupersedeKey (password-reset links). Additive and idempotent: existing rows keep working (all NULL = "pending").
    /// Rollback: run Down (drops the index and the five columns). Rows already marked with a FailureKind lose that mark,
    /// so after a rollback an operator must review rows with SentAt NULL before the old worker is started, because the
    /// old worker would retry permanent and ambiguous mails.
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
