using Microsoft.EntityFrameworkCore;
using PrQuality.Shared.Data;

namespace PrQuality.Costs;

public static class CostProviders
{
    public const string Anthropic = "anthropic", Vercel = "vercel", Neon = "neon", Gcp = "gcp", GitHub = "github";
    /// <summary>The app's own AI ledger (agent runs): always present, needs no connection.</summary>
    public const string App = "app";
    public static readonly string[] All = [Anthropic, Vercel, Neon, Gcp, GitHub];
}

/// <summary>A connected service account (Anthropic organization, Vercel team, Neon account, Google Cloud billing export, GitHub account).</summary>
public sealed class CostConnection
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Provider { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Name of the credential in the portal secret store (encrypted, never returned). Null: none needed (e.g. GCP via the VM's service account).</summary>
    public string? SecretRef { get; set; }
    /// <summary>Provider settings that are not secret (team id, billing table, account name...).</summary>
    public string SettingsJson { get; set; } = "{}";
    public bool Enabled { get; set; } = true;
    public int SyncIntervalHours { get; set; } = 12;
    public int BackfillDays { get; set; } = 30;
    public decimal? MonthlyBudgetUsd { get; set; }
    public int AlertPercent { get; set; } = 80;
    /// <summary>pending, syncing, ok, warning, error.</summary>
    public string Status { get; set; } = "pending";
    public string? LastError { get; set; }
    /// <summary>Non-fatal problems of the last sync (a permission missing for one optional part).</summary>
    public string WarningsJson { get; set; } = "[]";
    /// <summary>What the account is (organization name, team, billing account), filled by the connection test.</summary>
    public string AccountJson { get; set; } = "{}";
    /// <summary>Provider state carried between syncs (e.g. Neon period-to-date counters for daily deltas).</summary>
    public string StateJson { get; set; } = "{}";
    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? NextSyncAt { get; set; }
    public DateOnly? DataFrom { get; set; }
    public DateOnly? DataTo { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Money charged (or credited) for one day, service and resource, as the provider reports it.</summary>
public sealed class CostLine
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Provider { get; set; } = "";
    public DateOnly Day { get; set; }
    public string Service { get; set; } = "";
    public string Sku { get; set; } = "";
    public string? ResourceType { get; set; }
    public string? ResourceId { get; set; }
    public string? ResourceName { get; set; }
    public string? Model { get; set; }
    public string? Region { get; set; }
    public decimal Quantity { get; set; }
    public string? Unit { get; set; }
    /// <summary>Charged before discounts and free-tier credits.</summary>
    public decimal GrossUsd { get; set; }
    /// <summary>Discounts and credits (free tier, promotions), as a positive amount.</summary>
    public decimal CreditsUsd { get; set; }
    /// <summary>What is billed: gross minus credits.</summary>
    public decimal CostUsd { get; set; }
    public string Currency { get; set; } = "USD";
    public decimal CostOriginal { get; set; }
    public string DimensionsJson { get; set; } = "{}";
}

/// <summary>Measured consumption (tokens, minutes, compute hours, bytes) for an hour or a day.</summary>
public sealed class UsageLine
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Provider { get; set; } = "";
    public DateTimeOffset BucketStart { get; set; }
    /// <summary>hour or day.</summary>
    public string Granularity { get; set; } = "day";
    public string Metric { get; set; } = "";
    public string Unit { get; set; } = "";
    public decimal Value { get; set; }
    public string? Service { get; set; }
    public string? ResourceType { get; set; }
    public string? ResourceId { get; set; }
    public string? ResourceName { get; set; }
    public string? Model { get; set; }
    public string DimensionsJson { get; set; } = "{}";
}

/// <summary>Where an account is used: API keys, workspaces, projects, databases, repositories, services.</summary>
public sealed class CostResource
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Provider { get; set; } = "";
    public string Kind { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Status { get; set; }
    public string? Url { get; set; }
    public string? Parent { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>Individual uses reported by a service: deployments, workflow runs, database operations, Claude Code sessions per day.</summary>
public sealed class CostActivity
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Provider { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public DateTimeOffset OccurredAt { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string? ResourceName { get; set; }
    public string? Actor { get; set; }
    public string? Status { get; set; }
    public long? DurationMs { get; set; }
    public decimal? CostUsd { get; set; }
    public string? Url { get; set; }
    public string DetailsJson { get; set; } = "{}";
}

public sealed class CostSyncRun
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Trigger { get; set; } = "schedule";
    public string Status { get; set; } = "running";
    public DateOnly RangeFrom { get; set; }
    public DateOnly RangeTo { get; set; }
    public int CostLines { get; set; }
    public int UsageLines { get; set; }
    public int Resources { get; set; }
    public int Activities { get; set; }
    public string WarningsJson { get; set; } = "[]";
    public string? Error { get; set; }
    public Guid? RequestedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>A budget threshold crossed in a month (written once per connection, month and threshold).</summary>
public sealed class CostAlert
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ConnectionId { get; set; }
    public string Month { get; set; } = "";
    public int Percent { get; set; }
    public decimal BudgetUsd { get; set; }
    public decimal SpentUsd { get; set; }
    public decimal? ForecastUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? AcknowledgedBy { get; set; }
}

public sealed class CostsDbContext(DbContextOptions<CostsDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "costs";
    public DbSet<CostConnection> Connections => Set<CostConnection>();
    public DbSet<CostLine> Lines => Set<CostLine>();
    public DbSet<UsageLine> Usage => Set<UsageLine>();
    public DbSet<CostResource> Resources => Set<CostResource>();
    public DbSet<CostActivity> Activities => Set<CostActivity>();
    public DbSet<CostSyncRun> SyncRuns => Set<CostSyncRun>();
    public DbSet<CostAlert> Alerts => Set<CostAlert>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<CostConnection>(e => { e.ToTable("connections"); e.HasIndex(x => new { x.OrgId, x.Provider }); e.Property(x => x.MonthlyBudgetUsd).HasPrecision(14, 4); });
        b.Entity<CostLine>(e =>
        {
            e.ToTable("cost_lines");
            e.HasIndex(x => new { x.OrgId, x.Day });
            e.HasIndex(x => new { x.ConnectionId, x.Day });
            foreach (var p in new[] { nameof(CostLine.GrossUsd), nameof(CostLine.CreditsUsd), nameof(CostLine.CostUsd), nameof(CostLine.CostOriginal) }) e.Property(p).HasPrecision(18, 6);
            e.Property(x => x.Quantity).HasPrecision(24, 6);
        });
        b.Entity<UsageLine>(e =>
        {
            e.ToTable("usage_lines");
            e.HasIndex(x => new { x.OrgId, x.BucketStart });
            e.HasIndex(x => new { x.ConnectionId, x.Granularity, x.BucketStart });
            e.Property(x => x.Value).HasPrecision(24, 6);
        });
        b.Entity<CostResource>(e => { e.ToTable("resources"); e.HasIndex(x => new { x.ConnectionId, x.Kind, x.ExternalId }).IsUnique(); e.HasIndex(x => x.OrgId); });
        b.Entity<CostActivity>(e =>
        {
            e.ToTable("activities");
            e.HasIndex(x => new { x.ConnectionId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.OccurredAt });
            e.Property(x => x.CostUsd).HasPrecision(18, 6);
        });
        b.Entity<CostSyncRun>(e => { e.ToTable("sync_runs"); e.HasIndex(x => new { x.ConnectionId, x.StartedAt }); });
        b.Entity<CostAlert>(e =>
        {
            e.ToTable("alerts");
            e.HasIndex(x => new { x.ConnectionId, x.Month, x.Percent }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.CreatedAt });
            foreach (var p in new[] { nameof(CostAlert.BudgetUsd), nameof(CostAlert.SpentUsd), nameof(CostAlert.ForecastUsd) }) e.Property(p).HasPrecision(14, 4);
        });
        base.OnModelCreating(b);
    }
}
