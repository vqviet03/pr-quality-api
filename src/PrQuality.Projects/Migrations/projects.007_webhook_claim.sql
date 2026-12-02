ALTER TABLE projects.webhook_deliveries
    ADD COLUMN "ClaimId" uuid,
    ADD COLUMN "ClaimedAt" timestamp with time zone;
