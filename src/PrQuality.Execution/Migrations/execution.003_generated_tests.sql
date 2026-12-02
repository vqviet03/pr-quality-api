-- Execution module: tests the review agent writes from a pull request's criteria run with the configured scenarios.
ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "GeneratedJson" jsonb NOT NULL DEFAULT '[]';
