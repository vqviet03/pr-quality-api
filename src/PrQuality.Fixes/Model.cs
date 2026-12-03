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
    /// <summary>Who asked for this option; <see cref="Guid.Empty"/> for an AI suggestion nobody asked for.</summary>
    public Guid CreatedBy { get; set; }
    /// <summary>When the current proposal started (creation or retry); an older "Proposing" one was interrupted.</summary>
    public DateTimeOffset? ProposingSince { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set when a developer accepts the option; only accepted options can be written to Git.</summary>
    public Guid? AcceptedBy { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    /// <summary>fix | no_change | needs_clarification (the AI's decision); null for options made before the contract.</summary>
    public string? Decision { get; set; }
    /// <summary>Why the code is wrong (fix), as the AI wrote it.</summary>
    public string? Cause { get; set; }
    /// <summary>The change, step by step, and how to test it (lists of short sentences).</summary>
    public string StepsJson { get; set; } = "[]";
    public string TestingJson { get; set; } = "[]";
    /// <summary>Git texts proposed by the AI and editable before writing: <see cref="GitTexts"/>.</summary>
    public string GitJson { get; set; } = "{}";
}

/// <summary>What is written to Git: new branch name (for a new PR), commit message, PR title and body.</summary>
public sealed record GitTexts(string? Branch, string? CommitMessage, string? PrTitle, string? PrBody);

/// <summary>Discussion on a solution, visible to everyone who can read the repository. Events (accepted, written…) are kept here too.</summary>
public sealed class SolutionComment
{
    public Guid Id { get; set; }
    public Guid SolutionId { get; set; }
    /// <summary>null for system events and AI notes.</summary>
    public Guid? UserId { get; set; }
    public string AuthorName { get; set; } = "";
    /// <summary>comment | event</summary>
    public string Kind { get; set; } = "comment";
    public string Body { get; set; } = "";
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
    public string Action { get; set; } = "commit"; // commit | amend | new_branch_pr
    /// <summary>The Git texts approved with this write (<see cref="GitTexts"/>).</summary>
    public string TextsJson { get; set; } = "{}";
    public string BaseSha { get; set; } = "";
    public string TargetBranch { get; set; } = "";
    public string PatchHash { get; set; } = "";
    public int DraftVersion { get; set; }
    public Guid? CheckId { get; set; }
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

/// <summary>
/// The agent's check of a solution, in place of a tester: what the change can affect (impacts), the tests it wrote for them,
/// the runs on the old code and on the solution, its verdict per impact (screenshots included), and its own fixes, up to
/// <see cref="SolutionCheck.MaxRounds"/> rounds. A person then approves the result.
/// </summary>
public sealed class SolutionCheck
{
    public const int MaxRounds = 3;
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid SolutionId { get; set; }
    /// <summary>The draft version being checked (the agent's fixes add versions).</summary>
    public int DraftVersion { get; set; }
    public int Round { get; set; } = 1;
    /// <summary>env | plan | run | judge | fix | done</summary>
    public string Stage { get; set; } = "env";
    public bool HasRuntimeEvidence { get; set; }
    /// <summary>Running Passed Failed Unverified NotReproduced Stopped</summary>
    public string Status { get; set; } = "Running";
    public string? Summary { get; set; }
    /// <summary>Why the app could not be run (the check then judges from the code alone).</summary>
    public string? EnvNote { get; set; }
    /// <summary>[{id, kind: ui|api|command|logic, target, why, status: pending|pass|fail, note, before, after}] (<see cref="CheckImpact"/>).</summary>
    public string ImpactsJson { get; set; } = "[]";
    /// <summary>The tests written for the impacts (GeneratedTest records).</summary>
    public string TestsJson { get; set; } = "[]";
    public Guid? BeforeRunId { get; set; }
    public Guid? AfterRunId { get; set; }
    /// <summary>How many times the agent tried to reproduce the problem on the old code (up to <see cref="MaxReproAttempts"/>).</summary>
    public int ReproAttempts { get; set; }
    public const int MaxReproAttempts = 3;
    /// <summary>What the agent did, step by step, with a short caption for each (shown live): [{at, kind, text, caption}].</summary>
    public string LogJson { get; set; } = "[]";
    public Guid StartedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>The person who approved the result (or the starter, when they trust the AI with these steps).</summary>
    public Guid? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public bool ApprovedByTrust { get; set; }
    /// <summary>Latent problems the agent found when asked to look the solution over again before writing to Git: [{title, detail, path, line, severity}].</summary>
    public string? LatentJson { get; set; }
}

/// <summary>
/// A part of the app the change can affect. Reproduce marks where the original problem shows: its tests must fail on the old
/// code with <see cref="Data"/> (showing <see cref="Symptom"/>) and pass on the fix (showing <see cref="Expected"/>); the
/// others guard against regressions and must pass on both. BeforeNote/AfterNote say what each version actually did.
/// </summary>
public sealed record CheckImpact(string Id, string Kind, string Target, string Why, string Status = "pending", string? Note = null, CheckEvidence? Before = null, CheckEvidence? After = null,
    bool Reproduce = false, string? Data = null, string? Symptom = null, string? Expected = null, string? BeforeNote = null, string? AfterNote = null);
public sealed record CheckEvidence(Guid RunId, string Status, List<Guid> ArtifactIds, string? Error, List<PrQuality.Execution.VisualEvidence>? Visual = null);
public sealed record CheckLogEntry(DateTimeOffset At, string Kind, string Text, string? Caption = null);

/// <summary>A user's own settings for solutions: TrustAi lets the agent go on without stopping at each step until the final confirmation.</summary>
public sealed class FixUserSettings
{
    public Guid UserId { get; set; }
    public bool TrustAi { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class FixesDbContext(DbContextOptions<FixesDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "fixes";
    public DbSet<Solution> Solutions => Set<Solution>();
    public DbSet<Draft> Drafts => Set<Draft>();
    public DbSet<ScopeApproval> ScopeApprovals => Set<ScopeApproval>();
    public DbSet<PublishApproval> PublishApprovals => Set<PublishApproval>();
    public DbSet<GitOperation> Operations => Set<GitOperation>();
    public DbSet<SolutionComment> Comments => Set<SolutionComment>();
    public DbSet<SolutionCheck> Checks => Set<SolutionCheck>();
    public DbSet<FixUserSettings> UserSettings => Set<FixUserSettings>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Solution>(e => { e.ToTable("solutions"); e.HasIndex(x => new { x.FindingId, x.Label }).IsUnique(); e.Property(x => x.Instruction).HasMaxLength(4000); e.Property(x => x.CurrentVersion).IsConcurrencyToken(); });
        b.Entity<Draft>(e => { e.ToTable("drafts"); e.HasIndex(x => new { x.SolutionId, x.Version }).IsUnique(); });
        b.Entity<ScopeApproval>(e => e.ToTable("scope_approvals"));
        b.Entity<SolutionComment>(e => { e.ToTable("solution_comments"); e.HasIndex(x => new { x.SolutionId, x.CreatedAt }); });
        b.Entity<PublishApproval>(e => e.ToTable("publish_approvals"));
        b.Entity<SolutionCheck>(e => { e.ToTable("solution_checks"); e.Property(x => x.Status).IsConcurrencyToken(); e.HasIndex(x => new { x.SolutionId, x.CreatedAt }); });
        b.Entity<FixUserSettings>(e => { e.ToTable("user_settings"); e.HasKey(x => x.UserId); });
        b.Entity<GitOperation>(e => { e.ToTable("git_operations"); e.HasIndex(x => x.ApprovalId).IsUnique(); e.Property(x => x.ResultUrl).HasMaxLength(2000); e.Property(x => x.Error).HasMaxLength(2000); });
        base.OnModelCreating(b);
    }
}
