-- Expiring Git user tokens: expiry and the (encrypted) refresh token used to renew them.
ALTER TABLE access.git_identities ADD COLUMN IF NOT EXISTS "TokenExpiresAt" timestamp with time zone;
ALTER TABLE access.git_identities ADD COLUMN IF NOT EXISTS "RefreshTokenProtected" character varying(4000);
ALTER TABLE access.git_identities ADD COLUMN IF NOT EXISTS "RefreshTokenExpiresAt" timestamp with time zone;
