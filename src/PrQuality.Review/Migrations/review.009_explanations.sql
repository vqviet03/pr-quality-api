-- Generated explanations with interactive diagrams: for findings not shown on screen, and before/after for each solution draft.
CREATE TABLE IF NOT EXISTS review.explanations (
    "Id" uuid NOT NULL PRIMARY KEY,
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "PrId" uuid NOT NULL,
    "SubjectKind" varchar(512) NOT NULL,
    "SubjectId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "Status" varchar(512) NOT NULL,
    "ContentJson" jsonb NOT NULL,
    "Error" varchar(1000) NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_explanations_SubjectKind_SubjectId_Version" ON review.explanations ("SubjectKind", "SubjectId", "Version");
