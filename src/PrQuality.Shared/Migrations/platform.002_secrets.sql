-- Secrets managed in the staff portal, encrypted with the Data Protection key ring.
CREATE TABLE platform.secrets (
    "Name" text PRIMARY KEY,
    "ValueProtected" text NOT NULL,
    "Hint" text NOT NULL DEFAULT '',
    "UpdatedBy" uuid,
    "UpdatedAt" timestamptz NOT NULL
);
