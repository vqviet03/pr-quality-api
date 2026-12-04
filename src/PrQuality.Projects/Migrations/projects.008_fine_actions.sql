-- Finer repository actions: what "runbox" allowed (finding statuses, solution checks, test runs) and what "configure" allowed
-- (Runbox environment) become their own actions; existing roles keep everything they could do.
UPDATE projects.repo_roles SET "ActionsJson" = (
    SELECT jsonb_agg(DISTINCT a) FROM (
        SELECT jsonb_array_elements_text("ActionsJson"::jsonb) AS a
        UNION SELECT x FROM unnest(ARRAY['findings', 'run_tests', 'check']) AS x WHERE "ActionsJson"::jsonb ? 'runbox'
        UNION SELECT 'runbox_env' WHERE "ActionsJson"::jsonb ? 'configure'
    ) t)
WHERE "ActionsJson"::jsonb ? 'runbox' OR "ActionsJson"::jsonb ? 'configure';

CREATE TABLE IF NOT EXISTS projects.project_role_templates (
    "OrgId" uuid NOT NULL,
    "Builtin" varchar(32) NOT NULL,
    "ActionsJson" jsonb NOT NULL DEFAULT '[]',
    "LockedJson" jsonb NOT NULL DEFAULT '[]',
    "UpdatedAt" timestamptz NOT NULL,
    PRIMARY KEY ("OrgId", "Builtin")
);
