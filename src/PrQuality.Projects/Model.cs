using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Projects;

public sealed class Repository
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid GitServerId { get; set; }
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";
    public string DefaultBranch { get; set; } = "main";
    /// <summary>review | check | comment | none — what is posted back to Git when a review completes.</summary>
    public string PostPolicy { get; set; } = "review";
    public bool InlineComments { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public bool WebhookInstalled { get; set; }
    public Guid ConnectedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    /// <summary>Full repository scan: manual (only when someone presses the button) | daily | weekly.</summary>
    public string ScanSchedule { get; set; } = "manual";
    /// <summary>Hour (0-23) in <see cref="ScanTimeZone"/>; weekday 0 = Sunday … 6 = Saturday for weekly scans.</summary>
    public int ScanHour { get; set; } = 2;
    public int ScanWeekday { get; set; } = 1;
    public string ScanTimeZone { get; set; } = "Asia/Ho_Chi_Minh";
    /// <summary>Default <see cref="ScanOptions"/> (used by scheduled scans and pre-filled before a manual one).</summary>
    public string ScanOptionsJson { get; set; } = "{}";
    public string FullName => $"{Owner}/{Name}";
}

public sealed class Trigger
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Name { get; set; } = "";
    public string EventsJson { get; set; } = "[\"opened\",\"synchronize\",\"edited\",\"manual\"]";
    public string BranchesJson { get; set; } = "[\"*\"]";
    public string PathsJson { get; set; } = "[]";
    public string LabelsJson { get; set; } = "[]";
    public bool CancelOnNewCommit { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed class CheckScenario
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "playwright"; // build | test | playwright | http
    public string? Command { get; set; }
    public string ConfigJson { get; set; } = "{}";
    public string CriteriaTagsJson { get; set; } = "[]";
    public bool Required { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

/// <summary>Runner profile: what tools a repo exposes in Runbox and how to start/check the app. No secrets here.</summary>
public sealed class RuntimeProfile
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Name { get; set; } = "default";
    public string ToolsJson { get; set; } = "[\"web\",\"terminal\",\"http\"]";
    public string ConfigJson { get; set; } = "{}";
    public bool Enabled { get; set; } = true;
}

/// <summary>A role in one repository: a named set of <see cref="RepoActions"/>. Built-in roles can be edited but not deleted.</summary>
/// <summary>
/// The organization's template of a built-in repository role (or "custom": what custom roles may hold). Set by the owner:
/// new repositories start from it, and locked actions stay as the template says in every repository.
/// </summary>
public sealed class ProjectRoleTemplate
{
    public Guid OrgId { get; set; }
    /// <summary>viewer | developer | approver | admin | custom</summary>
    public string Builtin { get; set; } = "";
    public string ActionsJson { get; set; } = "[]";
    public string LockedJson { get; set; } = "[]";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RepoRole
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string ActionsJson { get; set; } = "[]";
    /// <summary>viewer | developer | approver | admin for built-in roles; null for custom ones.</summary>
    public string? Builtin { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A group of organization members in one repository, to give a role to several people at once.</summary>
public sealed class RepoGroup
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Name { get; set; } = "";
    public string MembersJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Gives a role to a user or a group in one repository.</summary>
public sealed class RepoRoleAssignment
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public Guid RoleId { get; set; }
    /// <summary>user | group</summary>
    public string SubjectKind { get; set; } = "user";
    public Guid SubjectId { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class PullRequest
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public Guid OrgId { get; set; }
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string AuthorGitId { get; set; } = "";
    public string AuthorLogin { get; set; } = "";
    public string? AuthorName { get; set; }
    public string HeadBranch { get; set; } = "";
    public string BaseBranch { get; set; } = "";
    public string HeadSha { get; set; } = "";
    public string BaseSha { get; set; } = "";
    /// <summary>open | closed | merged, as on the Git server.</summary>
    public string State { get; set; } = "open";
    public bool Draft { get; set; }
    /// <summary>pull: a pull request on Git. repo_scan: the whole default branch, scanned when the project is added (Number 0).</summary>
    public string Kind { get; set; } = "pull";
    /// <summary>False once someone removes the pull request from the tracked list: no automatic reviews until it is added again.</summary>
    public bool Tracked { get; set; } = true;
    public string LabelsJson { get; set; } = "[]";
    public string HtmlUrl { get; set; } = "";
    public int DescVersion { get; set; } = 1;
    public string DescHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset SyncedAt { get; set; }
}

public sealed class PrRevision
{
    public Guid Id { get; set; }
    public Guid PrId { get; set; }
    public string Kind { get; set; } = ""; // opened | commit | description
    public string HeadSha { get; set; } = "";
    public int DescVersion { get; set; }
    public string DescHash { get; set; } = "";
    public string? Body { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class WebhookDelivery
{
    public Guid GitServerId { get; set; }
    public string DeliveryId { get; set; } = "";
    public string Event { get; set; } = "";
    public string? Action { get; set; }
    public string? RepoFullName { get; set; }
    public string Outcome { get; set; } = "received";
    public string? Detail { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class TriggerRun
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public Guid? PrId { get; set; }
    public int? PrNumber { get; set; }
    public string Event { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Outcome { get; set; } = ""; // queued | skipped
    public string? Reason { get; set; }
    public Guid? JobId { get; set; }
    public string? HeadSha { get; set; }
    public string? DeliveryId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ProjectMap
{
    public Guid Id { get; set; }
    public Guid RepoId { get; set; }
    public string Branch { get; set; } = "";
    public string CommitSha { get; set; } = "";
    public string Status { get; set; } = "Queued"; // Queued | Indexing | Ready | Failed
    public string? Error { get; set; }
    public string ContentJson { get; set; } = "{}";
    public string ChangedPathsJson { get; set; } = "[]";
    public Guid? AgentRunId { get; set; }
    public Guid? JobId { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class ProjectsDbContext(DbContextOptions<ProjectsDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "projects";
    public DbSet<Repository> Repos => Set<Repository>();
    public DbSet<Trigger> Triggers => Set<Trigger>();
    public DbSet<CheckScenario> Scenarios => Set<CheckScenario>();
    public DbSet<RuntimeProfile> Runtimes => Set<RuntimeProfile>();
    public DbSet<PullRequest> Pulls => Set<PullRequest>();
    public DbSet<PrRevision> Revisions => Set<PrRevision>();
    public DbSet<WebhookDelivery> Deliveries => Set<WebhookDelivery>();
    public DbSet<TriggerRun> TriggerRuns => Set<TriggerRun>();
    public DbSet<ProjectMap> Maps => Set<ProjectMap>();
    public DbSet<Code.CodeIndexState> CodeIndexes => Set<Code.CodeIndexState>();
    public DbSet<Code.CodeFile> CodeFiles => Set<Code.CodeFile>();
    public DbSet<Code.CodeFingerprint> CodeFingerprints => Set<Code.CodeFingerprint>();
    public DbSet<Code.CodeSymbol> CodeSymbols => Set<Code.CodeSymbol>();
    public DbSet<Code.CodeRef> CodeRefs => Set<Code.CodeRef>();
    public DbSet<RepoRole> RepoRoles => Set<RepoRole>();
    public DbSet<ProjectRoleTemplate> ProjectRoleTemplates => Set<ProjectRoleTemplate>();
    public DbSet<RepoGroup> RepoGroups => Set<RepoGroup>();
    public DbSet<RepoRoleAssignment> RoleAssignments => Set<RepoRoleAssignment>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Repository>(e => { e.ToTable("repositories"); e.HasIndex(x => new { x.GitServerId, x.Owner, x.Name }).IsUnique(); e.Ignore(x => x.FullName); });
        b.Entity<Trigger>(e => e.ToTable("triggers"));
        b.Entity<CheckScenario>(e => e.ToTable("check_scenarios"));
        b.Entity<RuntimeProfile>(e => e.ToTable("runtime_profiles"));
        b.Entity<RepoRole>(e => { e.ToTable("repo_roles"); e.HasIndex(x => new { x.RepoId, x.Name }).IsUnique(); });
        b.Entity<ProjectRoleTemplate>(e => { e.ToTable("project_role_templates"); e.HasKey(x => new { x.OrgId, x.Builtin }); });
        b.Entity<RepoGroup>(e => { e.ToTable("repo_groups"); e.HasIndex(x => new { x.RepoId, x.Name }).IsUnique(); });
        b.Entity<RepoRoleAssignment>(e => { e.ToTable("repo_role_assignments"); e.HasIndex(x => new { x.RepoId, x.SubjectKind, x.SubjectId, x.RoleId }).IsUnique(); });
        b.Entity<PullRequest>(e => { e.ToTable("pull_requests"); e.HasIndex(x => new { x.RepoId, x.Number }).IsUnique(); e.HasIndex(x => new { x.OrgId, x.UpdatedAt }); });
        b.Entity<PrRevision>(e => { e.ToTable("pr_revisions"); e.HasIndex(x => x.PrId); });
        b.Entity<WebhookDelivery>(e => { e.ToTable("webhook_deliveries"); e.HasKey(x => new { x.GitServerId, x.DeliveryId }); });
        b.Entity<TriggerRun>(e => { e.ToTable("trigger_runs"); e.HasIndex(x => new { x.RepoId, x.CreatedAt }); });
        b.Entity<ProjectMap>(e => { e.ToTable("project_maps"); e.HasIndex(x => new { x.RepoId, x.CreatedAt }); });
        b.Entity<Code.CodeIndexState>(e => { e.ToTable("code_indexes"); e.HasKey(x => x.RepoId); });
        b.Entity<Code.CodeFile>(e => { e.ToTable("code_files"); e.HasKey(x => new { x.RepoId, x.Path }); });
        b.Entity<Code.CodeFingerprint>(e => { e.ToTable("code_fingerprints"); e.HasIndex(x => new { x.RepoId, x.Hash }); e.HasIndex(x => new { x.RepoId, x.Path }); });
        b.Entity<Code.CodeSymbol>(e => { e.ToTable("code_symbols"); e.HasIndex(x => new { x.RepoId, x.Name }); e.HasIndex(x => new { x.RepoId, x.Path }); });
        b.Entity<Code.CodeRef>(e => { e.ToTable("code_refs"); e.HasKey(x => new { x.RepoId, x.NameHash, x.Path }); e.HasIndex(x => new { x.RepoId, x.Path }); });
        base.OnModelCreating(b);
    }
}
