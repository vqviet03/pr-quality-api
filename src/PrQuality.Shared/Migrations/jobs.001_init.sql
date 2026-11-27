-- Jobs module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'jobs') THEN
        CREATE SCHEMA jobs;
    END IF;
END $EF$;


CREATE TABLE jobs.jobs (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "PayloadJson" jsonb NOT NULL,
    "IdempotencyKey" character varying(512) NOT NULL,
    "GroupKey" character varying(512),
    "Status" character varying(512) NOT NULL,
    "Attempt" integer NOT NULL,
    "MaxAttempts" integer NOT NULL,
    "LeaseOwner" character varying(512),
    "LeaseToken" uuid,
    "LeaseUntil" timestamp with time zone,
    "RunAfter" timestamp with time zone NOT NULL,
    "CheckpointJson" jsonb,
    "ResultJson" jsonb,
    "Error" character varying(512),
    "WaitReason" character varying(512),
    "CancelRequested" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_jobs" PRIMARY KEY ("Id")
);


CREATE INDEX "IX_jobs_GroupKey" ON jobs.jobs ("GroupKey");


CREATE UNIQUE INDEX "IX_jobs_IdempotencyKey" ON jobs.jobs ("IdempotencyKey");


CREATE INDEX "IX_jobs_Status_RunAfter" ON jobs.jobs ("Status", "RunAfter");
