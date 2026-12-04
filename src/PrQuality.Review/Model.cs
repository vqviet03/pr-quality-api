using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Review;

public static class CriterionStatus
{
    public const string Passed = "passed", Failed = "failed", Unverified = "unverified", NeedsClarification = "needs_clarification", Stale = "stale";
}

public sealed class ReviewRun
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public Guid PrId { get; set; }
    public int PrNumber { get; set; }
    public string HeadSha { get; set; } = "";
    public string? BaseSha { get; set; }
    public int? DiffFilesTotal { get; set; }
    public int? DiffFilesLoaded { get; set; }
    public int DescVersion { get; set; }
    public string Trigger { get; set; } = "";
    public string Actor { get; set; } = "";
    /// <summary>Queued Reading Reviewing WaitingCi Verifying WaitingQuota Publishing Completed Failed Stale Cancelled</summary>
    public string Status { get; set; } = "Queued";
    public string? StatusDetail { get; set; }
    public Guid? JobId { get; set; }
    public Guid? VerificationRunId { get; set; }
    public Guid? ReusedFromRunId { get; set; }
    public string? Summary { get; set; }
    public string? TestGuide { get; set; }
    public string PlanJson { get; set; } = "[]";
    public string AgentRunsJson { get; set; } = "[]";
    public string? PublishedUrl { get; set; }
    /// <summary>Screenshots of the screens this review or scan touched (<see cref="ReviewScreen"/>), taken on the app's mock data.</summary>
    public string ScreensJson { get; set; } = "[]";
    /// <summary>Full repository scan: source files in scope, and how many of them were read (or kept unchanged) so far.</summary>
    public int? FilesTotal { get; set; }
    public int? FilesRead { get; set; }
    /// <summary>Full repository scan: files whose earlier findings were kept because they did not change.</summary>
    public int? FilesUnchanged { get; set; }
    /// <summary>Scan: running the app to check its findings (waiting for the environment, running, the outcome).</summary>
    public string? VerificationDetail { get; set; }
    /// <summary>Scan: the app check is still going (waiting for the environment or running).</summary>
    public bool Verifying { get; set; }
    /// <summary>What the security pass covered (<see cref="SecurityReport"/>); null when it did not run.</summary>
    public string? SecurityJson { get; set; }
    public string? PublishMarker { get; set; }
    public bool PublishFellBack { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public bool IsStale(PrQuality.Projects.PullRequest pr) =>
        Status == "Stale" || HeadSha != pr.HeadSha ||
        (Trigger != "repo_scan" && (DescVersion != pr.DescVersion || (BaseSha is not null && BaseSha != pr.BaseSha)));
}

public sealed class Requirement
{
    public Guid Id { get; set; }
    public Guid ReviewRunId { get; set; }
    public Guid PrId { get; set; }
    public string Code { get; set; } = "";
    public string Text { get; set; } = "";
    public string TextHash { get; set; } = "";
    /// <summary>requirement | author_claim | system_evidence</summary>
    public string Kind { get; set; } = "requirement";
    public string Source { get; set; } = "description";
    public string Status { get; set; } = CriterionStatus.Unverified;
    public string? Rationale { get; set; }
    public string EvidenceJson { get; set; } = "[]";
    public string SourcesJson { get; set; } = "[]";
    public bool Reused { get; set; }
    public int Order { get; set; }
}

