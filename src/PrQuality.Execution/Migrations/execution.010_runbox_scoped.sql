-- Runbox now opens only for a reproduced UI finding or one of its solutions. Earlier sessions (whole project, branch,
-- whole PR) are removed with their events and changes; the janitor deletes their stored files.
ALTER TABLE execution.runbox_sessions ADD COLUMN IF NOT EXISTS "FindingId" uuid;
ALTER TABLE execution.runbox_sessions ADD COLUMN IF NOT EXISTS "FindingCode" text;
DELETE FROM execution.runbox_events;
DELETE FROM execution.runbox_changes;
DELETE FROM execution.runbox_sessions;
