-- BIGIS #55, one-time SPJ credential reset (approved by the owner, 2026-12-15).
--
-- SPJ's DSM Auto Block blocked the iPop node IP (192.168.2.113, 11/12/2026 15:44 WIB). Old iPop read
-- the "IP blocked" answer (code 407) as a wrong password and marked valid SPJ credentials invalid.
--
-- RUN ONLY AFTER ICT has put every iPop node IP on the SPJ DSM Allow List. Otherwise the reset logins
-- fail again and feed Auto Block. Never run it on startup or as a migration.
--
-- It touches site 'spj' only and is idempotent: a second run changes 0 rows.
-- The same action is available to admins as POST /api/admin/files/reset-spj-credentials
-- with body {"confirm":"spj-allow-list-confirmed"} (audited).

BEGIN;

SELECT count(*) AS spj_invalid_before
FROM "SynologyCredentials"
WHERE "Server" = 'spj' AND "IsInvalid" = true;

UPDATE "SynologyCredentials"
SET "IsInvalid" = false,
    "InvalidatedAt" = NULL
WHERE "Server" = 'spj' AND "IsInvalid" = true;

COMMIT;
