-- One-time data repairs that ran (each runs once, on one instance).
CREATE TABLE IF NOT EXISTS fixes.repairs (
    "Key" varchar(200) NOT NULL PRIMARY KEY,
    "DoneAt" timestamptz NOT NULL,
    "Detail" text NULL
);
