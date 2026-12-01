-- Runbox environments: per-repository setup status and history; per-session guide of places to check.
CREATE TABLE execution.runbox_environments (
    "RepoId" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "Status" character varying(512) NOT NULL,
    "Version" integer NOT NULL,
    "HistoryJson" jsonb NOT NULL,
    "LogText" text,
    "CodeErrorJson" jsonb,
    "SetupStartedAt" timestamp with time zone,
    "UpdatedBy" uuid,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_runbox_environments" PRIMARY KEY ("RepoId")
);

ALTER TABLE execution.runbox_sessions ADD COLUMN "GuideJson" jsonb NOT NULL DEFAULT '{}';
