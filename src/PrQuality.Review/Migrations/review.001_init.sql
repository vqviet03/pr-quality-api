-- Review module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'review') THEN
        CREATE SCHEMA review;
    END IF;
END $EF$;


CREATE TABLE review.agent_messages (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "ScopeType" character varying(512) NOT NULL,
    "ScopeId" uuid,
    "UserId" uuid NOT NULL,
    "Role" character varying(512) NOT NULL,
    "Text" text NOT NULL,
    "SourcesJson" jsonb NOT NULL,
    "Kind" character varying(512),
    "RepoId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_agent_messages" PRIMARY KEY ("Id")
);


CREATE TABLE review.findings (
    "Id" uuid NOT NULL,
    "ReviewRunId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Code" character varying(512) NOT NULL,
    "Title" character varying(512) NOT NULL,
    "Summary" text NOT NULL,
    "Condition" character varying(4000),
    "Impact" character varying(4000),
    "Severity" character varying(512) NOT NULL,
    "Verification" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "FilePath" character varying(512),
    "Line" integer,
    "EndLine" integer,
    "CommitSha" character varying(512) NOT NULL,
    "RequirementId" uuid,
    "Category" character varying(512) NOT NULL,
    "EvidenceJson" jsonb NOT NULL,
    "SourcesJson" jsonb NOT NULL,
    "Fingerprint" character varying(512) NOT NULL,
    "GitCommentId" character varying(512),
    "GitCommentUrl" character varying(2000),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_findings" PRIMARY KEY ("Id")
);


CREATE TABLE review.notification_reads (
    "UserId" uuid NOT NULL,
    "NotificationId" uuid NOT NULL,
    CONSTRAINT "PK_notification_reads" PRIMARY KEY ("UserId", "NotificationId")
);


CREATE TABLE review.notifications (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Title" character varying(512) NOT NULL,
    "Link" character varying(2000) NOT NULL,
    "Severity" character varying(512) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_notifications" PRIMARY KEY ("Id")
);


CREATE TABLE review.requirements (
    "Id" uuid NOT NULL,
    "ReviewRunId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "Code" character varying(512) NOT NULL,
    "Text" character varying(2000) NOT NULL,
    "TextHash" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Source" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "Rationale" character varying(4000),
    "EvidenceJson" jsonb NOT NULL,
    "SourcesJson" jsonb NOT NULL,
    "Reused" boolean NOT NULL,
    "Order" integer NOT NULL,
    CONSTRAINT "PK_requirements" PRIMARY KEY ("Id")
);


CREATE TABLE review.review_runs (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "PrNumber" integer NOT NULL,
    "HeadSha" character varying(512) NOT NULL,
    "DescVersion" integer NOT NULL,
    "Trigger" character varying(512) NOT NULL,
    "Actor" character varying(512) NOT NULL,
    "Status" character varying(512) NOT NULL,
    "StatusDetail" character varying(2000),
    "JobId" uuid,
    "VerificationRunId" uuid,
    "ReusedFromRunId" uuid,
    "Summary" text,
    "TestGuide" character varying(8000),
    "PlanJson" jsonb NOT NULL,
    "AgentRunsJson" jsonb NOT NULL,
    "PublishedUrl" character varying(512),
    "PublishMarker" character varying(512),
    "PublishFellBack" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_review_runs" PRIMARY KEY ("Id")
);


CREATE INDEX "IX_agent_messages_ScopeType_ScopeId" ON review.agent_messages ("ScopeType", "ScopeId");


CREATE INDEX "IX_findings_PrId" ON review.findings ("PrId");


CREATE INDEX "IX_findings_ReviewRunId" ON review.findings ("ReviewRunId");


CREATE INDEX "IX_notifications_OrgId_CreatedAt" ON review.notifications ("OrgId", "CreatedAt");


CREATE INDEX "IX_requirements_ReviewRunId" ON review.requirements ("ReviewRunId");


CREATE INDEX "IX_review_runs_PrId_CreatedAt" ON review.review_runs ("PrId", "CreatedAt");
