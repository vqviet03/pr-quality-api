-- Agents and skills: admins get every new permission; project admins and members may look at agents and skills.
INSERT INTO access.role_permissions ("OrgId", "Role", "Permission")
SELECT DISTINCT rp."OrgId", 'admin', p.key
FROM access.role_permissions rp
CROSS JOIN (VALUES ('agents.view'), ('agents.profile.edit'), ('agents.persona.edit'), ('agents.model.edit'), ('agents.toggle'), ('agents.groups.manage'),
    ('skills.view'), ('skills.create'), ('skills.edit'), ('skills.delete'), ('skills.attach'), ('skills.restore'), ('skills.mandatory')) AS p(key)
WHERE rp."Role" = 'admin'
ON CONFLICT DO NOTHING;

INSERT INTO access.role_permissions ("OrgId", "Role", "Permission")
SELECT DISTINCT rp."OrgId", rp."Role", p.key
FROM access.role_permissions rp
CROSS JOIN (VALUES ('agents.view'), ('skills.view')) AS p(key)
WHERE rp."Role" IN ('project_admin', 'member')
ON CONFLICT DO NOTHING;
