ALTER TABLE execution.runner_settings ADD COLUMN IF NOT EXISTS "MaxRetries" integer;
ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "DecisionJson" text;
