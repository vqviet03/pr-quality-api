-- The agent's check of a solution (impacts, tests, runs, verdicts, its own fixes) and each user's trust setting.
CREATE TABLE IF NOT EXISTS fixes.solution_checks (
    "Id" uuid NOT NULL PRIMARY KEY,
    "OrgId" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "DraftVersion" integer NOT NULL,
    "Round" integer NOT NULL,
    "Stage" text NOT NULL,
    "Status" text NOT NULL,
    "Summary" text NULL,
    "EnvNote" text NULL,
    "ImpactsJson" text NOT NULL,
    "TestsJson" text NOT NULL,
    "BeforeRunId" uuid NULL,
    "AfterRunId" uuid NULL,
    "LogJson" text NOT NULL,
    "StartedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone NULL,
    "ApprovedBy" uuid NULL,
    "ApprovedAt" timestamp with time zone NULL,
    "ApprovedByTrust" boolean NOT NULL DEFAULT false,
    "LatentJson" text NULL
);
CREATE INDEX IF NOT EXISTS "IX_solution_checks_SolutionId_CreatedAt" ON fixes.solution_checks ("SolutionId", "CreatedAt");
CREATE TABLE IF NOT EXISTS fixes.user_settings (
    "UserId" uuid NOT NULL PRIMARY KEY,
    "TrustAi" boolean NOT NULL DEFAULT false,
    "UpdatedAt" timestamp with time zone NOT NULL
);
