-- FakeGit module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'fakegit') THEN
        CREATE SCHEMA fakegit;
    END IF;
END $EF$;


CREATE TABLE fakegit.checks (
    "Id" bigint GENERATED ALWAYS AS IDENTITY,
    "RepoId" uuid NOT NULL,
    "Sha" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "Conclusion" character varying(512),
    "ConfigHash" character varying(512),
    "Summary" text,
    "CompletedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_checks" PRIMARY KEY ("Id")
);


CREATE TABLE fakegit.comments (
    "Id" bigint GENERATED ALWAYS AS IDENTITY,
    "RepoId" uuid NOT NULL,
    "Number" integer NOT NULL,
    "Body" text NOT NULL,
    "Path" character varying(512),
    "Line" integer,
    "CommitSha" character varying(512) NOT NULL,
    "Author" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_comments" PRIMARY KEY ("Id")
);


CREATE TABLE fakegit.commits (
    "Sha" character varying(512) NOT NULL,
    "RepoId" uuid NOT NULL,
    "ParentSha" character varying(512),
    "Message" character varying(512) NOT NULL,
    "FilesJson" jsonb NOT NULL,
    "Author" character varying(512) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_commits" PRIMARY KEY ("Sha")
);


CREATE TABLE fakegit.grants (
    "RepoId" uuid NOT NULL,
    "UserId" character varying(512) NOT NULL,
    "Permission" character varying(512) NOT NULL,
    CONSTRAINT "PK_grants" PRIMARY KEY ("RepoId", "UserId")
);


CREATE TABLE fakegit.oauth_codes (
    "Code" character varying(512) NOT NULL,
    "ServerId" uuid NOT NULL,
    "UserId" character varying(512) NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_oauth_codes" PRIMARY KEY ("Code")
);


CREATE TABLE fakegit.pulls (
    "RepoId" uuid NOT NULL,
    "Number" integer NOT NULL,
    "Title" character varying(512) NOT NULL,
    "Body" text NOT NULL,
    "AuthorLogin" character varying(512) NOT NULL,
    "HeadBranch" character varying(512) NOT NULL,
    "BaseBranch" character varying(512) NOT NULL,
    "State" character varying(512) NOT NULL,
    "Draft" boolean NOT NULL,
    "LabelsJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_pulls" PRIMARY KEY ("RepoId", "Number")
);


CREATE TABLE fakegit.refs (
    "RepoId" uuid NOT NULL,
    "Branch" character varying(512) NOT NULL,
    "Sha" character varying(512) NOT NULL,
    "Protected" boolean NOT NULL,
    "AllowForcePush" boolean NOT NULL,
    CONSTRAINT "PK_refs" PRIMARY KEY ("RepoId", "Branch")
);


CREATE TABLE fakegit.repos (
    "Id" uuid NOT NULL,
    "ServerId" uuid NOT NULL,
    "FullName" character varying(512) NOT NULL,
    "DefaultBranch" character varying(512) NOT NULL,
    CONSTRAINT "PK_repos" PRIMARY KEY ("Id")
);


CREATE TABLE fakegit.users (
    "ServerId" uuid NOT NULL,
    "Id" character varying(512) NOT NULL,
    "Login" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    CONSTRAINT "PK_users" PRIMARY KEY ("ServerId", "Id")
);


CREATE UNIQUE INDEX "IX_repos_ServerId_FullName" ON fakegit.repos ("ServerId", "FullName");
