-- Agents the organization manages: profile, persona, chosen provider and model, groups, and versioned skills (organization or project).
CREATE TABLE IF NOT EXISTS ai.agent_groups (
    "Id" uuid NOT NULL PRIMARY KEY,
    "OrgId" uuid NOT NULL,
    "Name" varchar(512) NOT NULL,
    "Description" text NULL,
    "Sort" integer NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_agent_groups_OrgId" ON ai.agent_groups ("OrgId");

CREATE TABLE IF NOT EXISTS ai.agents (
    "OrgId" uuid NOT NULL,
    "Role" varchar(512) NOT NULL,
    "Name" varchar(512) NOT NULL,
    "Avatar" varchar(400000) NOT NULL,
    "Description" text NULL,
    "Persona" varchar(4000) NULL,
    "ProviderId" uuid NULL,
    "Model" varchar(512) NULL,
    "Enabled" boolean NOT NULL,
    "GroupId" uuid NULL,
    "UpdatedAt" timestamptz NOT NULL,
    PRIMARY KEY ("OrgId", "Role")
);

CREATE TABLE IF NOT EXISTS ai.skills (
    "Id" uuid NOT NULL PRIMARY KEY,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NULL,
    "Kind" varchar(512) NOT NULL,
    "Name" varchar(512) NOT NULL,
    "Description" text NULL,
    "CurrentVersion" integer NOT NULL,
    "Mandatory" boolean NOT NULL,
    "Archived" boolean NOT NULL,
    "Builtin" varchar(512) NULL,
    "CreatedAt" timestamptz NOT NULL,
    "UpdatedAt" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_skills_OrgId_RepoId" ON ai.skills ("OrgId", "RepoId");

CREATE TABLE IF NOT EXISTS ai.skill_versions (
    "SkillId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "Content" text NOT NULL,
    "Note" varchar(512) NULL,
    "AuthorId" uuid NULL,
    "AuthorName" varchar(512) NULL,
    "CreatedAt" timestamptz NOT NULL,
    PRIMARY KEY ("SkillId", "Version")
);

CREATE TABLE IF NOT EXISTS ai.agent_skills (
    "Id" uuid NOT NULL PRIMARY KEY,
    "OrgId" uuid NOT NULL,
    "Role" varchar(512) NOT NULL,
    "SkillId" uuid NOT NULL,
    "RepoId" uuid NULL,
    "Sort" integer NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_agent_skills_OrgId_Role_SkillId_RepoId" ON ai.agent_skills ("OrgId", "Role", "SkillId", "RepoId");

CREATE TABLE IF NOT EXISTS ai.project_skills_off (
    "RepoId" uuid NOT NULL,
    "Role" varchar(512) NOT NULL,
    "SkillId" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    PRIMARY KEY ("RepoId", "Role", "SkillId")
);
