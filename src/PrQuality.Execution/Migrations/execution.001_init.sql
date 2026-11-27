-- Execution module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'execution') THEN
        CREATE SCHEMA execution;
    END IF;
END $EF$;


CREATE TABLE execution.artifacts (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "RunId" uuid,
    "SessionId" uuid,
    "Kind" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "StorageKey" character varying(512) NOT NULL,
    "ContentType" character varying(512) NOT NULL,
    "Size" bigint NOT NULL,
    "CommitSha" character varying(512) NOT NULL,
    "VersionLabel" character varying(512) NOT NULL,
    "ExpiresAt" timestamp with time zone,
    "DeletedAt" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_artifacts" PRIMARY KEY ("Id")
);


CREATE TABLE execution.run_logs (
    "Id" bigint GENERATED ALWAYS AS IDENTITY,
    "RunId" uuid NOT NULL,
    "Source" character varying(512) NOT NULL,
    "Level" character varying(512) NOT NULL,
    "Scenario" character varying(512) NOT NULL,
    "Text" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_run_logs" PRIMARY KEY ("Id")
);


CREATE TABLE execution.runbox_changes (
    "Id" uuid NOT NULL,
    "SessionId" uuid NOT NULL,
    "Code" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Title" character varying(512) NOT NULL,
    "ChangesJson" jsonb NOT NULL,
    "RequestJson" jsonb,
    "Status" character varying(512) NOT NULL,
    "ProposedBy" character varying(512) NOT NULL,
    "AppliedVersion" integer,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_runbox_changes" PRIMARY KEY ("Id")
);


CREATE TABLE execution.runbox_events (
    "SessionId" uuid NOT NULL,
    "Seq" bigint NOT NULL,
    "Channel" character varying(512) NOT NULL,
    "Version" integer NOT NULL,
    "Type" character varying(512) NOT NULL,
    "PayloadJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_runbox_events" PRIMARY KEY ("SessionId", "Seq")
);


CREATE TABLE execution.runbox_sessions (
    "Id" uuid NOT NULL,
    "Code" character varying(512) NOT NULL,
    "OrgId" uuid NOT NULL,
    "OwnerUserId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "PrNumber" integer NOT NULL,
    "CommitSha" character varying(512) NOT NULL,
    "SolutionId" uuid,
    "SolutionLabel" character varying(512),
    "DraftVersion" integer,
    "WorkspaceVersion" integer NOT NULL,
    "Status" character varying(512) NOT NULL,
    "EndReason" character varying(512),
    "SettingsJson" jsonb NOT NULL,
    "ToolsJson" jsonb NOT NULL,
    "LastSeq" bigint NOT NULL,
    "RunnerId" character varying(512),
    "CreatedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "LastHeartbeat" timestamp with time zone NOT NULL,
    "EndedAt" timestamp with time zone,
    CONSTRAINT "PK_runbox_sessions" PRIMARY KEY ("Id")
);


CREATE TABLE execution.runner_pools (
    "Id" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Region" character varying(512) NOT NULL,
    "Capacity" integer NOT NULL,
    "Status" character varying(512) NOT NULL,
    "ContractVersion" character varying(512) NOT NULL,
    "LastHeartbeat" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_runner_pools" PRIMARY KEY ("Id")
);


CREATE TABLE execution.runs (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid,
    "PrNumber" integer,
    "ReviewRunId" uuid,
    "SolutionId" uuid,
    "DraftVersion" integer,
    "Kind" character varying(512) NOT NULL,
    "ScenarioIdsJson" jsonb NOT NULL,
    "HeadSha" character varying(512) NOT NULL,
    "VersionLabel" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "TriggeredBy" character varying(512) NOT NULL,
    "JobId" uuid,
    "RunnerId" character varying(512),
    "Error" character varying(512),
    "ResultsJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "EndedAt" timestamp with time zone,
    CONSTRAINT "PK_runs" PRIMARY KEY ("Id")
);


CREATE INDEX "IX_artifacts_ExpiresAt" ON execution.artifacts ("ExpiresAt");


CREATE INDEX "IX_artifacts_RunId" ON execution.artifacts ("RunId");


CREATE INDEX "IX_run_logs_RunId_Id" ON execution.run_logs ("RunId", "Id");


CREATE INDEX "IX_runbox_changes_SessionId" ON execution.runbox_changes ("SessionId");


CREATE UNIQUE INDEX "IX_runbox_sessions_Code" ON execution.runbox_sessions ("Code");


CREATE INDEX "IX_runbox_sessions_Status_ExpiresAt" ON execution.runbox_sessions ("Status", "ExpiresAt");


CREATE INDEX "IX_runs_OrgId_CreatedAt" ON execution.runs ("OrgId", "CreatedAt");


CREATE INDEX "IX_runs_PrId" ON execution.runs ("PrId");
