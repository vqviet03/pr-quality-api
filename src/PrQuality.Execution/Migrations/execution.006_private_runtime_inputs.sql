ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "PrivateOwnerId" uuid;
ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "InputsJson" jsonb NOT NULL DEFAULT '[]';
ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "PublicMocksJson" jsonb NOT NULL DEFAULT '[]';
ALTER TABLE execution.runs ADD COLUMN IF NOT EXISTS "InputWaitSince" timestamptz;

CREATE TABLE IF NOT EXISTS execution.personal_runtime_inputs (
    "OrgId" uuid NOT NULL,
    "RepoId" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "Name" text NOT NULL,
    "ProtectedValue" text NOT NULL,
    "Revision" uuid NOT NULL,
    "ExpiresAt" timestamptz,
    PRIMARY KEY ("OrgId", "RepoId", "UserId", "Name")
);
