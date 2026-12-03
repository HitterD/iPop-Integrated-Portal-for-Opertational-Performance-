-- SMTP outbox rollback, step 2 of 3. Run AFTER the new worker (all API pods that consume the outbox) is stopped and BEFORE
-- the previous version starts, and BEFORE migration Down. Never on a database you have not backed up. Idempotent.
-- Why: the previous version sends any row with SentAt NULL, Attempts < 8 and NextAttemptAt <= now. A row that was in flight
-- when the new worker stopped has SendStartedAt set and Attempts < 8 until a lease ends; the old worker would send it again
-- although the server may already have it. This finalizes it as ambiguous (and out of the old worker's reach) right now.
BEGIN;
-- 1. in-flight at the moment of the stop: started, not sent, not already final
UPDATE "EmailOutbox"
   SET "FailureKind" = 'ambiguous', "LastError" = 'rollback-inflight', "Attempts" = 8, "ClaimedUntil" = NULL
 WHERE "SentAt" IS NULL AND "FailureKind" IS NULL AND "SendStartedAt" IS NOT NULL;
-- 2. rows claimed but not started are fine for the old worker (never handed to a server); just free the lease
UPDATE "EmailOutbox" SET "ClaimedUntil" = NULL
 WHERE "SentAt" IS NULL AND "FailureKind" IS NULL AND "SendStartedAt" IS NULL AND "ClaimedUntil" IS NOT NULL;
-- 3. report: must show 0 rows the old worker could send that are final or in flight
SELECT 'old_worker_reachable_but_final_or_inflight' AS check, count(*) AS rows
  FROM "EmailOutbox"
 WHERE "SentAt" IS NULL AND "Attempts" < 8 AND ("FailureKind" IS NOT NULL OR "SendStartedAt" IS NOT NULL);
COMMIT;
