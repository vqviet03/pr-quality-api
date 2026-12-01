using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PrQuality.Costs.Sources;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Costs;

public sealed record CostSyncPayload(Guid ConnectionId, string Trigger = "schedule", DateOnly? From = null, DateOnly? To = null, Guid? RequestedBy = null);

/// <summary>Reads a connection's provider and replaces the stored lines of the synced window (providers revise recent days).</summary>
public sealed class CostSync(CostsDbContext db, ISecretStore secrets, IHttpClientFactory http, IEnumerable<ICostSource> sources,
    IClock clock, IConfiguration config, JobQueue jobs, ILogger<CostSync> log)
{
    public const string JobKind = "costs.sync";

    public ICostSource Source(string provider) => sources.FirstOrDefault(s => s.Provider == provider)
        ?? throw AppException.BadRequest("unknown_provider", "Dịch vụ không được hỗ trợ.");

    /// <summary>Days re-read on every sync because the provider can still change them.</summary>
    private static int Lookback(string provider) => provider switch { CostProviders.Gcp => 5, CostProviders.Neon => 0, _ => 3 };

    public CostSourceContext Context(CostConnection c, string? secretOverride, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var client = http.CreateClient("costs");
        return new CostSourceContext(c, secretOverride ?? secrets.Get(c.SecretRef), Json.Deserialize(c.SettingsJson, new JsonObject()),
            Json.Deserialize(c.StateJson, new JsonObject()), from, to, clock.UtcNow, client, config, ct);
    }

    public async Task<(Guid JobId, bool Created)> EnqueueAsync(CostConnection c, string trigger, DateOnly? from = null, Guid? by = null, DateTimeOffset? at = null)
    {
        var key = trigger == "schedule" ? $"{JobKind}:{c.Id}:{at:yyyyMMddHHmm}" : $"{JobKind}:{c.Id}:{trigger}:{Guid.NewGuid():N}";
        var (job, created) = await jobs.EnqueueAsync(c.OrgId, JobKind, new CostSyncPayload(c.Id, trigger, from, null, by), key, null, at, maxAttempts: 2);
        return (job.Id, created);
    }

    public async Task<CostSyncRun> RunAsync(CostSyncPayload p, CancellationToken ct)
    {
        var c = await db.Connections.FirstOrDefaultAsync(x => x.Id == p.ConnectionId, ct) ?? throw new InvalidOperationException("connection gone");
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = p.From ?? (c.DataTo is null ? today.AddDays(-Math.Clamp(c.BackfillDays, 1, 365)) : c.DataTo.Value.AddDays(-Lookback(c.Provider)));
        if (from > today) from = today;
        var to = p.To is { } t && t < today ? t : today;
        var run = new CostSyncRun { Id = Guid.NewGuid(), OrgId = c.OrgId, ConnectionId = c.Id, Trigger = p.Trigger, RangeFrom = from, RangeTo = to, RequestedBy = p.RequestedBy, StartedAt = now };
        db.SyncRuns.Add(run);
        c.Status = "syncing";
        await db.SaveChangesAsync(ct);

        var batch = new SyncBatch();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(config.GetValue("Costs:SyncTimeoutMinutes", 10)));
            await Source(c.Provider).SyncAsync(Context(c, null, from, to, timeout.Token), batch);
            await SaveAsync(c, batch, ct);
            c.Status = batch.Warnings.Count > 0 ? "warning" : "ok";
            c.LastError = null;
            c.LastSuccessAt = clock.UtcNow;
            c.DataFrom = c.DataFrom is null || from < c.DataFrom ? from : c.DataFrom;
            c.DataTo = c.DataTo is null || to > c.DataTo ? to : c.DataTo;
            if (batch.State is not null) c.StateJson = batch.State.ToJsonString();
            if (batch.Account.Count > 0) c.AccountJson = Json.Serialize(batch.Account.Where(kv => kv.Value is not null).ToDictionary());
            run.Status = batch.Warnings.Count > 0 ? "warning" : "succeeded";
            run.CostLines = batch.Costs.Count; run.UsageLines = batch.Usage.Count; run.Resources = batch.Resources.Count; run.Activities = batch.Activities.Count;
        }
        catch (Exception ex) when (ex is CostSourceException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            var msg = ex switch
            {
                CostSourceException s => s.Message,
                TaskCanceledException => "Hết thời gian chờ dịch vụ trả dữ liệu.",
                System.Text.Json.JsonException => "Dịch vụ trả dữ liệu không đọc được (định dạng đã thay đổi?).",
                _ => $"Không kết nối được tới dịch vụ: {ex.Message}",
            };
            c.Status = "error"; c.LastError = msg; run.Status = "failed"; run.Error = msg;
            log.LogWarning(ex, "Cost sync {Provider} {Connection} failed", c.Provider, c.Id);
        }
        run.WarningsJson = Json.Serialize(batch.Warnings);
        c.WarningsJson = run.WarningsJson;
        run.FinishedAt = clock.UtcNow;
        c.LastSyncAt = run.FinishedAt;
        c.NextSyncAt = c.Enabled ? run.FinishedAt.Value.AddHours(Math.Clamp(c.SyncIntervalHours, 1, 168)) : null;
        c.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        if (run.Status != "failed") await CheckBudgetAsync(c, ct);
        if (c.NextSyncAt is { } next) await EnqueueAsync(c, "schedule", at: next);
        return run;
    }

    private async Task SaveAsync(CostConnection c, SyncBatch b, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (b.CostRange is var (cf, cto))
            await db.Lines.Where(l => l.ConnectionId == c.Id && l.Day >= cf && l.Day <= cto).ExecuteDeleteAsync(ct);
        foreach (var (g, (uf, ut)) in b.UsageRanges)
            await db.Usage.Where(u => u.ConnectionId == c.Id && u.Granularity == g && u.BucketStart >= uf && u.BucketStart < ut).ExecuteDeleteAsync(ct);
        foreach (var l in b.Costs) { l.Id = Guid.NewGuid(); l.OrgId = c.OrgId; l.ConnectionId = c.Id; l.Provider = c.Provider; }
        foreach (var u in b.Usage) { u.Id = Guid.NewGuid(); u.OrgId = c.OrgId; u.ConnectionId = c.Id; u.Provider = c.Provider; }
        db.Lines.AddRange(b.Costs);
        db.Usage.AddRange(b.Usage);

        var now = clock.UtcNow;
        // A resource with charges or measured use was used on that day, even when the provider reports no timestamp.
        var usedOn = b.Costs.Where(l => l.ResourceId != null && (l.GrossUsd != 0 || l.Quantity != 0))
            .Select(l => (Id: l.ResourceId!, At: new DateTimeOffset(l.Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)))
            .Concat(b.Usage.Where(u => u.ResourceId != null && !u.DimensionsJson.Contains("\"gauge\"")).Select(u => (Id: u.ResourceId!, At: u.BucketStart)))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Max(x => x.At));
        foreach (var r in b.Resources)
            if (usedOn.TryGetValue(r.ExternalId, out var at) && (r.LastUsedAt is null || at > r.LastUsedAt)) r.LastUsedAt = at;
        var existing = await db.Resources.Where(r => r.ConnectionId == c.Id).ToListAsync(ct);
        foreach (var r in b.Resources)
        {
            var row = existing.FirstOrDefault(x => x.Kind == r.Kind && x.ExternalId == r.ExternalId);
            if (row is null)
            {
                row = new CostResource { Id = Guid.NewGuid(), OrgId = c.OrgId, ConnectionId = c.Id, Provider = c.Provider, Kind = r.Kind, ExternalId = r.ExternalId, FirstSeenAt = now };
                db.Resources.Add(row);
                existing.Add(row);
            }
            row.Name = r.Name; row.Status = r.Status ?? row.Status; row.Url = r.Url ?? row.Url; row.Parent = r.Parent ?? row.Parent;
            row.CreatedBy = r.CreatedBy ?? row.CreatedBy; row.CreatedAt = r.CreatedAt ?? row.CreatedAt;
            if (r.LastUsedAt is { } lu && (row.LastUsedAt is null || lu > row.LastUsedAt)) row.LastUsedAt = lu;
            if (r.DetailsJson != "{}") row.DetailsJson = r.DetailsJson;
            row.LastSeenAt = now;
        }

        var ids = b.Activities.Select(a => a.ExternalId).Distinct().ToList();
        var known = new HashSet<string>();
        foreach (var chunk in ids.Chunk(500))
            known.UnionWith(await db.Activities.Where(a => a.ConnectionId == c.Id && chunk.Contains(a.ExternalId)).Select(a => a.ExternalId).ToListAsync(ct));
        var tracked = known.Count == 0 ? [] : await db.Activities.Where(a => a.ConnectionId == c.Id && known.Contains(a.ExternalId)).ToListAsync(ct);
        foreach (var a in b.Activities.GroupBy(a => a.ExternalId).Select(g => g.Last()))
        {
            var row = tracked.FirstOrDefault(x => x.ExternalId == a.ExternalId);
            if (row is null)
            {
                a.Id = Guid.NewGuid(); a.OrgId = c.OrgId; a.ConnectionId = c.Id; a.Provider = c.Provider;
                db.Activities.Add(a);
                continue;
            }
            row.OccurredAt = a.OccurredAt; row.Title = a.Title; row.Status = a.Status; row.DurationMs = a.DurationMs; row.CostUsd = a.CostUsd;
            row.Actor = a.Actor; row.ResourceName = a.ResourceName; row.Url = a.Url; row.DetailsJson = a.DetailsJson; row.Kind = a.Kind;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Month-to-date spend against the connection's budget; one alert per threshold and month.</summary>
    private async Task CheckBudgetAsync(CostConnection c, CancellationToken ct)
    {
        if (c.MonthlyBudgetUsd is not { } budget || budget <= 0) return;
        var now = clock.UtcNow;
        var monthStart = new DateOnly(now.Year, now.Month, 1);
        var spent = await db.Lines.Where(l => l.ConnectionId == c.Id && l.Day >= monthStart).SumAsync(l => (decimal?)l.CostUsd, ct) ?? 0;
        var daysIn = DateTime.DaysInMonth(now.Year, now.Month);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var week = await db.Lines.Where(l => l.ConnectionId == c.Id && l.Day > today.AddDays(-7) && l.Day <= today).SumAsync(l => (decimal?)l.CostUsd, ct) ?? 0;
        var forecast = Math.Round(spent + week / 7m * (daysIn - now.Day), 4);
        var month = $"{now:yyyy-MM}";
        foreach (var pct in new[] { Math.Clamp(c.AlertPercent, 1, 99), 100 }.Distinct())
        {
            if (spent < budget * pct / 100m) continue;
            if (await db.Alerts.AnyAsync(a => a.ConnectionId == c.Id && a.Month == month && a.Percent == pct, ct)) continue;
            db.Alerts.Add(new CostAlert { Id = Guid.NewGuid(), OrgId = c.OrgId, ConnectionId = c.Id, Month = month, Percent = pct, BudgetUsd = budget, SpentUsd = spent, ForecastUsd = forecast, CreatedAt = now });
        }
        await db.SaveChangesAsync(ct);
    }
}

