-- Projects module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'projects') THEN
        CREATE SCHEMA projects;
    END IF;
END $EF$;


CREATE TABLE projects.check_scenarios (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Command" character varying(512),
    "ConfigJson" jsonb NOT NULL,
    "CriteriaTagsJson" jsonb NOT NULL,
    "Required" boolean NOT NULL,
    "Enabled" boolean NOT NULL,
    CONSTRAINT "PK_check_scenarios" PRIMARY KEY ("Id")
);


CREATE TABLE projects.pr_revisions (
    "Id" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "HeadSha" character varying(512) NOT NULL,
    "DescVersion" integer NOT NULL,
    "DescHash" character varying(512) NOT NULL,
    "Body" text,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_pr_revisions" PRIMARY KEY ("Id")
);


CREATE TABLE projects.project_maps (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Branch" character varying(512) NOT NULL,
    "CommitSha" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "Error" character varying(512),
    "ContentJson" jsonb NOT NULL,
    "ChangedPathsJson" jsonb NOT NULL,
    "AgentRunId" uuid,
    "JobId" uuid,
    "RequestedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_project_maps" PRIMARY KEY ("Id")
);


CREATE TABLE projects.pull_requests (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "Number" integer NOT NULL,
    "Title" character varying(512) NOT NULL,
    "Body" text NOT NULL,
    "AuthorGitId" character varying(512) NOT NULL,
    "AuthorLogin" character varying(512) NOT NULL,
    "AuthorName" character varying(512),
    "HeadBranch" character varying(512) NOT NULL,
    "BaseBranch" character varying(512) NOT NULL,
    "HeadSha" character varying(512) NOT NULL,
    "BaseSha" character varying(512) NOT NULL,
    "State" character varying(512) NOT NULL,
    "Draft" boolean NOT NULL,
    "LabelsJson" jsonb NOT NULL,
    "HtmlUrl" character varying(512) NOT NULL,
    "DescVersion" integer NOT NULL,
    "DescHash" character varying(512) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "SyncedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_pull_requests" PRIMARY KEY ("Id")
);


CREATE TABLE projects.repositories (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "GitServerId" uuid NOT NULL,
    "Owner" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "DefaultBranch" character varying(512) NOT NULL,
    "PostPolicy" character varying(512) NOT NULL,
    "InlineComments" boolean NOT NULL,
    "Enabled" boolean NOT NULL,
    "WebhookInstalled" boolean NOT NULL,
    "ConnectedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "LastSyncAt" timestamp with time zone,
    CONSTRAINT "PK_repositories" PRIMARY KEY ("Id")
);


CREATE TABLE projects.runtime_profiles (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "ToolsJson" jsonb NOT NULL,
    "ConfigJson" jsonb NOT NULL,
    "Enabled" boolean NOT NULL,
    CONSTRAINT "PK_runtime_profiles" PRIMARY KEY ("Id")
);


CREATE TABLE projects.trigger_runs (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid,
    "PrNumber" integer,
    "Event" character varying(512) NOT NULL,
    "Actor" character varying(512) NOT NULL,
    "Outcome" character varying(512) NOT NULL,
    "Reason" character varying(512),
    "JobId" uuid,
    "HeadSha" character varying(512),
    "DeliveryId" character varying(512),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_trigger_runs" PRIMARY KEY ("Id")
);


CREATE TABLE projects.triggers (
    "Id" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "EventsJson" jsonb NOT NULL,
    "BranchesJson" jsonb NOT NULL,
    "PathsJson" jsonb NOT NULL,
    "LabelsJson" jsonb NOT NULL,
    "CancelOnNewCommit" boolean NOT NULL,
    "Enabled" boolean NOT NULL,
    CONSTRAINT "PK_triggers" PRIMARY KEY ("Id")
);


CREATE TABLE projects.webhook_deliveries (
    "GitServerId" uuid NOT NULL,
    "DeliveryId" character varying(512) NOT NULL,
    "Event" character varying(512) NOT NULL,
    "Action" character varying(512),
    "RepoFullName" character varying(512),
    "Outcome" character varying(512) NOT NULL,
    "Detail" character varying(512),
    "ReceivedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_webhook_deliveries" PRIMARY KEY ("GitServerId", "DeliveryId")
);


CREATE INDEX "IX_pr_revisions_PrId" ON projects.pr_revisions ("PrId");


CREATE INDEX "IX_project_maps_RepoId_CreatedAt" ON projects.project_maps ("RepoId", "CreatedAt");


CREATE INDEX "IX_pull_requests_OrgId_UpdatedAt" ON projects.pull_requests ("OrgId", "UpdatedAt");


CREATE UNIQUE INDEX "IX_pull_requests_RepoId_Number" ON projects.pull_requests ("RepoId", "Number");


CREATE UNIQUE INDEX "IX_repositories_GitServerId_Owner_Name" ON projects.repositories ("GitServerId", "Owner", "Name");


CREATE INDEX "IX_trigger_runs_RepoId_CreatedAt" ON projects.trigger_runs ("RepoId", "CreatedAt");
