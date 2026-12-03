-- Finding statuses: acknowledged, awaiting_review and ignored (was dismissed), with the reason, note and who set it; history of changes.
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "IgnoreReason" text NULL;
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "StatusNote" text NULL;
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "StatusBy" uuid NULL;
ALTER TABLE review.findings ADD COLUMN IF NOT EXISTS "StatusAt" timestamp with time zone NULL;
UPDATE review.findings SET "Status" = 'ignored', "IgnoreReason" = COALESCE("IgnoreReason", 'not_a_bug') WHERE "Status" = 'dismissed';
CREATE INDEX IF NOT EXISTS "IX_findings_PrId_Status" ON review.findings ("PrId", "Status");
CREATE TABLE IF NOT EXISTS review.finding_status_changes (
    "Id" uuid NOT NULL PRIMARY KEY,
    "PrId" uuid NOT NULL,
    "Code" text NOT NULL,
    "From" text NOT NULL,
    "To" text NOT NULL,
    "Reason" text NULL,
    "Note" varchar(2000) NULL,
    "ByKind" text NOT NULL,
    "ByUser" uuid NULL,
    "ByName" text NULL,
    "At" timestamp with time zone NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_finding_status_changes_PrId_Code" ON review.finding_status_changes ("PrId", "Code");
