-- Projects module: roles per repository, given to users or groups by the repository's admins. Someone with no role in a
-- repository keeps the defaults of their Git permission; a role never exceeds the Git permission.
CREATE TABLE IF NOT EXISTS projects.repo_roles (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Description" text,
    "ActionsJson" jsonb NOT NULL,
    "Builtin" character varying(512),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_repo_roles" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_repo_roles_RepoId_Name" ON projects.repo_roles ("RepoId", "Name");

CREATE TABLE IF NOT EXISTS projects.repo_groups (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "MembersJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_repo_groups" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_repo_groups_RepoId_Name" ON projects.repo_groups ("RepoId", "Name");

CREATE TABLE IF NOT EXISTS projects.repo_role_assignments (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "RoleId" uuid NOT NULL,
    "SubjectKind" character varying(512) NOT NULL,
    "SubjectId" uuid NOT NULL,
    "CreatedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_repo_role_assignments" PRIMARY KEY ("Id")
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_repo_role_assignments_RepoId_SubjectKind_SubjectId_RoleId" ON projects.repo_role_assignments ("RepoId", "SubjectKind", "SubjectId", "RoleId");
