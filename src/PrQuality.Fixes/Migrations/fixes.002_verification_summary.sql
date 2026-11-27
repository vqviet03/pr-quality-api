-- Fixes module: before/after verdict details for step 2 (regressions, improved, still failing).
ALTER TABLE fixes.drafts ADD COLUMN IF NOT EXISTS "VerificationSummaryJson" jsonb;
