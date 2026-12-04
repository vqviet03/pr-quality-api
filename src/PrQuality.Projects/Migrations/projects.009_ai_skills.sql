-- Project skills for AI agents: whoever could configure the repository can manage its agents' skills.
UPDATE projects.repo_roles SET "ActionsJson" = "ActionsJson"::jsonb || '["ai_skills"]'::jsonb
WHERE "ActionsJson"::jsonb ? 'configure' AND NOT "ActionsJson"::jsonb ? 'ai_skills';

UPDATE projects.project_role_templates SET "ActionsJson" = "ActionsJson"::jsonb || '["ai_skills"]'::jsonb
WHERE "Builtin" IN ('admin', 'custom') AND NOT "ActionsJson"::jsonb ? 'ai_skills';
