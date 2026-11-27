using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Fixes;

public sealed class Solution
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public Guid PrId { get; set; }
    public Guid FindingId { get; set; }
    public string Label { get; set; } = "A";
    public string Title { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string ScopeJson { get; set; } = "[]";
    public string AcceptanceJson { get; set; } = "[]";
    public string? Instruction { get; set; }
    public bool Recommended { get; set; }
    /// <summary>Proposed ScopeApproved Drafting Drafted Verifying Verified VerifyFailed ReadyToPublish Published NeedsRecheck</summary>
    public string Status { get; set; } = "Proposed";
    public string BaseSha { get; set; } = "";
    public int CurrentVersion { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Draft
{
    public Guid Id { get; set; }
    public Guid SolutionId { get; set; }
    public int Version { get; set; }
    public string BaseSha { get; set; } = "";
    public string ChangesJson { get; set; } = "[]";
    public string PatchText { get; set; } = "";
    public string PatchHash { get; set; } = "";
    public string Origin { get; set; } = "agent"; // agent | runbox | rebase
    public Guid? VerificationRunId { get; set; }
    public Guid? BeforeRunId { get; set; }
    public string? VerificationStatus { get; set; }
    public string? VerificationSummaryJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Step 1: what the fix agent may touch in the workspace.</summary>
public sealed class ScopeApproval
{
    public Guid Id { get; set; }
    public Guid SolutionId { get; set; }
    public string PathsJson { get; set; } = "[]";
    public int MaxIterations { get; set; } = 3;
    public Guid ApprovedBy { get; set; }
    public DateTimeOffset ApprovedAt { get; set; }
}

/// <summary>Step 3: binds the Git write to repo, base commit, target branch, patch hash and approver.</summary>
public sealed class PublishApproval
{
    public Guid Id { get; set; }
    public Guid SolutionId { get; set; }
    public Guid RepoId { get; set; }
    public string Action { get; set; } = "commit"; // commit | amend | draft_pr
    public string BaseSha { get; set; } = "";
    public string TargetBranch { get; set; } = "";
    public string PatchHash { get; set; } = "";
    public int DraftVersion { get; set; }
    public Guid ApprovedBy { get; set; }
    public DateTimeOffset ApprovedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? InvalidatedAt { get; set; }
    public string? InvalidReason { get; set; }
}

public sealed class GitOperation
{
    public Guid Id { get; set; }
    public Guid ApprovalId { get; set; }
    public Guid SolutionId { get; set; }
    public Guid RepoId { get; set; }
    public string Action { get; set; } = "";
    public string Marker { get; set; } = "";
    public string Status { get; set; } = "Pending"; // Pending Done Failed
    public string? ResultSha { get; set; }
    public string? ResultUrl { get; set; }
    public int? PullNumber { get; set; }
    public string? Error { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class FixesDbContext(DbContextOptions<FixesDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "fixes";
    public DbSet<Solution> Solutions => Set<Solution>();
    public DbSet<Draft> Drafts => Set<Draft>();
    public DbSet<ScopeApproval> ScopeApprovals => Set<ScopeApproval>();
    public DbSet<PublishApproval> PublishApprovals => Set<PublishApproval>();
    public DbSet<GitOperation> Operations => Set<GitOperation>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Solution>(e => { e.ToTable("solutions"); e.HasIndex(x => new { x.FindingId, x.Label }).IsUnique(); e.Property(x => x.Rationale).HasMaxLength(4000); e.Property(x => x.Instruction).HasMaxLength(4000); });
        b.Entity<Draft>(e => { e.ToTable("drafts"); e.HasIndex(x => new { x.SolutionId, x.Version }).IsUnique(); });
        b.Entity<ScopeApproval>(e => e.ToTable("scope_approvals"));
        b.Entity<PublishApproval>(e => e.ToTable("publish_approvals"));
        b.Entity<GitOperation>(e => { e.ToTable("git_operations"); e.HasIndex(x => x.ApprovalId).IsUnique(); e.Property(x => x.ResultUrl).HasMaxLength(2000); e.Property(x => x.Error).HasMaxLength(2000); });
        base.OnModelCreating(b);
    }
}
