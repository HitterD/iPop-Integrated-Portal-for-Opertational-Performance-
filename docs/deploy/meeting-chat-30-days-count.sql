-- Read only. Run BEFORE releasing the MeetingChatImages migration (it uses only columns that exist today).
-- Chat of recorded meetings used to live as long as its recording. The new rule is 30 days after the meeting's end.
-- "older_than_30_days" = lines the new rule would remove at once. The migration keeps every line that has a recording
-- until 30 days after the release, so none of them goes on release day. All other chat already goes an hour after
-- the meeting today, and is kept longer from now on.
BEGIN READ ONLY;
SELECT count(*)                                                        AS chat_lines,
       count(*) FILTER (WHERE c."RecordingId" IS NOT NULL)             AS with_recording,
       count(*) FILTER (WHERE due)                                     AS older_than_30_days,
       count(DISTINCT c."MeetingId") FILTER (WHERE due)                AS meetings_older_than_30_days,
       count(DISTINCT c."RecordingId") FILTER (WHERE due)              AS recordings_older_than_30_days,
       min(c."SentAt") FILTER (WHERE due)                              AS oldest,
       count(*) FILTER (WHERE due AND c."Kind" = 'text')               AS older_written_by_people
FROM (SELECT m.*, m."SentAt" < now() - interval '30 days'
             AND NOT EXISTS (SELECT 1 FROM "Meetings" x WHERE x."Id" = m."MeetingId" AND x."EndAt" >= now() - interval '30 days') AS due
      FROM "MeetingChatMessages" m) c;
ROLLBACK;
