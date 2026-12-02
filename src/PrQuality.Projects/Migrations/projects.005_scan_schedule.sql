-- Projects module: full repository scans can run on a schedule set by the repository's admins (manual by default).
ALTER TABLE projects.repositories ADD COLUMN IF NOT EXISTS "ScanSchedule" character varying(512) NOT NULL DEFAULT 'manual';
ALTER TABLE projects.repositories ADD COLUMN IF NOT EXISTS "ScanHour" integer NOT NULL DEFAULT 2;
ALTER TABLE projects.repositories ADD COLUMN IF NOT EXISTS "ScanWeekday" integer NOT NULL DEFAULT 1;
ALTER TABLE projects.repositories ADD COLUMN IF NOT EXISTS "ScanTimeZone" character varying(512) NOT NULL DEFAULT 'Asia/Ho_Chi_Minh';
