-- Owners and admins connect service accounts for cost tracking in organizations created before the permission existed.
INSERT INTO access.role_permissions ("OrgId", "Role", "Permission")
SELECT o."Id", r.role, 'costs.manage'
FROM access.organizations o CROSS JOIN (VALUES ('owner'), ('admin')) AS r(role)
ON CONFLICT DO NOTHING;
