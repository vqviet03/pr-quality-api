-- Findings carry over from one review of a pull request to the next (same code, same Git thread) and are resolved when
-- the code is fixed, by a person in the portal or on Git. Origin tells how a finding was found (ai, clone, runtime).
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "Origin" character varying(16) NOT NULL DEFAULT 'ai';
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "ResolvedSha" character varying(64);
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "ResolvedBy" character varying(16);
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "GitInline" boolean NOT NULL DEFAULT false;
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "GitThreadState" character varying(16);
CREATE INDEX IF NOT EXISTS "IX_findings_PrId_Code" ON review.findings ("PrId", "Code");
