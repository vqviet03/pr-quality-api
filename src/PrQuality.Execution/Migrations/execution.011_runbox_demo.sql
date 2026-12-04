-- Runbox opens as a scoped demo frame: the screen, steps, mocks and element of the finding's reproduction, and the side of a fix.
ALTER TABLE execution.runbox_sessions ADD COLUMN IF NOT EXISTS "DemoJson" jsonb NOT NULL DEFAULT '{}';
