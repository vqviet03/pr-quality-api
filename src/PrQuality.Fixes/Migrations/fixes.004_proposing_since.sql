-- When the current proposal of a solution started (creation or retry), so a retried old option is not taken for an interrupted one.
ALTER TABLE fixes.solutions ADD COLUMN IF NOT EXISTS "ProposingSince" timestamptz NULL;
