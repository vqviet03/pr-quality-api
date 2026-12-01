-- Fixes module: solutions are shared threads. AI suggestions have no author until a developer accepts them; Git texts
-- (branch, commit message, PR title/body) are proposed by the AI and editable; the scope-approval step is gone (a solution
-- is always limited to its repository).
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "AcceptedBy" uuid;
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "AcceptedAt" timestamp with time zone;
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "GitJson" jsonb NOT NULL DEFAULT '{}';
ALTER TABLE fixes.publish_approvals ADD COLUMN IF NOT EXISTS "TextsJson" jsonb NOT NULL DEFAULT '{}';
UPDATE fixes.publish_approvals SET "Action" = 'new_branch_pr' WHERE "Action" = 'draft_pr';
UPDATE fixes.git_operations SET "Action" = 'new_branch_pr' WHERE "Action" = 'draft_pr';

CREATE TABLE IF NOT EXISTS fixes.solution_comments (
    "Id" uuid NOT NULL,
    "SolutionId" uuid NOT NULL,
    "UserId" uuid,
    "AuthorName" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "Body" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_solution_comments" PRIMARY KEY ("Id")
);
CREATE INDEX IF NOT EXISTS "IX_solution_comments_SolutionId_CreatedAt" ON fixes.solution_comments ("SolutionId", "CreatedAt");
