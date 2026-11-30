-- Organization AI settings: review context budget and tool-call limit (set in the portal).
CREATE TABLE IF NOT EXISTS ai.settings (
    "OrgId" uuid NOT NULL,
    "ReviewContextTokens" integer NOT NULL,
    "ReviewToolCalls" integer NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_settings" PRIMARY KEY ("OrgId")
);
