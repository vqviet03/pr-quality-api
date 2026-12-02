-- Projects module: what a full repository scan covers (branch, folders, focus, depth), saved as the repository's default.
ALTER TABLE projects.repositories ADD COLUMN IF NOT EXISTS "ScanOptionsJson" jsonb NOT NULL DEFAULT '{}';
