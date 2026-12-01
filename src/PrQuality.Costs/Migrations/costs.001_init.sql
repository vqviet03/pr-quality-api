-- Costs module: connected service accounts, synced cost and usage lines, resources, activity, sync runs and budget alerts (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'costs') THEN
        CREATE SCHEMA costs;
    END IF;
END $EF$;


CREATE TABLE costs.activities (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Provider" character varying(512) NOT NULL,
    "ExternalId" character varying(512) NOT NULL,
    "OccurredAt" timestamp with time zone NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Title" character varying(512) NOT NULL,
    "ResourceName" character varying(512),
    "Actor" character varying(512),
    "Status" character varying(512),
    "DurationMs" bigint,
    "CostUsd" numeric(18,6),
    "Url" character varying(512),
    "DetailsJson" jsonb NOT NULL,
    CONSTRAINT "PK_activities" PRIMARY KEY ("Id")
);


CREATE TABLE costs.alerts (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Month" character varying(512) NOT NULL,
    "Percent" integer NOT NULL,
    "BudgetUsd" numeric(14,4) NOT NULL,
    "SpentUsd" numeric(14,4) NOT NULL,
    "ForecastUsd" numeric(14,4),
    "CreatedAt" timestamp with time zone NOT NULL,
    "AcknowledgedAt" timestamp with time zone,
    "AcknowledgedBy" uuid,
    CONSTRAINT "PK_alerts" PRIMARY KEY ("Id")
);


CREATE TABLE costs.connections (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "Provider" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "SecretRef" character varying(512),
    "SettingsJson" jsonb NOT NULL,
    "Enabled" boolean NOT NULL,
    "SyncIntervalHours" integer NOT NULL,
    "BackfillDays" integer NOT NULL,
    "MonthlyBudgetUsd" numeric(14,4),
    "AlertPercent" integer NOT NULL,
    "Status" character varying(512) NOT NULL,
    "LastError" character varying(512),
    "WarningsJson" jsonb NOT NULL,
    "AccountJson" jsonb NOT NULL,
    "StateJson" jsonb NOT NULL,
    "LastSyncAt" timestamp with time zone,
    "LastSuccessAt" timestamp with time zone,
    "NextSyncAt" timestamp with time zone,
    "DataFrom" date,
    "DataTo" date,
    "CreatedBy" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_connections" PRIMARY KEY ("Id")
);


CREATE TABLE costs.cost_lines (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Provider" character varying(512) NOT NULL,
    "Day" date NOT NULL,
    "Service" character varying(512) NOT NULL,
    "Sku" character varying(512) NOT NULL,
    "ResourceType" character varying(512),
    "ResourceId" character varying(512),
    "ResourceName" character varying(512),
    "Model" character varying(512),
    "Region" character varying(512),
    "Quantity" numeric(24,6) NOT NULL,
    "Unit" character varying(512),
    "GrossUsd" numeric(18,6) NOT NULL,
    "CreditsUsd" numeric(18,6) NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "Currency" character varying(512) NOT NULL,
    "CostOriginal" numeric(18,6) NOT NULL,
    "DimensionsJson" jsonb NOT NULL,
    CONSTRAINT "PK_cost_lines" PRIMARY KEY ("Id")
);


CREATE TABLE costs.resources (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Provider" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "ExternalId" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Status" character varying(512),
    "Url" character varying(512),
    "Parent" character varying(512),
    "CreatedBy" character varying(512),
    "CreatedAt" timestamp with time zone,
    "LastUsedAt" timestamp with time zone,
    "DetailsJson" jsonb NOT NULL,
    "FirstSeenAt" timestamp with time zone NOT NULL,
    "LastSeenAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_resources" PRIMARY KEY ("Id")
);


CREATE TABLE costs.sync_runs (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Trigger" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "RangeFrom" date NOT NULL,
    "RangeTo" date NOT NULL,
    "CostLines" integer NOT NULL,
    "UsageLines" integer NOT NULL,
    "Resources" integer NOT NULL,
    "Activities" integer NOT NULL,
    "WarningsJson" jsonb NOT NULL,
    "Error" character varying(512),
    "RequestedBy" uuid,
    "StartedAt" timestamp with time zone NOT NULL,
    "FinishedAt" timestamp with time zone,
    CONSTRAINT "PK_sync_runs" PRIMARY KEY ("Id")
);


CREATE TABLE costs.usage_lines (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ConnectionId" uuid NOT NULL,
    "Provider" character varying(512) NOT NULL,
    "BucketStart" timestamp with time zone NOT NULL,
    "Granularity" character varying(512) NOT NULL,
    "Metric" character varying(512) NOT NULL,
    "Unit" character varying(512) NOT NULL,
    "Value" numeric(24,6) NOT NULL,
    "Service" character varying(512),
    "ResourceType" character varying(512),
    "ResourceId" character varying(512),
    "ResourceName" character varying(512),
    "Model" character varying(512),
    "DimensionsJson" jsonb NOT NULL,
    CONSTRAINT "PK_usage_lines" PRIMARY KEY ("Id")
);


CREATE UNIQUE INDEX "IX_activities_ConnectionId_ExternalId" ON costs.activities ("ConnectionId", "ExternalId");


CREATE INDEX "IX_activities_OrgId_OccurredAt" ON costs.activities ("OrgId", "OccurredAt");


CREATE UNIQUE INDEX "IX_alerts_ConnectionId_Month_Percent" ON costs.alerts ("ConnectionId", "Month", "Percent");


CREATE INDEX "IX_alerts_OrgId_CreatedAt" ON costs.alerts ("OrgId", "CreatedAt");


CREATE INDEX "IX_connections_OrgId_Provider" ON costs.connections ("OrgId", "Provider");


CREATE INDEX "IX_cost_lines_ConnectionId_Day" ON costs.cost_lines ("ConnectionId", "Day");


CREATE INDEX "IX_cost_lines_OrgId_Day" ON costs.cost_lines ("OrgId", "Day");


CREATE UNIQUE INDEX "IX_resources_ConnectionId_Kind_ExternalId" ON costs.resources ("ConnectionId", "Kind", "ExternalId");


CREATE INDEX "IX_resources_OrgId" ON costs.resources ("OrgId");


CREATE INDEX "IX_sync_runs_ConnectionId_StartedAt" ON costs.sync_runs ("ConnectionId", "StartedAt");


CREATE INDEX "IX_usage_lines_ConnectionId_Granularity_BucketStart" ON costs.usage_lines ("ConnectionId", "Granularity", "BucketStart");


CREATE INDEX "IX_usage_lines_OrgId_BucketStart" ON costs.usage_lines ("OrgId", "BucketStart");



