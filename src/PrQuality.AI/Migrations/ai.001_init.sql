-- AI module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'ai') THEN
        CREATE SCHEMA ai;
    END IF;
END $EF$;


CREATE TABLE ai.agent_runs (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid,
    "Role" character varying(512) NOT NULL,
    "PromptVersion" character varying(512) NOT NULL,
    "ProviderName" character varying(512) NOT NULL,
    "Model" character varying(512) NOT NULL,
    "PolicyJson" jsonb NOT NULL,
    "SourcesJson" jsonb NOT NULL,
    "FallbackFrom" character varying(512),
    "InputTokens" bigint NOT NULL,
    "OutputTokens" bigint NOT NULL,
    "CostUsd" numeric(12,6) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "Error" character varying(512),
    "DurationMs" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_agent_runs" PRIMARY KEY ("Id")
);


CREATE TABLE ai.providers (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "DefaultModel" character varying(512) NOT NULL,
    "TaskModelsJson" jsonb NOT NULL,
    "DataClassesJson" jsonb NOT NULL,
    "Priority" integer NOT NULL,
    "Enabled" boolean NOT NULL,
    "ApiKeySecretRef" character varying(512),
    "InputPricePerMTok" numeric(10,4) NOT NULL,
    "OutputPricePerMTok" numeric(10,4) NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_providers" PRIMARY KEY ("Id")
);


CREATE INDEX "IX_agent_runs_OrgId_CreatedAt" ON ai.agent_runs ("OrgId", "CreatedAt");


CREATE UNIQUE INDEX "IX_providers_OrgId_Name" ON ai.providers ("OrgId", "Name");
