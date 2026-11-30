-- Employees join the organization on their first Git sign-in (no invitation needed).
ALTER TABLE access.organizations ADD COLUMN "DefaultRole" character varying(512) NOT NULL DEFAULT 'member';
ALTER TABLE access.git_servers ADD COLUMN "AutoJoin" boolean NOT NULL DEFAULT true;
