ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "BaseSha" text NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "DiffFilesTotal" integer NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "DiffFilesLoaded" integer NULL;
