-- Roles the organization's managers make (built-in roles stay in code).
CREATE TABLE IF NOT EXISTS access.org_roles (
    "OrgId" uuid NOT NULL,
    "Key" varchar(512) NOT NULL,
    "Name" varchar(512) NOT NULL,
    "Description" varchar(512) NULL,
    "CreatedAt" timestamptz NOT NULL,
    PRIMARY KEY ("OrgId", "Key")
);

-- Fine-grained permissions: every role keeps what it could do, split into the new permissions of each function.
INSERT INTO access.role_permissions ("OrgId", "Role", "Permission")
SELECT rp."OrgId", rp."Role", m.new
FROM access.role_permissions rp
JOIN (VALUES
    ('members.manage', 'members.view'), ('members.manage', 'members.invite'), ('members.manage', 'members.remove'),
    ('members.manage', 'roles.assign'), ('members.manage', 'org.settings.edit'),
    ('roles.manage', 'roles.view'), ('roles.manage', 'roles.create'), ('roles.manage', 'roles.edit'), ('roles.manage', 'roles.delete'),
    ('git.servers', 'git_servers.view'), ('git.servers', 'git_servers.create'), ('git.servers', 'git_servers.edit'),
    ('providers.manage', 'ai.providers.view'), ('providers.manage', 'ai.providers.edit'), ('providers.manage', 'ai.settings.edit'), ('providers.manage', 'ai.quotas.edit'),
    ('usage.view', 'costs.view'), ('usage.view', 'costs.alerts.ack'),
    ('costs.manage', 'costs.connections.manage'),
    ('ops.health', 'ops.health.view'), ('ops.health', 'ops.jobs.retry'),
    ('org.admin', 'ops.runner.edit')
) AS m(old, new) ON m.old = rp."Permission"
ON CONFLICT DO NOTHING;

-- The old coarse keys, and the owner's rows (the owner always has every permission, computed, not stored).
-- Secrets, retention and manager accounts become the owner's reserved permissions.
DELETE FROM access.role_permissions
WHERE "Permission" IN ('members.manage', 'roles.manage', 'git.servers', 'providers.manage', 'costs.manage', 'ops.health', 'org.admin', 'secrets.manage', 'retention.manage')
   OR "Role" = 'owner';
