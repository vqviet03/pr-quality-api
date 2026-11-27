-- Usage module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'usage') THEN
        CREATE SCHEMA usage;
    END IF;
END $EF$;


CREATE TABLE usage.audit (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ActorUserId" uuid,
    "ActorLabel" character varying(512) NOT NULL,
    "Action" character varying(512) NOT NULL,
    "TargetType" character varying(512) NOT NULL,
    "TargetId" character varying(512),
    "RepoId" uuid,
    "DetailsJson" jsonb NOT NULL,
    "Ip" character varying(512),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_audit" PRIMARY KEY ("Id")
);


CREATE TABLE usage.quotas (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid,
    "Kind" character varying(512) NOT NULL,
    "Limit" numeric(18,4) NOT NULL,
    CONSTRAINT "PK_quotas" PRIMARY KEY ("Id")
);


CREATE TABLE usage.retention_policies (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ArtifactKind" character varying(512) NOT NULL,
    "TtlDays" integer NOT NULL,
    "StoreForPassedRuns" boolean NOT NULL,
    CONSTRAINT "PK_retention_policies" PRIMARY KEY ("Id")
);


CREATE TABLE usage.usage_records (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid,
    "Kind" character varying(512) NOT NULL,
    "Provider" character varying(512),
    "Model" character varying(512),
    "Quantity" numeric(18,4) NOT NULL,
    "CostUsd" numeric(12,6) NOT NULL,
    "AgentRunId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_usage_records" PRIMARY KEY ("Id")
);


CREATE INDEX "IX_audit_OrgId_Action" ON usage.audit ("OrgId", "Action");


CREATE INDEX "IX_audit_OrgId_CreatedAt" ON usage.audit ("OrgId", "CreatedAt");


CREATE UNIQUE INDEX "IX_quotas_OrgId_RepoId_Kind" ON usage.quotas ("OrgId", "RepoId", "Kind");


CREATE UNIQUE INDEX "IX_retention_policies_OrgId_ArtifactKind" ON usage.retention_policies ("OrgId", "ArtifactKind");


CREATE INDEX "IX_usage_records_OrgId_Kind_CreatedAt" ON usage.usage_records ("OrgId", "Kind", "CreatedAt");
