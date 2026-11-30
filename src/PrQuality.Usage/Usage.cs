using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared;
using PrQuality.Shared.Data;

namespace PrQuality.Usage;

public sealed class AuditEntry
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string ActorLabel { get; set; } = "";
    public string Action { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string? TargetId { get; set; }
    public Guid? RepoId { get; set; }
    public string DetailsJson { get; set; } = "{}";
    public string? Ip { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class UsageRecord
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? RepoId { get; set; }
    public string Kind { get; set; } = "";
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public decimal Quantity { get; set; }
    public decimal CostUsd { get; set; }
    public Guid? AgentRunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Monthly limits per org (RepoId null) or per repo. Kind: ai_tokens, ai_cost_usd, runner_seconds, map_index.</summary>
public sealed class Quota
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? RepoId { get; set; }
    public string Kind { get; set; } = "";
    public decimal Limit { get; set; }
}

public sealed class RetentionPolicy
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string ArtifactKind { get; set; } = ""; // screenshot, trace, log, preview
    public int TtlDays { get; set; }
    public bool StoreForPassedRuns { get; set; } = true;
}

public sealed class UsageDbContext(DbContextOptions<UsageDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "usage";
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<UsageRecord> Records => Set<UsageRecord>();
    public DbSet<Quota> Quotas => Set<Quota>();
    public DbSet<RetentionPolicy> Retention => Set<RetentionPolicy>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AuditEntry>(e => { e.ToTable("audit"); e.HasIndex(x => new { x.OrgId, x.CreatedAt }); e.HasIndex(x => new { x.OrgId, x.Action }); });
        b.Entity<UsageRecord>(e => { e.ToTable("usage_records"); e.HasIndex(x => new { x.OrgId, x.Kind, x.CreatedAt }); e.Property(x => x.Quantity).HasPrecision(18, 4); e.Property(x => x.CostUsd).HasPrecision(12, 6); });
        b.Entity<Quota>(e => { e.ToTable("quotas"); e.HasIndex(x => new { x.OrgId, x.RepoId, x.Kind }).IsUnique(); e.Property(x => x.Limit).HasPrecision(18, 4); });
        b.Entity<RetentionPolicy>(e => { e.ToTable("retention_policies"); e.HasIndex(x => new { x.OrgId, x.ArtifactKind }).IsUnique(); });
        base.OnModelCreating(b);
    }
}

public sealed class AuditSink(UsageDbContext db, ICurrentUser user, IClock clock, IHttpContextAccessor http) : IAuditSink
{
    public async Task WriteAsync(string action, string targetType, string? targetId, object? details = null, Guid? repoId = null, CancellationToken ct = default)
    {
        db.Audit.Add(new AuditEntry
        {
            Id = Guid.NewGuid(), OrgId = user.OrgId, ActorUserId = user.IsAuthenticated ? user.UserId : null,
            ActorLabel = user.IsAuthenticated ? user.DisplayName : "system", Action = action, TargetType = targetType,
            TargetId = targetId, RepoId = repoId, DetailsJson = Json.Serialize(details ?? new { }), CreatedAt = clock.UtcNow,
            Ip = http.HttpContext?.Connection.RemoteIpAddress?.ToString(),
        });
        await db.SaveChangesAsync(ct);
        if (http.HttpContext is { } ctx) ctx.Items[AuditedKey] = true;
    }

    /// <summary>Set when a request wrote its own detailed audit entry, so the generic request log does not repeat it.</summary>
    public const string AuditedKey = "prq.audited";
}

public sealed class UsageMeter(UsageDbContext db, IClock clock) : IUsageMeter
{
    public async Task RecordAsync(Guid orgId, string kind, decimal quantity, decimal costUsd, string? provider = null, string? model = null,
        Guid? repoId = null, Guid? agentRunId = null, CancellationToken ct = default)
    {
        db.Records.Add(new UsageRecord { Id = Guid.NewGuid(), OrgId = orgId, RepoId = repoId, Kind = kind, Quantity = quantity, CostUsd = costUsd, Provider = provider, Model = model, AgentRunId = agentRunId, CreatedAt = clock.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    public async Task EnsureWithinQuotaAsync(Guid orgId, string kind, Guid? repoId = null, CancellationToken ct = default)
    {
        var monthStart = new DateTimeOffset(clock.UtcNow.Year, clock.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var quotas = await db.Quotas.Where(q => q.OrgId == orgId && (q.RepoId == null || q.RepoId == repoId) && (q.Kind == kind || q.Kind == "ai_cost_usd")).ToListAsync(ct);
        foreach (var q in quotas)
        {
            var recs = db.Records.Where(r => r.OrgId == orgId && r.CreatedAt >= monthStart && (q.RepoId == null || r.RepoId == q.RepoId));
            var used = q.Kind == "ai_cost_usd"
                ? await recs.Where(r => r.Kind == "ai_tokens").SumAsync(r => r.CostUsd, ct)
                : await recs.Where(r => r.Kind == q.Kind).SumAsync(r => r.Quantity, ct);
            if (used >= q.Limit)
                throw new AppException(429, "quota_exceeded", "Đã dùng hết hạn mức tháng này. Lượt chạy được giữ ở trạng thái chờ hạn mức.", new { q.Kind, q.Limit, used, resetsAt = monthStart.AddMonths(1) });
        }
    }
}

public static class UsageRegistration
{
    public static IServiceCollection AddUsage(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<UsageDbContext>(config, "Usage");
        s.AddHttpContextAccessor();
        s.AddScoped<IAuditSink, AuditSink>();
        s.AddScoped<IUsageMeter, UsageMeter>();
        return s;
    }
}