public sealed class CostSyncHandler(CostSync sync, CostsDbContext db, IClock clock) : IJobHandler
{
    public string Kind => CostSync.JobKind;

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var p = ctx.Payload<CostSyncPayloadBox>().ToPayload();
        var c = await db.Connections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == p.ConnectionId, ctx.CancellationToken);
        if (c is null) return new JobOutcome.Done(new { skipped = "deleted" });
        // A scheduled run that a manual sync (or an interval change) has superseded: the newer chain carries on.
        if (p.Trigger == "schedule" && (!c.Enabled || c.NextSyncAt is null || c.NextSyncAt > clock.UtcNow.AddMinutes(5)))
            return new JobOutcome.Done(new { skipped = "superseded" });
        var run = await sync.RunAsync(p, ctx.CancellationToken);
        return new JobOutcome.Done(new { run.Id, run.Status, run.CostLines, run.UsageLines, run.Resources, run.Activities, run.Error });
    }
}

/// <summary>Job payloads deserialize into a class with a parameterless constructor.</summary>
public sealed class CostSyncPayloadBox
{
    public Guid ConnectionId { get; set; }
    public string Trigger { get; set; } = "schedule";
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public Guid? RequestedBy { get; set; }
    public CostSyncPayload ToPayload() => new(ConnectionId, Trigger, From, To, RequestedBy);
}

public static class CostsRegistration
{
    public static IServiceCollection AddCosts(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<CostsDbContext>(config, "Costs");
        s.AddHttpClient("costs", h => h.Timeout = TimeSpan.FromSeconds(config.GetValue("Costs:HttpTimeoutSeconds", 60)));
        s.AddSingleton<ICostSource, AnthropicSource>();
        s.AddSingleton<ICostSource, VercelSource>();
        s.AddSingleton<ICostSource, NeonSource>();
        s.AddSingleton<ICostSource, GcpSource>();
        s.AddSingleton<ICostSource, GitHubSource>();
        s.AddScoped<CostSync>();
        s.AddScoped<IJobHandler, CostSyncHandler>();
        return s;
    }
}
