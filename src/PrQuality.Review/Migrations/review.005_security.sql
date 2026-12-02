-- Security review: per finding its CWE, source-to-sink trace, attack and fix; per run what the security pass covered.
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "SecurityJson" text NULL;
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "SecurityJson" text NULL;
