-- Fixes module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'fixes') THEN
        CREATE SCHEMA fixes;
    END IF;
END $EF$;


CREATE TABLE fixes.drafts (
    "Id" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "BaseSha" character varying(512) NOT NULL,
    "ChangesJson" jsonb NOT NULL,
    "PatchText" text NOT NULL,
    "PatchHash" character varying(512) NOT NULL,
    "Origin" character varying(512) NOT NULL,
    "VerificationRunId" uuid,
    "BeforeRunId" uuid,
    "VerificationStatus" character varying(512),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_drafts" PRIMARY KEY ("Id")
);


CREATE TABLE fixes.git_operations (
    "Id" uuid NOT NULL,
    "ApprovalId" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Action" character varying(512) NOT NULL,
    "Marker" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "ResultSha" character varying(512),
    "ResultUrl" character varying(2000),
    "PullNumber" integer,
    "Error" character varying(2000),
    "CreatedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_git_operations" PRIMARY KEY ("Id")
);


CREATE TABLE fixes.publish_approvals (
    "Id" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Action" character varying(512) NOT NULL,
    "BaseSha" character varying(512) NOT NULL,
    "TargetBranch" character varying(512) NOT NULL,
    "PatchHash" character varying(512) NOT NULL,
    "DraftVersion" integer NOT NULL,
    "ApprovedBy" uuid NOT NULL,
    "ApprovedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "ConsumedAt" timestamp with time zone,
    "InvalidatedAt" timestamp with time zone,
    "InvalidReason" character varying(512),
    CONSTRAINT "PK_publish_approvals" PRIMARY KEY ("Id")
);


CREATE TABLE fixes.scope_approvals (
    "Id" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "PathsJson" jsonb NOT NULL,
    "MaxIterations" integer NOT NULL,
    "ApprovedBy" uuid NOT NULL,
    "ApprovedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_scope_approvals" PRIMARY KEY ("Id")
);


CREATE TABLE fixes.solutions (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "FindingId" uuid NOT NULL,
    "Label" character varying(512) NOT NULL,
    "Title" character varying(512) NOT NULL,
    "Rationale" character varying(4000) NOT NULL,
    "ScopeJson" jsonb NOT NULL,
    "AcceptanceJson" jsonb NOT NULL,
    "Instruction" character varying(4000),
    "Recommended" boolean NOT NULL,
    "Status" character varying(512) NOT NULL,
    "BaseSha" character varying(512) NOT NULL,
    "CurrentVersion" integer NOT NULL,
    "CreatedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_solutions" PRIMARY KEY ("Id")
);


CREATE UNIQUE INDEX "IX_drafts_SolutionId_Version" ON fixes.drafts ("SolutionId", "Version");


CREATE UNIQUE INDEX "IX_git_operations_ApprovalId" ON fixes.git_operations ("ApprovalId");


CREATE UNIQUE INDEX "IX_solutions_FindingId_Label" ON fixes.solutions ("FindingId", "Label");