public sealed class Finding
{
    public Guid Id { get; set; }
    public Guid ReviewRunId { get; set; }
    public Guid PrId { get; set; }
    public Guid RepoId { get; set; }
    public string Code { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? Condition { get; set; }
    public string? Impact { get; set; }
    /// <summary>critical | high | medium | low | info — independent from verification state.</summary>
    public string Severity { get; set; } = "medium";
    /// <summary>verified | unverified | needs_clarification — how strongly the finding is backed by evidence.</summary>
    public string Verification { get; set; } = "unverified";
    /// <summary><see cref="FindingStatus"/>: open | acknowledged | fixing | awaiting_review | resolved | ignored.</summary>
    public string Status { get; set; } = "open";
    /// <summary>Why it was ignored (<see cref="FindingStatus.IgnoreReasons"/>) and the person's note.</summary>
    public string? IgnoreReason { get; set; }
    public string? StatusNote { get; set; }
    /// <summary>Who last changed the status by hand, and when.</summary>
    public Guid? StatusBy { get; set; }
    public DateTimeOffset? StatusAt { get; set; }
    public string? FilePath { get; set; }
    public int? Line { get; set; }
    public int? EndLine { get; set; }
    public string CommitSha { get; set; } = "";
    public Guid? RequirementId { get; set; }
    public string Category { get; set; } = "functional";
    public string EvidenceJson { get; set; } = "[]";
    public string SourcesJson { get; set; } = "[]";
    public string Fingerprint { get; set; } = "";
    public string? GitCommentId { get; set; }
    public string? GitCommentUrl { get; set; }
    /// <summary>Security details (<see cref="SecurityDetail"/>): CWE, source-to-sink trace, attack, fix, confidence; null for other findings.</summary>
    public string? SecurityJson { get; set; }
    /// <summary>ai | clone | runtime | rule: how the finding was found (decides how a later review tells whether it is fixed).</summary>
    public string Origin { get; set; } = "ai";
    /// <summary>Commit at which a later review found the code fixed.</summary>
    public string? ResolvedSha { get; set; }
    /// <summary>review | user | git: who resolved it (a later review, a person in the portal, a person on Git).</summary>
    public string? ResolvedBy { get; set; }
    /// <summary>The Git comment is an inline review comment, i.e. a thread that can be resolved on Git.</summary>
    public bool GitInline { get; set; }
    /// <summary>open | resolved: state last set on the Git thread (null: never set).</summary>
    public string? GitThreadState { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One change of a finding's status: who, from what to what, why.</summary>
public sealed class FindingStatusChange
{
    public Guid Id { get; set; }
    public Guid PrId { get; set; }
    public string Code { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string? Reason { get; set; }
    public string? Note { get; set; }
    /// <summary>user | review | git | solution</summary>
    public string ByKind { get; set; } = "user";
    public Guid? ByUser { get; set; }
    public string? ByName { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// How far a finding has been dealt with. Active ones show in the default ("unresolved") list; resolved and ignored ones only
/// under their own filter or "all". An ignored finding is not raised again by later reviews nor posted on Git.
/// </summary>
public static class FindingStatus
{
    public const string Open = "open", Acknowledged = "acknowledged", Fixing = "fixing", AwaitingReview = "awaiting_review", Resolved = "resolved", Ignored = "ignored";
    public static readonly string[] All = [Open, Acknowledged, Fixing, AwaitingReview, Resolved, Ignored];
    public static readonly string[] Active = [Open, Acknowledged, Fixing, AwaitingReview];
    public static readonly string[] IgnoreReasons = ["not_a_bug", "accepted_risk", "wont_fix", "duplicate"];
    public static bool IsActive(string s) => Active.Contains(s);
    public static bool IsClosed(string s) => s is Resolved or Ignored;
}

public sealed class AgentMessage
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string ScopeType { get; set; } = ""; // finding | ask
    public Guid? ScopeId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = "user"; // user | agent
    public string Text { get; set; } = "";
    public string SourcesJson { get; set; } = "[]";
    public string? Kind { get; set; } // conclusion | hypothesis | request_change
    /// <summary>answering | done | failed — agent replies are written in the background.</summary>
    public string Status { get; set; } = "done";
    public bool RequestChange { get; set; }
    public Guid? RepoId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Notification
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Link { get; set; } = "";
    public string Severity { get; set; } = "info";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NotificationRead
{
    public Guid UserId { get; set; }
    public Guid NotificationId { get; set; }
}

/// <summary>A source file a full repository scan read: its content hash and what it was read for, so the next scan reads only changed files.</summary>
public sealed class ScanFile
{
    public Guid RepoId { get; set; }
    public string Path { get; set; } = "";
    public string ContentHash { get; set; } = "";
    /// <summary>Branch and focus areas the file was read for: a different one reads it again.</summary>
    public string ScopeKey { get; set; } = "";
    /// <summary>The scan run that read it (its findings are carried while the file stays the same).</summary>
    public Guid RunId { get; set; }
    public DateTimeOffset ScannedAt { get; set; }
}

public sealed class ReviewDbContext(DbContextOptions<ReviewDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "review";
    public DbSet<ReviewRun> Runs => Set<ReviewRun>();
    public DbSet<Requirement> Requirements => Set<Requirement>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<Explanation> Explanations => Set<Explanation>();
    public DbSet<FindingStatusChange> StatusChanges => Set<FindingStatusChange>();
    public DbSet<AgentMessage> Messages => Set<AgentMessage>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationRead> Reads => Set<NotificationRead>();
    public DbSet<ScanFile> ScanFiles => Set<ScanFile>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ReviewRun>(e => { e.ToTable("review_runs"); e.HasIndex(x => new { x.PrId, x.CreatedAt }); e.Property(x => x.TestGuide).HasMaxLength(8000); e.Property(x => x.StatusDetail).HasMaxLength(2000); });
        b.Entity<Requirement>(e => { e.ToTable("requirements"); e.HasIndex(x => x.ReviewRunId); e.Property(x => x.Text).HasMaxLength(2000); e.Property(x => x.Rationale).HasMaxLength(4000); });
        b.Entity<Finding>(e => { e.ToTable("findings"); e.HasIndex(x => x.PrId); e.HasIndex(x => x.ReviewRunId); e.Property(x => x.Condition).HasMaxLength(4000); e.Property(x => x.Impact).HasMaxLength(4000); e.Property(x => x.GitCommentUrl).HasMaxLength(2000); });
        b.Entity<FindingStatusChange>(e => { e.ToTable("finding_status_changes"); e.HasIndex(x => new { x.PrId, x.Code }); e.Property(x => x.Note).HasMaxLength(2000); });
        b.Entity<AgentMessage>(e => { e.ToTable("agent_messages"); e.HasIndex(x => new { x.ScopeType, x.ScopeId }); });
        b.Entity<Notification>(e => { e.ToTable("notifications"); e.HasIndex(x => new { x.OrgId, x.CreatedAt }); e.Property(x => x.Link).HasMaxLength(2000); });
        b.Entity<NotificationRead>(e => { e.ToTable("notification_reads"); e.HasKey(x => new { x.UserId, x.NotificationId }); });
        b.Entity<Explanation>(e => { e.ToTable("explanations"); e.HasIndex(x => new { x.SubjectKind, x.SubjectId, x.Version }).IsUnique(); e.Property(x => x.Error).HasMaxLength(1000); });
        b.Entity<ScanFile>(e => { e.ToTable("scan_files"); e.HasKey(x => new { x.RepoId, x.Path }); });
        base.OnModelCreating(b);
    }
}
