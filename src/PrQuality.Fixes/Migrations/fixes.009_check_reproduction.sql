-- The solution check reproduces the problem on the old code before judging the fix.
ALTER TABLE fixes.solution_checks ADD COLUMN IF NOT EXISTS "ReproAttempts" integer NOT NULL DEFAULT 0;
