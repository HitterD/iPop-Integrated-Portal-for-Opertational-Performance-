-- Run AFTER all outbox consumers have stopped and BEFORE
-- the previous version starts, and BEFORE migration Down. Never on a database you have not backed up. Idempotent.
-- Why: the previous version sends any row with SentAt NULL, Attempts < 8 and NextAttemptAt <= now. A row that was in flight
-- when the new worker stopped has SendStartedAt set and Attempts < 8 until a lease ends; the old worker would send it again
-- although the server may already have it. This finalizes it as ambiguous (and out of the old worker's reach) right now.
BEGIN;
-- 1. in-flight at the moment of the stop: started, not sent, not already final
UPDATE "EmailOutbox"
   SET "FailureKind" = 'ambiguous', "LastError" = 'rollback-inflight', "Attempts" = 8, "ClaimedUntil" = NULL
 WHERE "SentAt" IS NULL AND "FailureKind" IS NULL AND "SendStartedAt" IS NOT NULL;
-- 2. The old code cannot see expiry or supersession. Do not carry queued time-limited mail across the downgrade:
--    even a link still valid now may expire before its legacy batch. Users can request a fresh link.
UPDATE "EmailOutbox" SET "FailureKind" = 'superseded', "LastError" = 'rollback-expiring-mail', "Attempts" = 8, "ClaimedUntil" = NULL
 WHERE "SentAt" IS NULL AND "FailureKind" IS NULL AND "SendStartedAt" IS NULL AND "ExpiresAt" IS NOT NULL;
-- 3. Preserve previously final rows even if their attempt counters are unexpectedly below the old limit.
UPDATE "EmailOutbox" SET "Attempts" = 8
 WHERE "SentAt" IS NULL AND "FailureKind" IS NOT NULL AND "Attempts" < 8;
-- 4. Claims with no send and no time limit are safe for the old worker. Release the leases.
UPDATE "EmailOutbox" SET "ClaimedUntil" = NULL
 WHERE "SentAt" IS NULL AND "FailureKind" IS NULL AND "SendStartedAt" IS NULL AND "ClaimedUntil" IS NOT NULL;
-- 5. Check current and future eligibility (deliberately omit NextAttemptAt). Must show 0.
SELECT 'old_worker_reachable_but_unsafe' AS check, count(*) AS rows
  FROM "EmailOutbox"
 WHERE "SentAt" IS NULL AND "Attempts" < 8 AND ("FailureKind" IS NOT NULL OR "SendStartedAt" IS NOT NULL OR "ExpiresAt" IS NOT NULL);
COMMIT;
