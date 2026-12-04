using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Execution;

public sealed class Run
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public Guid? PrId { get; set; }
    public int? PrNumber { get; set; }
    public Guid? ReviewRunId { get; set; }
    public Guid? SolutionId { get; set; }
    public int? DraftVersion { get; set; }
    public string Kind { get; set; } = "verify";
    public string? SnapshotJson { get; set; }
    public Guid? PrivateOwnerId { get; set; }
    public string InputsJson { get; set; } = "[]";
    public string PublicMocksJson { get; set; } = "[]";
    public DateTimeOffset? InputWaitSince { get; set; }
    /// <summary>A failure waiting for a person's choice (<see cref="RetryDecision"/>), or null.</summary>
    public string? DecisionJson { get; set; }
    public string? EffectiveProfileHash { get; set; }
    public string ScenarioIdsJson { get; set; } = "[]";
    /// <summary>Tests the review agent wrote for this run from the pull request's criteria (<see cref="GeneratedScenario"/>), run like configured scenarios.</summary>
    public string GeneratedJson { get; set; } = "[]";
    public string HeadSha { get; set; } = "";
    /// <summary>Label of the code version under test: commit short sha, or draft label (e.g. "A·v2").</summary>
    public string VersionLabel { get; set; } = "";
    public string Status { get; set; } = "Queued"; // Queued Preparing Running Passed Failed Error Cancelled Interrupted
    public string TriggeredBy { get; set; } = "";
    public Guid? JobId { get; set; }
    public string? RunnerId { get; set; }
    public string? Error { get; set; }
    public string ResultsJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

