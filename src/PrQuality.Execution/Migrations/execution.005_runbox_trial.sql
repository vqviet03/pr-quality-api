ALTER TABLE execution.runbox_sessions ADD COLUMN IF NOT EXISTS "DataMode" text NOT NULL DEFAULT 'profile';
ALTER TABLE execution.runbox_sessions ALTER COLUMN "PrId" DROP NOT NULL;
