CREATE TABLE IF NOT EXISTS execution.runner_settings (
    "Key" text PRIMARY KEY,
    "IdleMinutes" integer,
    "UpdatedBy" uuid,
    "UpdatedAt" timestamptz NOT NULL
);
