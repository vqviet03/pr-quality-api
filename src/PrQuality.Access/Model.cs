using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Access;

public sealed class Organization
{
    public Guid Id { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public int MaxConcurrentJobs { get; set; } = 4;
    /// <summary>Role given to an employee on their first Git sign-in.</summary>
    public string DefaultRole { get; set; } = Roles.Member;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>GitHub.com or GitHub-compatible server configured by admins. Capabilities come from the probe.</summary>
public sealed class GitServer
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "github"; // github | fake
    public string WebUrl { get; set; } = "";
    public string ApiUrl { get; set; } = "";
    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecretRef { get; set; }
    public string? WebhookSecretRef { get; set; }
    public string? AppTokenSecretRef { get; set; }
    public string CapabilitiesJson { get; set; } = "{}";
    public DateTimeOffset? LastProbeAt { get; set; }
    public string? LastProbeError { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; }
    /// <summary>Anyone who signs in with this server joins the organization (internal company Git).</summary>
    public bool AutoJoin { get; set; } = true;
}

public sealed class User
{
    public Guid Id { get; set; }
    public string DisplayName { get; set; } = "";
    public string? Email { get; set; }
    public string TimeZone { get; set; } = "Asia/Ho_Chi_Minh";
    public string Theme { get; set; } = "system";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Git identity = (server, user id on that server). Login names can change; ids cannot.</summary>
public sealed class GitIdentity
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid GitServerId { get; set; }
    public string GitUserId { get; set; } = "";
    public string Login { get; set; } = "";
    public string? Name { get; set; }
    public string? AvatarUrl { get; set; }
    public string? AccessTokenProtected { get; set; }
    /// <summary>Set when the Git server issues expiring user tokens; null means the token does not expire.</summary>
    public DateTimeOffset? TokenExpiresAt { get; set; }
    public string? RefreshTokenProtected { get; set; }
    public DateTimeOffset? RefreshTokenExpiresAt { get; set; }
    public DateTimeOffset LinkedAt { get; set; }
}

public sealed class ManagerAccount
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool Disabled { get; set; }
    public int FailedCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Membership
{
    public Guid OrgId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = Roles.Member;
    public DateTimeOffset JoinedAt { get; set; }
}

public sealed class RolePermission
{
    public Guid OrgId { get; set; }
    public string Role { get; set; } = "";
    public string Permission { get; set; } = "";
}

public sealed class Invitation
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string TokenHash { get; set; } = "";
    public string Role { get; set; } = Roles.Member;
    public string Invitee { get; set; } = ""; // git login or email
    public Guid InvitedBy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public Guid? AcceptedBy { get; set; }
}

public sealed class Session
{
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = "";
    public Guid UserId { get; set; }
    public Guid OrgId { get; set; }
    public string AuthKind { get; set; } = "";
    public Guid? GitServerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class OAuthState
{
    public string State { get; set; } = "";
    public Guid GitServerId { get; set; }
    public string Mode { get; set; } = "login";
    public Guid? UserId { get; set; }
    public string ReturnUrl { get; set; } = "/";
    public DateTimeOffset ExpiresAt { get; set; }
}

public static class Roles
{
    public const string Owner = "owner", Admin = "admin", ProjectAdmin = "project_admin", Approver = "approver", Member = "member", Operator = "operator", Viewer = "viewer";
    public static readonly string[] All = [Owner, Admin, ProjectAdmin, Approver, Member, Operator, Viewer];
}

public static class Permissions
{
    public const string OrgAdmin = "org.admin", MembersManage = "members.manage", RolesManage = "roles.manage", GitServers = "git.servers",
        ProjectConnect = "project.connect", ProjectSettings = "project.settings", ReviewTrigger = "review.trigger",
        FixScope = "fix.approve_scope", FixPublish = "fix.approve_publish", RunboxOpen = "runbox.open",
        ProvidersManage = "providers.manage", UsageView = "usage.view", AuditView = "audit.view", RetentionManage = "retention.manage", OpsHealth = "ops.health",
        SecretsManage = "secrets.manage", CostsManage = "costs.manage";
    public static readonly string[] All = [OrgAdmin, MembersManage, RolesManage, GitServers, ProjectConnect, ProjectSettings, ReviewTrigger, FixScope, FixPublish, RunboxOpen, ProvidersManage, UsageView, AuditView, RetentionManage, OpsHealth, SecretsManage, CostsManage];

    public static readonly Dictionary<string, string[]> Defaults = new()
    {
        [Roles.Owner] = All,
        [Roles.Admin] = All,
        [Roles.ProjectAdmin] = [ProjectConnect, ProjectSettings, ReviewTrigger, FixScope, FixPublish, RunboxOpen, UsageView],
        [Roles.Approver] = [ReviewTrigger, FixScope, FixPublish, RunboxOpen],
        // Repository actions are decided by the user's live Git permission (read/write/admin); the app role only narrows them.
        [Roles.Member] = [ProjectConnect, ProjectSettings, ReviewTrigger, FixScope, FixPublish, RunboxOpen],
        [Roles.Operator] = [OpsHealth, AuditView, UsageView],
        [Roles.Viewer] = [],
    };
}

public sealed class AccessDbContext(DbContextOptions<AccessDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "access";
    public DbSet<Organization> Orgs => Set<Organization>();
    public DbSet<GitServer> GitServers => Set<GitServer>();
    public DbSet<User> Users => Set<User>();
    public DbSet<GitIdentity> Identities => Set<GitIdentity>();
    public DbSet<ManagerAccount> ManagerAccounts => Set<ManagerAccount>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<OAuthState> OAuthStates => Set<OAuthState>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Organization>(e => { e.ToTable("organizations"); e.HasIndex(x => x.Slug).IsUnique(); });
        b.Entity<GitServer>(e => e.ToTable("git_servers"));
        b.Entity<User>(e => e.ToTable("users"));
        b.Entity<GitIdentity>(e => { e.ToTable("git_identities"); e.HasIndex(x => new { x.GitServerId, x.GitUserId }).IsUnique(); e.HasIndex(x => x.UserId); e.Property(x => x.AccessTokenProtected).HasMaxLength(4000); e.Property(x => x.RefreshTokenProtected).HasMaxLength(4000); });
        b.Entity<ManagerAccount>(e => { e.ToTable("manager_accounts"); e.HasIndex(x => x.Username).IsUnique(); });
        b.Entity<Membership>(e => { e.ToTable("memberships"); e.HasKey(x => new { x.OrgId, x.UserId }); });
        b.Entity<RolePermission>(e => { e.ToTable("role_permissions"); e.HasKey(x => new { x.OrgId, x.Role, x.Permission }); });
        b.Entity<Invitation>(e => { e.ToTable("invitations"); e.HasIndex(x => x.TokenHash).IsUnique(); });
        b.Entity<Session>(e => { e.ToTable("sessions"); e.HasIndex(x => x.TokenHash).IsUnique(); });
        b.Entity<OAuthState>(e => { e.ToTable("oauth_states"); e.HasKey(x => x.State); e.Property(x => x.ReturnUrl).HasMaxLength(2000); });
        base.OnModelCreating(b);
    }
}
