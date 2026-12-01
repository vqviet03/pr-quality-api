-- Projects module: pull requests can be removed from the tracked list, and a repository has one "repo_scan" entry
-- (number 0) holding the findings of the full scan made when the project is added.
ALTER TABLE projects.pull_requests ADD COLUMN IF NOT EXISTS "Kind" character varying(512) NOT NULL DEFAULT 'pull';
ALTER TABLE projects.pull_requests ADD COLUMN IF NOT EXISTS "Tracked" boolean NOT NULL DEFAULT true;
