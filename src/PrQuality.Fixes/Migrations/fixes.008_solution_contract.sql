-- Fix proposals follow a contract: the AI's decision, the cause, the steps of the change and how to test it.
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "Decision" text NULL;
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "Cause" text NULL;
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "StepsJson" text NOT NULL DEFAULT '[]';
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "TestingJson" text NOT NULL DEFAULT '[]';
