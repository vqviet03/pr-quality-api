-- Per-model price overrides on providers; cache token counts on agent runs (prompt caching is billed separately).
ALTER TABLE ai.providers ADD COLUMN IF NOT EXISTS "ModelPricesJson" jsonb NOT NULL DEFAULT '{}';
ALTER TABLE ai.agent_runs ADD COLUMN IF NOT EXISTS "CacheWriteTokens" bigint NOT NULL DEFAULT 0;
ALTER TABLE ai.agent_runs ADD COLUMN IF NOT EXISTS "CacheReadTokens" bigint NOT NULL DEFAULT 0;
