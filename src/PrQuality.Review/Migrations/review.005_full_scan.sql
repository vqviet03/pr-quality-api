-- Full repository scans: progress, and the files read (content hash) so the next scan reads only what changed.
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "FilesTotal" integer NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "FilesRead" integer NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "FilesUnchanged" integer NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "VerificationDetail" text NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "Verifying" boolean NOT NULL DEFAULT false;
CREATE TABLE IF NOT EXISTS review.scan_files (
    "RepoId" uuid NOT NULL,
    "Path" text NOT NULL,
    "ContentHash" text NOT NULL,
    "ScopeKey" text NOT NULL,
    "RunId" uuid NOT NULL,
    "ScannedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_scan_files" PRIMARY KEY ("RepoId", "Path")
);