public sealed class RunLog
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public string Source { get; set; } = "system"; // browser | stdout | stderr | http | system
    public string Level { get; set; } = "info";    // debug | info | warn | error
    public string Scenario { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Artifact
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RepoId { get; set; }
    public Guid? RunId { get; set; }
    public Guid? SessionId { get; set; }
    public string Kind { get; set; } = ""; // screenshot | trace | log | console
    public string Name { get; set; } = "";
    public string StorageKey { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string? VisualJson { get; set; }
    public long Size { get; set; }
    public string CommitSha { get; set; } = "";
    public string VersionLabel { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Settings of the managed runner VM, one row ("vm") for the installation: the VM is shared by every organization.</summary>
public sealed class RunnerSetting
{
    public string Key { get; set; } = "vm";
    public int? IdleMinutes { get; set; }
    /// <summary>Workspaces the runner VM runs at once; null = the configured default.</summary>
    public int? MaxSessions { get; set; }
    /// <summary>Times a failed step is tried again after the agent read the failure; null = the configured default (4).</summary>
    public int? MaxRetries { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class RunnerPool
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "server"; // server | local-agent | enterprise
    public string Region { get; set; } = "";
    public int Capacity { get; set; }
    public string Status { get; set; } = "online";
    public string ContractVersion { get; set; } = "runner/v1";
    public DateTimeOffset LastHeartbeat { get; set; }
}

public sealed class RunboxSession
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public Guid OrgId { get; set; }
    public Guid OwnerUserId { get; set; }
    public Guid RepoId { get; set; }
    public Guid? PrId { get; set; }
    public int PrNumber { get; set; }
    public string CommitSha { get; set; } = "";
    public Guid? SolutionId { get; set; }
    public string? SolutionLabel { get; set; }
    /// <summary>The reproduced UI finding this session shows (directly or through one of its solutions).</summary>
    public Guid? FindingId { get; set; }
    public string? FindingCode { get; set; }
    /// <summary><see cref="RunboxDemo"/> of the session ("{}" when none).</summary>
    public string DemoJson { get; set; } = "{}";
    public int? DraftVersion { get; set; }
    public int WorkspaceVersion { get; set; } = 1;
    public string Status { get; set; } = "Starting"; // Starting Ready Restarting Failed Ended
    public string DataMode { get; set; } = "profile";
    public string? EndReason { get; set; }
    public string SettingsJson { get; set; } = "{}";
    public string ToolsJson { get; set; } = "[]";
    public long LastSeq { get; set; }
    public string? RunnerId { get; set; }
    /// <summary>Places to check for this pull request (AI guide), filled once the app is ready.</summary>
    public string GuideJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset LastHeartbeat { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

public sealed class RunboxEvent
{
    public Guid SessionId { get; set; }
    public long Seq { get; set; }
    public string Channel { get; set; } = ""; // chat | activity | env
    public int Version { get; set; }
    public string Type { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class RunboxChange
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public string Code { get; set; } = "";
    public string Kind { get; set; } = "code"; // code | test | mock | fixture | request
    public string Title { get; set; } = "";
    public string ChangesJson { get; set; } = "[]";
    public string? RequestJson { get; set; }
    public string Status { get; set; } = "Proposed"; // Proposed Applied Reverted Discarded
    public string ProposedBy { get; set; } = "agent";
    public int? AppliedVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The Runbox environment of a repository: set up once (AI proposes install/build/start, environment and mocks, then a
/// trial run confirms it), repaired automatically when an environment problem shows up later. The profile itself lives in
/// projects.runtime_profiles; this row keeps its status and history.
/// </summary>
public sealed class RunboxEnvironment
{
    public Guid RepoId { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>none, setting_up, ready, failed (environment could not be fixed), code_error (the repository's code fails).</summary>
    public string Status { get; set; } = "none";
    public int Version { get; set; }
    /// <summary>Attempts and repairs, newest first: {at, kind, ok, step, summary, patch, by}.</summary>
    public string HistoryJson { get; set; } = "[]";
    public string? LogText { get; set; }
    public string? CodeErrorJson { get; set; }
    public DateTimeOffset? SetupStartedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ExecutionDbContext(DbContextOptions<ExecutionDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "execution";
    public DbSet<PersonalRuntimeInput> PersonalInputs => Set<PersonalRuntimeInput>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunLog> Logs => Set<RunLog>();
    public DbSet<Artifact> Artifacts => Set<Artifact>();
    public DbSet<RunnerPool> Pools => Set<RunnerPool>();
    public DbSet<RunnerSetting> RunnerSettings => Set<RunnerSetting>();
    public DbSet<RunboxSession> Sessions => Set<RunboxSession>();
    public DbSet<RunboxEvent> Events => Set<RunboxEvent>();
    public DbSet<RunboxChange> Changes => Set<RunboxChange>();
    public DbSet<RunboxEnvironment> Environments => Set<RunboxEnvironment>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PersonalRuntimeInput>(e => { e.ToTable("personal_runtime_inputs"); e.HasKey(x => new { x.OrgId, x.RepoId, x.UserId, x.Name }); });
        b.Entity<Run>(e => { e.ToTable("runs"); e.Property(x => x.InputsJson).HasColumnType("jsonb"); e.Property(x => x.PublicMocksJson).HasColumnType("jsonb"); e.HasIndex(x => new { x.OrgId, x.CreatedAt }); e.HasIndex(x => x.PrId); });
        b.Entity<RunLog>(e => { e.ToTable("run_logs"); e.Property(x => x.Id).UseIdentityAlwaysColumn(); e.HasIndex(x => new { x.RunId, x.Id }); });
        b.Entity<Artifact>(e => { e.ToTable("artifacts"); e.HasIndex(x => x.RunId); e.HasIndex(x => x.ExpiresAt); });
        b.Entity<RunnerPool>(e => e.ToTable("runner_pools"));
        b.Entity<RunnerSetting>(e => { e.ToTable("runner_settings"); e.HasKey(x => x.Key); });
        b.Entity<RunboxSession>(e => { e.ToTable("runbox_sessions"); e.Property(x => x.Status).IsConcurrencyToken(); e.HasIndex(x => new { x.Status, x.ExpiresAt }); e.HasIndex(x => x.Code).IsUnique(); });
        b.Entity<RunboxEvent>(e => { e.ToTable("runbox_events"); e.HasKey(x => new { x.SessionId, x.Seq }); });
        b.Entity<RunboxChange>(e => { e.ToTable("runbox_changes"); e.HasIndex(x => x.SessionId); });
        b.Entity<RunboxEnvironment>(e => { e.ToTable("runbox_environments"); e.Property(x => x.SetupStartedAt).IsConcurrencyToken(); e.Property(x => x.Status).IsConcurrencyToken(); e.HasKey(x => x.RepoId); e.Property(x => x.LogText).HasColumnType("text"); });
        base.OnModelCreating(b);
    }
}
