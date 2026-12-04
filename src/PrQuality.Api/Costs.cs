using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Costs;
using PrQuality.Costs.Sources;
using PrQuality.Projects;
using PrQuality.Shared;
using PrQuality.Shared.Platform;

namespace PrQuality.Api;

/// <summary>
/// Cost tracking across connected service accounts (Anthropic, Vercel, Neon, Google Cloud, GitHub) plus the app's own
/// AI ledger: overview and charts, cost lines, usage metrics, where each account is used, activity history, budgets
/// and alerts, and the connections themselves. Reading needs usage.view; connecting accounts needs costs.manage.
/// </summary>
public static class CostsEndpoints
{
    private static object Ok(object? data) => new { data };

    public static void MapCosts(this IEndpointRouteBuilder app)
    {
        var a = app.MapGroup("/v1/admin/costs");

        a.MapGet("/catalog", async (IEnumerable<ICostSource> sources, AccessPolicy policy) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            return Ok(sources.Select(s => new { provider = s.Provider, secret = s.Secret, settings = s.Settings, requiredSettings = s.RequiredSettings }));
        });

        // ---- Connections ----
        a.MapGet("/connections", async (CostsDbContext db, DbSecretStore store, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var list = await db.Connections.AsNoTracking().Where(c => c.OrgId == user.OrgId).OrderBy(c => c.Provider).ThenBy(c => c.Name).ToListAsync(ct);
            var month = MonthStart(clock);
            var mtd = await db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId && l.Day >= month).GroupBy(l => l.ConnectionId)
                .Select(g => new { g.Key, cost = g.Sum(x => x.CostUsd) }).ToDictionaryAsync(x => x.Key, x => x.cost, ct);
            var ids = list.Select(c => c.Id).ToList();
            var runs = await db.SyncRuns.AsNoTracking().Where(r => ids.Contains(r.ConnectionId)).OrderByDescending(r => r.StartedAt).Take(200).ToListAsync(ct);
            var res = new List<object>();
            foreach (var c in list)
                res.Add(await DescribeAsync(c, store, mtd.GetValueOrDefault(c.Id), runs.FirstOrDefault(r => r.ConnectionId == c.Id), clock, ct));
            return Ok(res);
        });

        a.MapPost("/connections", async (ConnectionRequest req, CostsDbContext db, CostSync sync, DbSecretStore store, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsConnections);
            var source = sync.Source(req.Provider ?? "");
            var c = new CostConnection
            {
                Id = Guid.NewGuid(), OrgId = user.OrgId, Provider = source.Provider, CreatedBy = user.UserId, CreatedAt = clock.UtcNow, UpdatedAt = clock.UtcNow,
            };
            Apply(c, req, source, creating: true);
            if (source.Secret == "required" && string.IsNullOrWhiteSpace(req.Secret)) throw AppException.BadRequest("secret_required", "Nhập khóa truy cập của dịch vụ.");
            var account = await TestAsync(sync, c, req.Secret, clock, ct);
            if (!string.IsNullOrWhiteSpace(req.Secret))
            {
                c.SecretRef = $"cost-{c.Provider}-{c.Id.ToString("N")[..8]}";
                await store.SetAsync(c.SecretRef, req.Secret.Trim(), user.UserId, ct);
            }
            c.AccountJson = Json.Serialize(account.Where(kv => kv.Value is not null).ToDictionary());
            db.Connections.Add(c);
            await db.SaveChangesAsync(ct);
            await sync.EnqueueAsync(c, "initial", by: user.UserId);
            await audit.WriteAsync("costs.connection_created", "cost_connection", c.Id.ToString(), new { c.Provider, c.Name, settings = Json.Deserialize(c.SettingsJson, new JsonObject()) });
            return Ok(await DescribeAsync(c, store, 0, null, clock, ct));
        });

        a.MapPut("/connections/{id:guid}", async (Guid id, ConnectionRequest req, CostsDbContext db, CostSync sync, DbSecretStore store, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsConnections);
            var c = await db.Connections.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("kết nối");
            var source = sync.Source(c.Provider);
            var settingsBefore = c.SettingsJson;
            var intervalBefore = c.SyncIntervalHours; var enabledBefore = c.Enabled;
            Apply(c, req, source, creating: false);
            var newSecret = string.IsNullOrWhiteSpace(req.Secret) ? null : req.Secret.Trim();
            if (newSecret is not null || c.SettingsJson != settingsBefore)
            {
                var account = await TestAsync(sync, c, newSecret, clock, ct);
                c.AccountJson = Json.Serialize(account.Where(kv => kv.Value is not null).ToDictionary());
                if (newSecret is not null)
                {
                    c.SecretRef ??= $"cost-{c.Provider}-{c.Id.ToString("N")[..8]}";
                    await store.SetAsync(c.SecretRef, newSecret, user.UserId, ct);
                }
                c.Status = "pending"; c.LastError = null;
            }
            if (req.RemoveSecret == true && source.Secret == "optional" && c.SecretRef is not null)
            {
                await store.DeleteAsync(c.SecretRef, ct);
                c.SecretRef = null;
            }
            c.UpdatedAt = clock.UtcNow;
            var reschedule = c.Enabled && (!enabledBefore || c.SyncIntervalHours != intervalBefore || c.NextSyncAt is null);
            if (!c.Enabled) c.NextSyncAt = null;
            else if (reschedule) c.NextSyncAt = (c.LastSyncAt ?? clock.UtcNow).AddHours(c.SyncIntervalHours) is var n && n < clock.UtcNow ? clock.UtcNow : n;
            await db.SaveChangesAsync(ct);
            if (newSecret is not null || c.SettingsJson != settingsBefore) await sync.EnqueueAsync(c, "settings", by: user.UserId);
            else if (reschedule && c.NextSyncAt is { } at) await sync.EnqueueAsync(c, "schedule", at: at);
            await audit.WriteAsync("costs.connection_updated", "cost_connection", c.Id.ToString(), new { c.Name, c.Enabled, c.SyncIntervalHours, c.MonthlyBudgetUsd, secretChanged = newSecret is not null });
            return Ok(await DescribeAsync(c, store, null, null, clock, ct));
        });

        a.MapDelete("/connections/{id:guid}", async (Guid id, CostsDbContext db, DbSecretStore store, AccessPolicy policy, ICurrentUser user, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsConnections);
            var c = await db.Connections.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("kết nối");
            await db.Lines.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            await db.Usage.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            await db.Resources.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            await db.Activities.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            await db.SyncRuns.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            await db.Alerts.Where(x => x.ConnectionId == id).ExecuteDeleteAsync(ct);
            db.Connections.Remove(c);
            await db.SaveChangesAsync(ct);
            if (c.SecretRef is not null) await store.DeleteAsync(c.SecretRef, ct);
            await audit.WriteAsync("costs.connection_deleted", "cost_connection", id.ToString(), new { c.Provider, c.Name });
            return Ok(new { ok = true });
        });

        a.MapPost("/connections/{id:guid}/test", async (Guid id, CostsDbContext db, CostSync sync, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsConnections);
            var c = await db.Connections.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("kết nối");
            try
            {
                var account = await sync.Source(c.Provider).TestAsync(sync.Context(c, null, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), ct));
                c.AccountJson = Json.Serialize(account.Where(kv => kv.Value is not null).ToDictionary());
                await db.SaveChangesAsync(ct);
                return Ok(new { ok = true, account });
            }
            catch (Exception ex) when (ex is CostSourceException or HttpRequestException or TaskCanceledException)
            {
                return Ok(new { ok = false, error = ex is CostSourceException s ? s.Message : $"Không kết nối được: {ex.Message}" });
            }
        });

        a.MapPost("/connections/{id:guid}/sync", async (Guid id, SyncRequest? req, CostsDbContext db, CostSync sync, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsConnections);
            var c = await db.Connections.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("kết nối");
            var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
            if (req?.From is { } f && (f > today || f < today.AddDays(-366))) throw AppException.BadRequest("invalid_range", "Chỉ đồng bộ lại được tối đa 1 năm gần nhất.");
            var running = await db.SyncRuns.AnyAsync(r => r.ConnectionId == id && r.Status == "running" && r.StartedAt > clock.UtcNow.AddMinutes(-15), ct);
            if (running) throw AppException.Conflict("sync_running", "Kết nối đang đồng bộ, đợi lần này xong.");
            var (jobId, _) = await sync.EnqueueAsync(c, "manual", req?.From, user.UserId);
            await audit.WriteAsync("costs.sync_requested", "cost_connection", c.Id.ToString(), new { from = req?.From });
            return Ok(new { jobId });
        });

        a.MapGet("/connections/{id:guid}/runs", async (Guid id, CostsDbContext db, AccessPolicy policy, ICurrentUser user, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var runs = await db.SyncRuns.AsNoTracking().Where(r => r.ConnectionId == id && r.OrgId == user.OrgId).OrderByDescending(r => r.StartedAt).Take(50).ToListAsync(ct);
            return Ok(runs.Select(r => new
            {
                r.Id, r.Trigger, r.Status, r.RangeFrom, r.RangeTo, r.CostLines, r.UsageLines, r.Resources, r.Activities, r.Error,
                warnings = Json.Deserialize(r.WarningsJson, Array.Empty<string>()), r.StartedAt, r.FinishedAt,
                durationMs = r.FinishedAt is null ? (long?)null : (long)(r.FinishedAt.Value - r.StartedAt).TotalMilliseconds,
            }));
        });

        // ---- Overview: totals, budgets, forecast, chart series and top lists ----
        a.MapGet("/overview", async (DateOnly? from, DateOnly? to, string? provider, Guid? connectionId, string? groupBy, string? granularity,
            CostsDbContext db, AiDbContext ai, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var (f, t) = Range(from, to, clock);
            var q = Filter(db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId), provider, connectionId);
            var lines = await q.Where(l => l.Day >= f && l.Day <= t).ToListAsync(ct);
            var span = t.DayNumber - f.DayNumber + 1;
            var pf = f.AddDays(-span); var pt = f.AddDays(-1);
            var previous = await q.Where(l => l.Day >= pf && l.Day <= pt).SumAsync(l => (decimal?)l.CostUsd, ct) ?? 0;
            var connections = await db.Connections.AsNoTracking().Where(c => c.OrgId == user.OrgId).ToListAsync(ct);
            var month = MonthStart(clock);
            var mtd = await db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId && l.Day >= month).GroupBy(l => l.ConnectionId)
                .Select(g => new { g.Key, cost = g.Sum(x => x.CostUsd), gross = g.Sum(x => x.GrossUsd), credits = g.Sum(x => x.CreditsUsd) }).ToListAsync(ct);
            var now = clock.UtcNow;
            var daysIn = DateTime.DaysInMonth(now.Year, now.Month);
            // Month-end forecast: spent so far plus the remaining days at the last 7 days' daily rate
            // (a month-to-date average is meaningless on the 1st or 2nd of the month).
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var week = await db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId && l.Day > today.AddDays(-7) && l.Day <= today).GroupBy(l => l.ConnectionId)
                .Select(x => new { x.Key, cost = x.Sum(y => y.CostUsd) }).ToDictionaryAsync(x => x.Key, x => x.cost / 7m, ct);
            var remaining = daysIn - now.Day;
            decimal Forecast(decimal spent, Guid? id = null) => Math.Round(spent + (id is { } i ? week.GetValueOrDefault(i) : week.Values.Sum()) * remaining, 4);

            // The app's own AI ledger (agent runs): what the app estimated it spent, per day.
            var fs = Start(f); var ts = Start(t.AddDays(1));
            var appRuns = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= fs && r.CreatedAt < ts)
                .Select(r => new { r.CreatedAt, r.CostUsd, r.InputTokens, r.OutputTokens, r.Model }).ToListAsync(ct);
            var includeApp = provider is null or CostProviders.App && connectionId is null;

            var g = (groupBy ?? "provider").ToLowerInvariant();
            var gran = (granularity ?? (span > 120 ? "month" : span > 45 ? "week" : "day")).ToLowerInvariant();
            var names = connections.ToDictionary(c => c.Id, c => c.Name);
            var buckets = Buckets(f, t, gran);
            var keyed = lines.Select(l => (Key: GroupKey(l, g, names), Bucket: BucketOf(l.Day, gran), l.CostUsd)).ToList();
            if (includeApp && g is "provider" or "connection")
                keyed.AddRange(appRuns.Select(r => (Key: "app", Bucket: BucketOf(DateOnly.FromDateTime(r.CreatedAt.UtcDateTime), gran), r.CostUsd)));
            var top = keyed.GroupBy(x => x.Key).Select(x => (x.Key, Total: x.Sum(y => y.CostUsd))).OrderByDescending(x => x.Total).ToList();
            var shown = top.Take(8).Select(x => x.Key).ToHashSet();
            var series = top.Take(8).Select(x => new
            {
                key = x.Key, total = x.Total,
                values = buckets.Select(b => keyed.Where(y => y.Key == x.Key && y.Bucket == b).Sum(y => y.CostUsd)).ToArray(),
            }).ToList();
            if (top.Count > 8)
                series.Add(new { key = "other", total = top.Skip(8).Sum(x => x.Total), values = buckets.Select(b => keyed.Where(y => !shown.Contains(y.Key) && y.Bucket == b).Sum(y => y.CostUsd)).ToArray() });

            object Top(Func<CostLine, string?> key, int n = 10) => lines.Where(l => key(l) is not null).GroupBy(l => key(l)!)
                .Select(x => new { key = x.Key, provider = x.First().Provider, costUsd = x.Sum(y => y.CostUsd), grossUsd = x.Sum(y => y.GrossUsd), creditsUsd = x.Sum(y => y.CreditsUsd), quantity = x.Sum(y => y.Quantity), unit = x.First().Unit })
                .OrderByDescending(x => x.costUsd).ThenByDescending(x => x.grossUsd).Take(n).ToList();

            var anthropicActual = lines.Where(l => l.Provider == CostProviders.Anthropic).Sum(l => l.CostUsd);
            return Ok(new
            {
                from = f, to = t, granularity = gran, groupBy = g, buckets,
                totals = new
                {
                    costUsd = lines.Sum(l => l.CostUsd), grossUsd = lines.Sum(l => l.GrossUsd), creditsUsd = lines.Sum(l => l.CreditsUsd),
                    previousCostUsd = previous, changePct = previous == 0 ? (decimal?)null : Math.Round((lines.Sum(l => l.CostUsd) - previous) / previous * 100, 1),
                    days = span, dailyAverageUsd = Math.Round(lines.Sum(l => l.CostUsd) / span, 4),
                },
                monthToDate = new
                {
                    costUsd = mtd.Sum(x => x.cost), grossUsd = mtd.Sum(x => x.gross), creditsUsd = mtd.Sum(x => x.credits), forecastUsd = Forecast(mtd.Sum(x => x.cost)),
                    budgetUsd = connections.Sum(c => c.MonthlyBudgetUsd ?? 0) is var bsum && bsum > 0 ? bsum : (decimal?)null,
                },
                connections = connections.Select(c =>
                {
                    var m = mtd.FirstOrDefault(x => x.Key == c.Id);
                    var spent = m?.cost ?? 0;
                    return new
                    {
                        c.Id, c.Provider, c.Name, c.Status, c.LastSyncAt, c.LastError, rangeCostUsd = lines.Where(l => l.ConnectionId == c.Id).Sum(l => l.CostUsd),
                        mtdCostUsd = spent, mtdGrossUsd = m?.gross ?? 0, mtdCreditsUsd = m?.credits ?? 0, forecastUsd = Forecast(spent, c.Id), c.MonthlyBudgetUsd,
                        budgetPct = c.MonthlyBudgetUsd is > 0 ? Math.Round(spent / c.MonthlyBudgetUsd.Value * 100, 1) : (decimal?)null,
                    };
                }),
                series,
                top = new
                {
                    services = Top(l => l.Service), resources = Top(l => l.ResourceName ?? l.ResourceId), models = Top(l => l.Model), skus = Top(l => l.Sku),
                    regions = Top(l => l.Region),
                },
                app = new
                {
                    costUsd = appRuns.Sum(r => r.CostUsd), calls = appRuns.Count, inputTokens = appRuns.Sum(r => r.InputTokens), outputTokens = appRuns.Sum(r => r.OutputTokens),
                    byModel = appRuns.GroupBy(r => r.Model).Select(x => new { model = x.Key, calls = x.Count(), costUsd = x.Sum(y => y.CostUsd) }).OrderByDescending(x => x.costUsd),
                    // Anthropic's own figure next to the app's estimate: a gap means the key is also used elsewhere (or prices changed).
                    anthropicActualUsd = connections.Any(c => c.Provider == CostProviders.Anthropic) ? anthropicActual : (decimal?)null,
                },
                alerts = await db.Alerts.AsNoTracking().Where(x => x.OrgId == user.OrgId && x.AcknowledgedAt == null).OrderByDescending(x => x.CreatedAt).Take(20).ToListAsync(ct),
            });
        });

        // ---- Cost lines: every line with filters, paging and CSV export ----
        a.MapGet("/lines", async (DateOnly? from, DateOnly? to, string? provider, Guid? connectionId, string? service, string? resource, string? model, string? q,
            string? sort, int? page, int? pageSize, string? format, CostsDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var (f, t) = Range(from, to, clock);
            var query = Filter(db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId && l.Day >= f && l.Day <= t), provider, connectionId);
            if (!string.IsNullOrWhiteSpace(service)) query = query.Where(l => l.Service == service);
            if (!string.IsNullOrWhiteSpace(resource)) query = query.Where(l => l.ResourceName == resource || l.ResourceId == resource);
            if (!string.IsNullOrWhiteSpace(model)) query = query.Where(l => l.Model == model);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(l => EF.Functions.ILike(l.Sku, $"%{q}%") || EF.Functions.ILike(l.Service, $"%{q}%") || (l.ResourceName != null && EF.Functions.ILike(l.ResourceName, $"%{q}%")));
            query = sort switch
            {
                "cost" => query.OrderByDescending(l => l.CostUsd).ThenByDescending(l => l.Day),
                "quantity" => query.OrderByDescending(l => l.Quantity),
                "service" => query.OrderBy(l => l.Service).ThenByDescending(l => l.Day),
                _ => query.OrderByDescending(l => l.Day).ThenByDescending(l => l.CostUsd),
            };
            if (format == "csv")
            {
                var all = await query.Take(100_000).ToListAsync(ct);
                var sb = new StringBuilder("day,provider,service,sku,resource_type,resource_id,resource_name,model,region,quantity,unit,gross_usd,credits_usd,cost_usd,currency,cost_original\n");
                foreach (var l in all)
                    sb.AppendLine(string.Join(',', new object?[] { l.Day.ToString("yyyy-MM-dd"), l.Provider, l.Service, l.Sku, l.ResourceType, l.ResourceId, l.ResourceName, l.Model, l.Region, l.Quantity, l.Unit, l.GrossUsd, l.CreditsUsd, l.CostUsd, l.Currency, l.CostOriginal }.Select(Csv)));
                return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"costs-{f:yyyyMMdd}-{t:yyyyMMdd}.csv");
            }
            var size = Math.Clamp(pageSize ?? 50, 10, 200);
            var p = Math.Max(1, page ?? 1);
            var total = await query.CountAsync(ct);
            var sums = await query.GroupBy(_ => 1).Select(x => new { cost = x.Sum(y => y.CostUsd), gross = x.Sum(y => y.GrossUsd), credits = x.Sum(y => y.CreditsUsd) }).FirstOrDefaultAsync(ct);
            var items = await query.Skip((p - 1) * size).Take(size).ToListAsync(ct);
            var facets = new
            {
                services = await query.Select(l => l.Service).Distinct().OrderBy(x => x).Take(100).ToListAsync(ct),
                models = await query.Where(l => l.Model != null).Select(l => l.Model!).Distinct().OrderBy(x => x).Take(100).ToListAsync(ct),
            };
            return Results.Ok(Ok(new
            {
                total, page = p, pageSize = size, costUsd = sums?.cost ?? 0, grossUsd = sums?.gross ?? 0, creditsUsd = sums?.credits ?? 0, facets,
                items = items.Select(l => new { l.Id, l.Day, l.Provider, l.ConnectionId, l.Service, l.Sku, l.ResourceType, l.ResourceId, l.ResourceName, l.Model, l.Region, l.Quantity, l.Unit, l.GrossUsd, l.CreditsUsd, l.CostUsd, l.Currency, l.CostOriginal, dimensions = JsonNode.Parse(l.DimensionsJson) }),
            }));
        });

        // ---- Usage metrics (tokens, minutes, compute hours, GB...) ----
        a.MapGet("/usage", async (DateOnly? from, DateOnly? to, string? provider, Guid? connectionId, string? metric, string? granularity, string? groupBy,
            CostsDbContext db, AiDbContext ai, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var (f, t) = Range(from, to, clock);
            var gran = granularity == "hour" ? "hour" : "day";
            var fs = gran == "hour" ? clock.UtcNow.AddHours(-48) : Start(f);
            var ts = gran == "hour" ? clock.UtcNow.AddHours(1) : Start(t.AddDays(1));
            var q = db.Usage.AsNoTracking().Where(u => u.OrgId == user.OrgId && u.Granularity == gran && u.BucketStart >= fs && u.BucketStart < ts);
            if (!string.IsNullOrEmpty(provider)) q = q.Where(u => u.Provider == provider);
            if (connectionId is not null) q = q.Where(u => u.ConnectionId == connectionId);
            var metrics = await q.GroupBy(u => new { u.Provider, u.Metric, u.Unit }).Select(x => new { x.Key.Provider, x.Key.Metric, x.Key.Unit, total = x.Sum(y => y.Value), lines = x.Count() }).ToListAsync(ct);
            var chosen = metric ?? metrics.OrderByDescending(m => m.lines).FirstOrDefault()?.Metric;
            var rows = chosen is null ? [] : await q.Where(u => u.Metric == chosen).ToListAsync(ct);
            var g = (groupBy ?? "model").ToLowerInvariant();
            string Key(UsageLine u) => g switch
            {
                "resource" => u.ResourceName ?? u.ResourceId ?? "—",
                "service" => u.Service ?? "—",
                "provider" => u.Provider,
                _ => u.Model ?? u.ResourceName ?? u.Service ?? "—",
            };
            var gauge = rows.Any(r => r.DimensionsJson.Contains("\"gauge\""));
            // Every bucket of the range, so days (or hours) without use show as gaps instead of disappearing.
            var bucketList = new List<DateTimeOffset>();
            if (gran == "hour")
                for (var h = new DateTimeOffset(fs.Year, fs.Month, fs.Day, fs.Hour, 0, 0, TimeSpan.Zero); h < ts; h = h.AddHours(1)) bucketList.Add(h);
            else
                for (var d = Start(f); d < ts; d = d.AddDays(1)) bucketList.Add(d);
            foreach (var b in rows.Select(r => r.BucketStart).Distinct().Where(b => !bucketList.Contains(b))) bucketList.Add(b);
            bucketList.Sort();
            var groups = rows.GroupBy(Key).Select(x => new
            {
                key = x.Key, total = gauge ? x.GroupBy(y => y.BucketStart).OrderBy(y => y.Key).Last().Sum(y => y.Value) : x.Sum(y => y.Value),
                values = bucketList.Select(b => x.Where(y => y.BucketStart == b).Sum(y => y.Value)).ToArray(),
            }).OrderByDescending(x => x.total).Take(10).ToList();
            var appTokens = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= fs && r.CreatedAt < ts)
                .GroupBy(r => r.Model).Select(x => new { model = x.Key, calls = x.Count(), input = x.Sum(y => y.InputTokens), output = x.Sum(y => y.OutputTokens), cacheRead = x.Sum(y => y.CacheReadTokens), cacheWrite = x.Sum(y => y.CacheWriteTokens) }).ToListAsync(ct);
            return Ok(new
            {
                from = f, to = t, granularity = gran, metric = chosen, unit = metrics.FirstOrDefault(m => m.Metric == chosen)?.Unit, gauge, groupBy = g,
                metrics = metrics.OrderBy(m => m.Provider).ThenBy(m => m.Metric), buckets = bucketList, series = groups, app = appTokens,
            });
        });

        // ---- Where each account is used ----
        a.MapGet("/resources", async (string? provider, Guid? connectionId, string? kind, string? q, CostsDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var query = db.Resources.AsNoTracking().Where(r => r.OrgId == user.OrgId);
            if (!string.IsNullOrEmpty(provider)) query = query.Where(r => r.Provider == provider);
            if (connectionId is not null) query = query.Where(r => r.ConnectionId == connectionId);
            if (!string.IsNullOrEmpty(kind)) query = query.Where(r => r.Kind == kind);
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(r => EF.Functions.ILike(r.Name, $"%{q}%") || EF.Functions.ILike(r.ExternalId, $"%{q}%") || (r.Parent != null && EF.Functions.ILike(r.Parent, $"%{q}%")));
            var list = await query.OrderByDescending(r => r.LastUsedAt).ThenBy(r => r.Name).Take(500).ToListAsync(ct);
            var month = MonthStart(clock);
            var d30 = Start(DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-30));
            var costs = await db.Lines.AsNoTracking().Where(l => l.OrgId == user.OrgId && l.Day >= month && l.ResourceId != null)
                .GroupBy(l => new { l.ConnectionId, l.ResourceId }).Select(x => new { x.Key.ConnectionId, x.Key.ResourceId, cost = x.Sum(y => y.CostUsd), gross = x.Sum(y => y.GrossUsd) }).ToListAsync(ct);
            // Gauges (storage size) are levels, not amounts: they are not summed over 30 days.
            var usage = (await db.Usage.AsNoTracking().Where(u => u.OrgId == user.OrgId && u.Granularity == "day" && u.BucketStart >= d30 && u.ResourceId != null)
                .Select(u => new { u.ConnectionId, u.ResourceId, u.Metric, u.Unit, u.Value, u.DimensionsJson }).ToListAsync(ct))
                .Where(u => !u.DimensionsJson.Contains("\"gauge\""))
                .GroupBy(u => new { u.ConnectionId, u.ResourceId, u.Metric, u.Unit }).Select(x => new { x.Key.ConnectionId, x.Key.ResourceId, x.Key.Metric, x.Key.Unit, value = x.Sum(y => y.Value) }).ToList();
            var connections = await db.Connections.AsNoTracking().Where(c => c.OrgId == user.OrgId).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            return Ok(new
            {
                kinds = list.GroupBy(r => new { r.Provider, r.Kind }).Select(x => new { x.Key.Provider, x.Key.Kind, count = x.Count() }),
                items = list.Select(r => new
                {
                    r.Id, r.Provider, r.ConnectionId, connection = connections.GetValueOrDefault(r.ConnectionId), r.Kind, r.ExternalId, r.Name, r.Status, r.Url, r.Parent, r.CreatedBy,
                    r.CreatedAt, r.LastUsedAt, r.FirstSeenAt, r.LastSeenAt, details = JsonNode.Parse(r.DetailsJson),
                    idle = r.LastUsedAt is { } lu ? (int)(clock.UtcNow - lu).TotalDays : (int?)null,
                    mtdCostUsd = costs.Where(c => c.ConnectionId == r.ConnectionId && c.ResourceId == r.ExternalId).Sum(c => c.cost),
                    mtdGrossUsd = costs.Where(c => c.ConnectionId == r.ConnectionId && c.ResourceId == r.ExternalId).Sum(c => c.gross),
                    usage30d = usage.Where(u => u.ConnectionId == r.ConnectionId && u.ResourceId == r.ExternalId).Select(u => new { u.Metric, u.Unit, u.value }),
                }),
            });
        });

        // ---- Activity history: deployments, workflow runs, DB operations, Claude Code days, app AI calls, syncs, alerts ----
        a.MapGet("/activity", async (DateOnly? from, DateOnly? to, string? provider, Guid? connectionId, string? kind, string? q, int? page,
            CostsDbContext db, AiDbContext ai, ProjectsDbContext projects, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsView);
            var (f, t) = Range(from, to, clock);
            var fs = Start(f); var ts = Start(t.AddDays(1));
            const int size = 50;
            var p = Math.Max(1, page ?? 1);
            var take = p * size;
            var names = await db.Connections.AsNoTracking().Where(c => c.OrgId == user.OrgId).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            var items = new List<ActivityItem>();
            int total = 0;

            if (provider != CostProviders.App && kind is null or not ("ai_call" or "sync" or "alert"))
            {
                var aq = db.Activities.AsNoTracking().Where(x => x.OrgId == user.OrgId && x.OccurredAt >= fs && x.OccurredAt < ts);
                if (!string.IsNullOrEmpty(provider)) aq = aq.Where(x => x.Provider == provider);
                if (connectionId is not null) aq = aq.Where(x => x.ConnectionId == connectionId);
                if (!string.IsNullOrEmpty(kind)) aq = aq.Where(x => x.Kind == kind);
                if (!string.IsNullOrWhiteSpace(q)) aq = aq.Where(x => EF.Functions.ILike(x.Title, $"%{q}%") || (x.Actor != null && EF.Functions.ILike(x.Actor, $"%{q}%")) || (x.ResourceName != null && EF.Functions.ILike(x.ResourceName, $"%{q}%")));
                total += await aq.CountAsync(ct);
                items.AddRange((await aq.OrderByDescending(x => x.OccurredAt).Take(take).ToListAsync(ct)).Select(x => new ActivityItem(
                    x.Id.ToString(), x.Provider, names.GetValueOrDefault(x.ConnectionId), x.Kind, x.OccurredAt, x.Title, x.ResourceName, x.Actor, x.Status, x.DurationMs, x.CostUsd, x.Url, JsonNode.Parse(x.DetailsJson))));
            }
            if ((provider is null or CostProviders.App) && connectionId is null && kind is null or "ai_call")
            {
                var rq = ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= fs && r.CreatedAt < ts);
                if (!string.IsNullOrWhiteSpace(q)) rq = rq.Where(r => EF.Functions.ILike(r.Role, $"%{q}%") || EF.Functions.ILike(r.Model, $"%{q}%"));
                total += await rq.CountAsync(ct);
                var runs = await rq.OrderByDescending(r => r.CreatedAt).Take(take).ToListAsync(ct);
                var repoIds = runs.Where(r => r.RepoId != null).Select(r => r.RepoId!.Value).Distinct().ToList();
                var repos = await projects.Repos.AsNoTracking().Where(r => repoIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Owner + "/" + r.Name, ct);
                items.AddRange(runs.Select(r => new ActivityItem(r.Id.ToString(), CostProviders.App, null, "ai_call", r.CreatedAt, r.Role,
                    r.RepoId is null ? null : repos.GetValueOrDefault(r.RepoId.Value), r.ProviderName, r.Status, r.DurationMs, r.CostUsd, null,
                    new JsonObject
                    {
                        ["model"] = r.Model, ["inputTokens"] = r.InputTokens, ["outputTokens"] = r.OutputTokens, ["cacheReadTokens"] = r.CacheReadTokens,
                        ["cacheWriteTokens"] = r.CacheWriteTokens, ["promptVersion"] = r.PromptVersion, ["fallbackFrom"] = r.FallbackFrom, ["error"] = r.Error,
                    })));
            }
            if (provider != CostProviders.App && kind is null or "sync" && string.IsNullOrWhiteSpace(q))
            {
                var sq = db.SyncRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.StartedAt >= fs && r.StartedAt < ts);
                if (connectionId is not null) sq = sq.Where(r => r.ConnectionId == connectionId);
                var conns = await db.Connections.AsNoTracking().Where(c => c.OrgId == user.OrgId).ToDictionaryAsync(c => c.Id, c => c.Provider, ct);
                var syncs = (await sq.OrderByDescending(r => r.StartedAt).Take(take).ToListAsync(ct)).Where(r => string.IsNullOrEmpty(provider) || conns.GetValueOrDefault(r.ConnectionId) == provider).ToList();
                total += syncs.Count;
                items.AddRange(syncs.Select(r => new ActivityItem(r.Id.ToString(), conns.GetValueOrDefault(r.ConnectionId, "?"), names.GetValueOrDefault(r.ConnectionId), "sync", r.StartedAt,
                    r.Trigger, null, null, r.Status, r.FinishedAt is null ? null : (long)(r.FinishedAt.Value - r.StartedAt).TotalMilliseconds, null, null,
                    new JsonObject { ["costLines"] = r.CostLines, ["usageLines"] = r.UsageLines, ["resources"] = r.Resources, ["activities"] = r.Activities, ["error"] = r.Error, ["from"] = r.RangeFrom.ToString("yyyy-MM-dd"), ["to"] = r.RangeTo.ToString("yyyy-MM-dd"), ["warnings"] = JsonNode.Parse(r.WarningsJson) })));
            }
            if (provider != CostProviders.App && kind is null or "alert" && string.IsNullOrWhiteSpace(q))
            {
                var alerts = await db.Alerts.AsNoTracking().Where(x => x.OrgId == user.OrgId && x.CreatedAt >= fs && x.CreatedAt < ts && (connectionId == null || x.ConnectionId == connectionId)).ToListAsync(ct);
                total += alerts.Count;
                items.AddRange(alerts.Select(x => new ActivityItem(x.Id.ToString(), "", names.GetValueOrDefault(x.ConnectionId), "alert", x.CreatedAt, $"{x.Percent}%", x.Month, null,
                    x.AcknowledgedAt is null ? "open" : "acknowledged", null, x.SpentUsd, null, new JsonObject { ["budgetUsd"] = x.BudgetUsd, ["forecastUsd"] = x.ForecastUsd })));
            }
            var pageItems = items.OrderByDescending(x => x.At).Skip((p - 1) * size).Take(size).ToList();
            return Ok(new { total, page = p, pageSize = size, items = pageItems });
        });

        a.MapPost("/alerts/{id:guid}/ack", async (Guid id, CostsDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.CostsAlerts);
            var alert = await db.Alerts.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("cảnh báo");
            alert.AcknowledgedAt ??= clock.UtcNow; alert.AcknowledgedBy ??= user.UserId;
            await db.SaveChangesAsync(ct);
            return Ok(new { ok = true });
        });
    }

    public sealed record ActivityItem(string Id, string Provider, string? Connection, string Kind, DateTimeOffset At, string Title, string? Resource,
        string? Actor, string? Status, long? DurationMs, decimal? CostUsd, string? Url, JsonNode? Details);

    private static async Task<Dictionary<string, string?>> TestAsync(CostSync sync, CostConnection c, string? secret, IClock clock, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        try { return await sync.Source(c.Provider).TestAsync(sync.Context(c, secret, today, today, ct)); }
        catch (CostSourceException ex) { throw AppException.BadRequest("connection_failed", ex.Message, new { ex.Code }); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw AppException.BadRequest("connection_failed", $"Không kết nối được tới dịch vụ: {ex.Message}", new { Code = "network" });
        }
    }

    private static void Apply(CostConnection c, ConnectionRequest req, ICostSource source, bool creating)
    {
        if (req.Name is not null)
        {
            var name = req.Name.Trim();
            if (name.Length is < 1 or > 80) throw AppException.BadRequest("invalid_name", "Tên kết nối cần 1–80 ký tự.");
            c.Name = name;
        }
        else if (creating) c.Name = source.Provider;
        if (req.Settings is not null || creating)
        {
            var settings = new JsonObject();
            foreach (var key in source.Settings)
                if (req.Settings?.GetValueOrDefault(key) is { } v && v.Trim() is { Length: > 0 } tv)
                {
                    if (tv.Length > 400) throw AppException.BadRequest("invalid_setting", $"Giá trị {key} quá dài.");
                    settings[key] = tv;
                }
            foreach (var key in source.RequiredSettings)
                if (settings[key] is null) throw AppException.BadRequest("setting_required", $"Thiếu thông tin bắt buộc: {key}.", new { key });
            c.SettingsJson = settings.ToJsonString();
        }
        if (req.Enabled is { } en) c.Enabled = en;
        if (req.SyncIntervalHours is { } h) c.SyncIntervalHours = h is >= 1 and <= 168 ? h : throw AppException.BadRequest("invalid_interval", "Chu kỳ đồng bộ từ 1 đến 168 giờ.");
        if (req.BackfillDays is { } d) c.BackfillDays = d is >= 1 and <= 365 ? d : throw AppException.BadRequest("invalid_backfill", "Lấy dữ liệu cũ từ 1 đến 365 ngày.");
        if (req.ClearBudget == true) c.MonthlyBudgetUsd = null;
        else if (req.MonthlyBudgetUsd is { } bud) c.MonthlyBudgetUsd = bud >= 0 ? bud : throw AppException.BadRequest("invalid_budget", "Ngân sách không được âm.");
        if (req.AlertPercent is { } ap) c.AlertPercent = ap is >= 1 and <= 99 ? ap : throw AppException.BadRequest("invalid_alert", "Ngưỡng cảnh báo từ 1 đến 99%.");
    }

    private static async Task<object> DescribeAsync(CostConnection c, DbSecretStore store, decimal? mtd, CostSyncRun? lastRun, IClock clock, CancellationToken ct)
    {
        var secret = c.SecretRef is null ? null : await store.DescribeAsync(c.SecretRef, ct);
        return new
        {
            c.Id, c.Provider, c.Name, settings = JsonNode.Parse(c.SettingsJson), account = JsonNode.Parse(c.AccountJson), c.Enabled, c.SyncIntervalHours, c.BackfillDays,
            c.MonthlyBudgetUsd, c.AlertPercent, c.Status, c.LastError, warnings = Json.Deserialize(c.WarningsJson, Array.Empty<string>()),
            c.LastSyncAt, c.LastSuccessAt, c.NextSyncAt, c.DataFrom, c.DataTo, c.CreatedAt, c.UpdatedAt,
            secret = secret is null ? null : new { secret.Source, secret.Hint, secret.UpdatedAt },
            mtdCostUsd = mtd,
            lastRun = lastRun is null ? null : new { lastRun.Status, lastRun.StartedAt, lastRun.FinishedAt, lastRun.Error },
        };
    }

    private static IQueryable<CostLine> Filter(IQueryable<CostLine> q, string? provider, Guid? connectionId)
    {
        if (!string.IsNullOrEmpty(provider)) q = q.Where(l => l.Provider == provider);
        if (connectionId is not null) q = q.Where(l => l.ConnectionId == connectionId);
        return q;
    }

    private static (DateOnly From, DateOnly To) Range(DateOnly? from, DateOnly? to, IClock clock)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var t = to ?? today;
        var f = from ?? t.AddDays(-29);
        if (f > t) (f, t) = (t, f);
        if (t.DayNumber - f.DayNumber > 400) f = t.AddDays(-400);
        return (f, t);
    }

    private static DateOnly MonthStart(IClock clock) => new(clock.UtcNow.Year, clock.UtcNow.Month, 1);
    private static DateTimeOffset Start(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateOnly BucketOf(DateOnly d, string gran) => gran switch
    {
        "month" => new DateOnly(d.Year, d.Month, 1),
        "week" => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
        _ => d,
    };

    private static List<DateOnly> Buckets(DateOnly f, DateOnly t, string gran)
    {
        var list = new List<DateOnly>();
        for (var b = BucketOf(f, gran); b <= t; b = gran switch { "month" => b.AddMonths(1), "week" => b.AddDays(7), _ => b.AddDays(1) }) list.Add(b);
        return list;
    }

    private static string GroupKey(CostLine l, string g, Dictionary<Guid, string> names) => g switch
    {
        "service" => $"{l.Provider}:{l.Service}",
        "resource" => $"{l.Provider}:{l.ResourceName ?? l.ResourceId ?? "—"}",
        "model" => l.Model ?? "—",
        "sku" => $"{l.Provider}:{l.Sku}",
        "connection" => names.GetValueOrDefault(l.ConnectionId, l.Provider),
        "region" => l.Region ?? "—",
        _ => l.Provider,
    };

    private static string Csv(object? v)
    {
        var s = v switch { null => "", decimal d => d.ToString(CultureInfo.InvariantCulture), _ => v.ToString() ?? "" };
        // Spreadsheet formula injection: values starting with = + - @ are prefixed.
        if (s.Length > 0 && "=+-@".Contains(s[0]) && !decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }
}

public sealed record ConnectionRequest(
    string? Provider, string? Name, string? Secret, Dictionary<string, string>? Settings, bool? Enabled, int? SyncIntervalHours, int? BackfillDays,
    decimal? MonthlyBudgetUsd, bool? ClearBudget, int? AlertPercent, bool? RemoveSecret);

public sealed record SyncRequest(DateOnly? From);
