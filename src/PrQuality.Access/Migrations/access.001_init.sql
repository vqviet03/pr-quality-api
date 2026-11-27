-- Access module: initial schema (generated with `--emit-sql`, reviewed and committed).
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'access') THEN
        CREATE SCHEMA access;
    END IF;
END $EF$;


CREATE TABLE access.git_identities (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "GitServerId" uuid NOT NULL,
    "GitUserId" character varying(512) NOT NULL,
    "Login" character varying(512) NOT NULL,
    "Name" character varying(512),
    "AvatarUrl" character varying(512),
    "AccessTokenProtected" character varying(4000),
    "LinkedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_git_identities" PRIMARY KEY ("Id")
);


CREATE TABLE access.git_servers (
    "Id" uuid NOT NULL,
    "Name" character varying(512) NOT NULL,
    "Kind" character varying(512) NOT NULL,
    "WebUrl" character varying(512) NOT NULL,
    "ApiUrl" character varying(512) NOT NULL,
    "OAuthClientId" character varying(512),
    "OAuthClientSecretRef" character varying(512),
    "WebhookSecretRef" character varying(512),
    "AppTokenSecretRef" character varying(512),
    "CapabilitiesJson" jsonb NOT NULL,
    "LastProbeAt" timestamp with time zone,
    "LastProbeError" character varying(512),
    "Enabled" boolean NOT NULL,
    "IsDefault" boolean NOT NULL,
    CONSTRAINT "PK_git_servers" PRIMARY KEY ("Id")
);


CREATE TABLE access.invitations (
    "Id" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "TokenHash" character varying(512) NOT NULL,
    "Role" character varying(512) NOT NULL,
    "Invitee" character varying(512) NOT NULL,
    "InvitedBy" uuid NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "AcceptedAt" timestamp with time zone,
    "AcceptedBy" uuid,
    CONSTRAINT "PK_invitations" PRIMARY KEY ("Id")
);


CREATE TABLE access.manager_accounts (
    "Id" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "Username" character varying(512) NOT NULL,
    "PasswordHash" character varying(512) NOT NULL,
    "Disabled" boolean NOT NULL,
    "FailedCount" integer NOT NULL,
    "LockedUntil" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_manager_accounts" PRIMARY KEY ("Id")
);


CREATE TABLE access.memberships (
    "OrgId" uuid NOT NULL,
    "UserId" uuid NOT NULL,
    "Role" character varying(512) NOT NULL,
    "JoinedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_memberships" PRIMARY KEY ("OrgId", "UserId")
);


CREATE TABLE access.oauth_states (
    "State" character varying(512) NOT NULL,
    "GitServerId" uuid NOT NULL,
    "Mode" character varying(512) NOT NULL,
    "UserId" uuid,
    "ReturnUrl" character varying(2000) NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_oauth_states" PRIMARY KEY ("State")
);


CREATE TABLE access.organizations (
    "Id" uuid NOT NULL,
    "Slug" character varying(512) NOT NULL,
    "Name" character varying(512) NOT NULL,
    "MaxConcurrentJobs" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_organizations" PRIMARY KEY ("Id")
);


CREATE TABLE access.role_permissions (
    "OrgId" uuid NOT NULL,
    "Role" character varying(512) NOT NULL,
    "Permission" character varying(512) NOT NULL,
    CONSTRAINT "PK_role_permissions" PRIMARY KEY ("OrgId", "Role", "Permission")
);


CREATE TABLE access.sessions (
    "Id" uuid NOT NULL,
    "TokenHash" character varying(512) NOT NULL,
    "UserId" uuid NOT NULL,
    "OrgId" uuid NOT NULL,
    "AuthKind" character varying(512) NOT NULL,
    "GitServerId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "RevokedAt" timestamp with time zone,
    CONSTRAINT "PK_sessions" PRIMARY KEY ("Id")
);


CREATE TABLE access.users (
    "Id" uuid NOT NULL,
    "DisplayName" character varying(512) NOT NULL,
    "Email" character varying(512),
    "TimeZone" character varying(512) NOT NULL,
    "Theme" character varying(512) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_users" PRIMARY KEY ("Id")
);


CREATE UNIQUE INDEX "IX_git_identities_GitServerId_GitUserId" ON access.git_identities ("GitServerId", "GitUserId");


CREATE INDEX "IX_git_identities_UserId" ON access.git_identities ("UserId");


CREATE UNIQUE INDEX "IX_invitations_TokenHash" ON access.invitations ("TokenHash");


CREATE UNIQUE INDEX "IX_manager_accounts_Username" ON access.manager_accounts ("Username");


CREATE UNIQUE INDEX "IX_organizations_Slug" ON access.organizations ("Slug");


CREATE UNIQUE INDEX "IX_sessions_TokenHash" ON access.sessions ("TokenHash");
