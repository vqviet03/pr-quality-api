-- Dev Git server: replies to inline comments and resolved review threads, like GitHub.
ALTER TABLE fakegit.comments ADD COLUMN IF NOT EXISTS "Resolved" boolean NOT NULL DEFAULT false;
ALTER TABLE fakegit.comments ADD COLUMN IF NOT EXISTS "ReplyTo" bigint;
