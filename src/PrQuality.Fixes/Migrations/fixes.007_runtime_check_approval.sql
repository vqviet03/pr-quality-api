ALTER TABLE fixes.solution_checks ADD COLUMN IF NOT EXISTS "HasRuntimeEvidence" boolean NOT NULL DEFAULT false;
ALTER TABLE fixes.publish_approvals ADD COLUMN IF NOT EXISTS "CheckId" uuid;
