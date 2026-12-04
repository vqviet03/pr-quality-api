using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Review;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Platform;
using PrQuality.Shared.Storage;
using PrQuality.Usage;

namespace PrQuality.Api;

public static class AdminEndpoints
{
    private static object Ok(object? data) => new { data };

    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        var a = app.MapGroup("/v1/admin");

        // Secrets (API keys, OAuth client secrets, webhook secrets): set in the portal, encrypted at rest, never returned.
        a.MapGet("/secrets", async (DbSecretStore store, AccessDbContext access, AiDbContext ai, AccessPolicy policy, ICurrentUser user, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SecretsManage);
            var usedBy = new Dictionary<string, List<string>>();
            void Use(string? name, string what) { if (!string.IsNullOrWhiteSpace(name)) (usedBy.TryGetValue(name, out var l) ? l : usedBy[name] = []).Add(what); }
            foreach (var g in await access.GitServers.AsNoTracking().ToListAsync(ct))
            {
                Use(g.OAuthClientSecretRef, $"git:{g.Name}:oauth");
                Use(g.WebhookSecretRef, $"git:{g.Name}:webhook");
                Use(g.AppTokenSecretRef, $"git:{g.Name}:app_token");
            }
            foreach (var p in await ai.Providers.AsNoTracking().Where(p => p.OrgId == user.OrgId).ToListAsync(ct)) Use(p.ApiKeySecretRef, $"ai:{p.Name}:api_key");
            foreach (var n in await store.StoredNamesAsync(ct)) usedBy.TryAdd(n, []);
            var list = new List<object>();
            foreach (var (name, uses) in usedBy.OrderBy(x => x.Key))
            {
                var info = await store.DescribeAsync(name, ct);
                list.Add(new { info.Name, info.Source, info.Hint, info.UpdatedAt, usedBy = uses });
            }
            return Ok(list);
        });

        a.MapPut("/secrets/{name}", async (string name, SecretValueRequest req, DbSecretStore store, AccessPolicy policy, ICurrentUser user, IAuditSink audit, IConfiguration config,
            PrQuality.Projects.WebhookInstaller webhooks, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SecretsManage);
            if (name.StartsWith("runbox-", StringComparison.Ordinal) && !MockCoverage.ConfiguredAllowed(config))
                throw AppException.Conflict("runner_mock_only", ExecutionEndpoints.MockOnlyMessage);
            await store.SetAsync(name, req.Value ?? "", user.UserId, ct);
            await audit.WriteAsync("secret.updated", "secret", name);
            // A webhook secret changed: update the webhook on every repository that uses it, so Git keeps reaching the app.
            var webhooks0 = await webhooks.SyncForSecretAsync(name, ct);
            var info = await store.DescribeAsync(name, ct);
            return Ok(new { info.Name, info.Source, info.Hint, info.UpdatedAt, webhooks = webhooks0 });
        });

        a.MapDelete("/secrets/{name}", async (string name, DbSecretStore store, AccessPolicy policy, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SecretsManage);
            if (!await store.DeleteAsync(name, ct)) throw AppException.NotFoundOrForbidden("khóa");
            await audit.WriteAsync("secret.deleted", "secret", name);
            return Ok(await store.DescribeAsync(name, ct));
        });

        a.MapGet("/providers", async (AiDbContext db, AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            var list = await db.Providers.AsNoTracking().Where(p => p.OrgId == user.OrgId).OrderBy(p => p.Priority).ToListAsync();
            var recent = await db.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId).OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync();
            return Ok(new
            {
                roles = AgentRole.All.Select(r => new { r.Name, r.PromptVersion, r.DataClasses, r.Tools, r.MaxTokens, r.MaxToolCalls, timeoutSeconds = r.Timeout.TotalSeconds }),
                providers = list.Select(p => new
                {
                    p.Id, p.Name, p.Kind, p.DefaultModel, taskModels = Json.Deserialize(p.TaskModelsJson, new Dictionary<string, string>()), dataClasses = Json.Deserialize(p.DataClassesJson, Array.Empty<string>()),
                    p.Priority, p.Enabled, p.ApiKeySecretRef, p.InputPricePerMTok, p.OutputPricePerMTok, p.UpdatedAt,
                    modelPrices = Json.Deserialize(p.ModelPricesJson, new Dictionary<string, ModelPrice>()),
                    lastError = recent.FirstOrDefault(r => r.ProviderName == p.Name && r.Status == "Failed")?.Error,
                    lastSuccess = recent.FirstOrDefault(r => r.ProviderName == p.Name && r.Status == "Succeeded")?.CreatedAt,
                }),
            });
        });

        // Models with list prices, one-click presets and this organization's monthly token use per role (for the cost estimate).
        a.MapGet("/ai/catalog", async (AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            var since = clock.UtcNow.AddDays(-30);
            var runs = await db.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= since && r.Status == "Succeeded")
                .GroupBy(r => r.Role)
                .Select(g => new { role = g.Key, calls = g.Count(), input = g.Sum(x => x.InputTokens), output = g.Sum(x => x.OutputTokens), cacheWrite = g.Sum(x => x.CacheWriteTokens), cacheRead = g.Sum(x => x.CacheReadTokens) })
                .ToListAsync();
            // A month of real use is a better estimate than the demo profile; with too few calls the demo profile is shown.
            var own = runs.Sum(r => r.calls) >= 20;
            return Ok(new
            {
                models = ModelCatalog.Models,
                presets = ModelCatalog.Presets,
                cacheWriteFactor = ModelCatalog.CacheWriteFactor,
                roles = AgentRole.All.Select(r => r.Name),
                usage = new
                {
                    source = own ? "last_30_days" : "demo",
                    perRole = own
                        ? runs.ToDictionary(r => r.role, r => new TokenUsage(r.input, r.output, r.cacheWrite, r.cacheRead))
                        : ModelCatalog.DemoMonth.ToDictionary(kv => kv.Key, kv => kv.Value),
                },
            });
        });

        a.MapGet("/ai/settings", async (AiDbContext db, AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            var s = await db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.OrgId == user.OrgId) ?? new AiSettings { OrgId = user.OrgId };
            return Ok(new { s.ReviewContextTokens, s.ReviewToolCalls, defaults = new { AiSettings.Defaults.ReviewContextTokens, AiSettings.Defaults.ReviewToolCalls } });
        });

        a.MapPut("/ai/settings", async (AiSettingsRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            if (req.ReviewContextTokens is < 0 or > 200_000 || req.ReviewToolCalls is < 0 or > 12)
                throw AppException.BadRequest("invalid_settings", "Ngữ cảnh review từ 0 đến 200.000 token; số lần đọc thêm từ 0 đến 12.");
            var s = await db.Settings.FirstOrDefaultAsync(x => x.OrgId == user.OrgId);
            if (s is null) { s = new AiSettings { OrgId = user.OrgId }; db.Settings.Add(s); }
            var before = new { s.ReviewContextTokens, s.ReviewToolCalls };
            s.ReviewContextTokens = req.ReviewContextTokens; s.ReviewToolCalls = req.ReviewToolCalls; s.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync("ai_settings.updated", "ai_settings", user.OrgId.ToString(), new { before, after = new { s.ReviewContextTokens, s.ReviewToolCalls } });
            return Ok(new { s.ReviewContextTokens, s.ReviewToolCalls });
        });

        a.MapPut("/providers/{id:guid}", async (Guid id, ProviderRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            var p = id == Guid.Empty ? null : await db.Providers.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId);
            if (p is null) { p = new AiProvider { Id = Guid.NewGuid(), OrgId = user.OrgId }; db.Providers.Add(p); }
            if (req.Kind is not ("anthropic" or "gemini" or "fixture")) throw AppException.BadRequest("invalid_kind", "Loại nhà cung cấp không hỗ trợ.");
            var invalid = req.DataClasses.Except([DataClass.PrText, DataClass.Source, DataClass.Logs, DataClass.Screenshots, DataClass.Chat]).ToList();
            if (invalid.Count > 0) throw AppException.BadRequest("invalid_data_class", "Loại dữ liệu không hợp lệ.", invalid);
            if (string.IsNullOrWhiteSpace(req.DefaultModel) || (req.TaskModels ?? new()).Values.Any(string.IsNullOrWhiteSpace))
                throw AppException.BadRequest("invalid_model", "Chọn model cho nhà cung cấp và cho từng loại việc.");
            if ((req.ModelPrices ?? new()).Values.Any(x => x.Input < 0 || x.Output < 0 || x.CacheRead < 0) || req.InputPricePerMTok < 0 || req.OutputPricePerMTok < 0)
                throw AppException.BadRequest("invalid_price", "Giá không được âm.");
            var before = new { p.Name, p.Kind, p.DefaultModel, taskModels = p.TaskModelsJson, modelPrices = p.ModelPricesJson, p.Enabled, p.Priority, p.InputPricePerMTok, p.OutputPricePerMTok };
            var taskModels = (req.TaskModels ?? new()).Where(kv => AgentRole.All.Any(r => r.Name == kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
            p.Name = req.Name; p.Kind = req.Kind; p.DefaultModel = req.DefaultModel.Trim(); p.TaskModelsJson = Json.Serialize(taskModels);
            p.ModelPricesJson = Json.Serialize(req.ModelPrices ?? new());
            p.DataClassesJson = Json.Serialize(req.DataClasses); p.Priority = req.Priority; p.Enabled = req.Enabled; p.ApiKeySecretRef = req.ApiKeySecretRef;
            p.InputPricePerMTok = req.InputPricePerMTok; p.OutputPricePerMTok = req.OutputPricePerMTok; p.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync("ai_provider.updated", "ai_provider", p.Id.ToString(), new
            {
                before,
                after = new { p.Name, p.Kind, p.DefaultModel, taskModels = p.TaskModelsJson, modelPrices = p.ModelPricesJson, p.Enabled, p.Priority, p.InputPricePerMTok, p.OutputPricePerMTok },
                req.DataClasses,
            });
            return Ok(new { p.Id });
        });

        a.MapGet("/usage", async (DateTimeOffset? from, DateTimeOffset? to, UsageDbContext db, AiDbContext ai, ProjectsDbContext projects, AccessPolicy policy, ICurrentUser user, IClock clock) =>
        {
            await policy.RequireAsync(Permissions.UsageView);
            var start = from ?? new DateTimeOffset(clock.UtcNow.Year, clock.UtcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
            var end = to ?? clock.UtcNow.AddDays(1);
            var recs = await db.Records.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= start && r.CreatedAt < end).ToListAsync();
            var repos = await projects.Repos.AsNoTracking().Where(r => r.OrgId == user.OrgId).ToDictionaryAsync(r => r.Id, r => r.Owner + "/" + r.Name);
            var quotas = await db.Quotas.AsNoTracking().Where(q => q.OrgId == user.OrgId).ToListAsync();
            var runs = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= start).OrderByDescending(r => r.CreatedAt).Take(50).ToListAsync();
            return Ok(new
            {
                from = start, to = end,
                totals = recs.GroupBy(r => r.Kind).Select(g => new { kind = g.Key, quantity = g.Sum(x => x.Quantity), costUsd = g.Sum(x => x.CostUsd) }),
                byModel = recs.Where(r => r.Kind == "ai_tokens").GroupBy(r => new { r.Provider, r.Model }).Select(g => new { g.Key.Provider, g.Key.Model, tokens = g.Sum(x => x.Quantity), costUsd = g.Sum(x => x.CostUsd), calls = g.Count() }),
                byRepo = recs.Where(r => r.RepoId != null).GroupBy(r => r.RepoId!.Value).Select(g => new { repo = repos.GetValueOrDefault(g.Key, "?"), tokens = g.Where(x => x.Kind == "ai_tokens").Sum(x => x.Quantity), runnerSeconds = g.Where(x => x.Kind == "runner_seconds").Sum(x => x.Quantity), costUsd = g.Sum(x => x.CostUsd) }),
                daily = recs.GroupBy(r => r.CreatedAt.UtcDateTime.Date).OrderBy(g => g.Key).Select(g => new { day = g.Key, costUsd = g.Sum(x => x.CostUsd), tokens = g.Where(x => x.Kind == "ai_tokens").Sum(x => x.Quantity) }),
                quotas = quotas.Select(q => new { q.Id, q.Kind, q.Limit, repo = q.RepoId is null ? null : repos.GetValueOrDefault(q.RepoId.Value), q.RepoId,
                    used = q.Kind == "ai_cost_usd" ? recs.Where(r => r.Kind == "ai_tokens" && (q.RepoId == null || r.RepoId == q.RepoId)).Sum(r => r.CostUsd) : recs.Where(r => r.Kind == q.Kind && (q.RepoId == null || r.RepoId == q.RepoId)).Sum(r => r.Quantity) }),
                agentRuns = runs.Select(r => new { r.Id, r.Role, r.ProviderName, r.Model, r.PromptVersion, r.InputTokens, r.OutputTokens, r.CostUsd, r.Status, r.Error, r.DurationMs, r.FallbackFrom, r.CreatedAt, repo = r.RepoId is null ? null : repos.GetValueOrDefault(r.RepoId.Value) }),
            });
        });

        a.MapPut("/quotas", async (QuotaRequest[] req, UsageDbContext db, AccessPolicy policy, ICurrentUser user, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.ProvidersManage);
            if (req.Any(q => q.Kind is not ("ai_tokens" or "ai_cost_usd" or "runner_seconds" or "map_index") || q.Limit < 0)) throw AppException.BadRequest("invalid_quota", "Hạn mức không hợp lệ.");
            db.Quotas.RemoveRange(db.Quotas.Where(q => q.OrgId == user.OrgId));
            db.Quotas.AddRange(req.Select(q => new Quota { Id = Guid.NewGuid(), OrgId = user.OrgId, RepoId = q.RepoId, Kind = q.Kind, Limit = q.Limit }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("quota.updated", "quota", null, req);
            return Ok(new { ok = true });
        });

        a.MapGet("/audit", async (string? action, string? actor, Guid? repoId, DateTimeOffset? from, DateTimeOffset? to, int? page, UsageDbContext db, AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(Permissions.AuditView);
            var q = db.Audit.AsNoTracking().Where(x => x.OrgId == user.OrgId);
            if (!string.IsNullOrEmpty(action)) q = q.Where(x => x.Action.StartsWith(action));
            if (!string.IsNullOrEmpty(actor)) q = q.Where(x => EF.Functions.ILike(x.ActorLabel, $"%{actor}%"));
            if (repoId is not null) q = q.Where(x => x.RepoId == repoId);
            if (from is not null) q = q.Where(x => x.CreatedAt >= from);
            if (to is not null) q = q.Where(x => x.CreatedAt < to);
            var p = Math.Max(1, page ?? 1);
            return Ok(new { total = await q.CountAsync(), page = p, items = await q.OrderByDescending(x => x.CreatedAt).Skip((p - 1) * 50).Take(50).Select(x => new { x.Id, x.Action, x.ActorLabel, x.TargetType, x.TargetId, x.RepoId, details = x.DetailsJson, x.Ip, x.CreatedAt }).ToListAsync() });
        });

        a.MapGet("/retention", async (UsageDbContext db, ExecutionDbContext execution, AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(Permissions.RetentionManage);
            var stats = await execution.Artifacts.AsNoTracking().Where(x => x.OrgId == user.OrgId).GroupBy(x => x.Kind)
                .Select(g => new { kind = g.Key, count = g.Count(x => x.DeletedAt == null), bytes = g.Where(x => x.DeletedAt == null).Sum(x => x.Size), expired = g.Count(x => x.DeletedAt != null) }).ToListAsync();
            return Ok(new { policies = await db.Retention.AsNoTracking().Where(r => r.OrgId == user.OrgId).ToListAsync(), stats });
        });

        a.MapPut("/retention", async (RetentionRequest[] req, UsageDbContext db, AccessPolicy policy, ICurrentUser user, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.RetentionManage);
            if (req.Any(r => r.TtlDays is < 1 or > 365)) throw AppException.BadRequest("invalid_ttl", "Thời hạn lưu phải từ 1 đến 365 ngày.");
            db.Retention.RemoveRange(db.Retention.Where(r => r.OrgId == user.OrgId));
            db.Retention.AddRange(req.Select(r => new RetentionPolicy { Id = Guid.NewGuid(), OrgId = user.OrgId, ArtifactKind = r.ArtifactKind, TtlDays = r.TtlDays, StoreForPassedRuns = r.StoreForPassedRuns }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("retention.updated", "retention", null, req);
            return Ok(new { ok = true });
        });

        a.MapGet("/health", async (IServiceProvider sp, JobsDbContext jobs, AccessDbContext access, ExecutionDbContext execution, AiDbContext ai, AccessPolicy policy, ICurrentUser user, IClock clock) =>
        {
            await policy.RequireAsync(Permissions.OpsHealth);
            var modules = new List<object>();
            foreach (var reg in sp.GetServices<PrQuality.Shared.Data.ModuleRegistration>())
            {
                var db = (Microsoft.EntityFrameworkCore.DbContext)sp.GetRequiredService(reg.ContextType);
                bool ok; try { ok = await db.Database.CanConnectAsync(); } catch { ok = false; }
                modules.Add(new { reg.Module, ok });
            }
            var now = clock.UtcNow;
            var queued = await jobs.Jobs.AsNoTracking().Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Waiting).Select(j => new { j.Kind, j.CreatedAt, j.Status }).ToListAsync();
            var running = await jobs.Jobs.AsNoTracking().CountAsync(j => j.Status == JobStatus.Running && j.LeaseUntil > now);
            var failed24 = await jobs.Jobs.AsNoTracking().CountAsync(j => j.Status == JobStatus.Failed && j.UpdatedAt > now.AddDays(-1));
            var retries = await jobs.Jobs.AsNoTracking().Where(j => j.UpdatedAt > now.AddDays(-1)).SumAsync(j => (int?)Math.Max(0, j.Attempt - 1)) ?? 0;
            var servers = await access.GitServers.AsNoTracking().Select(s => new { s.Name, s.Enabled, s.LastProbeAt, s.LastProbeError, s.CapabilitiesJson }).ToListAsync();
            var aiRuns = await ai.AgentRuns.AsNoTracking().Where(r => r.CreatedAt > now.AddHours(-24)).Select(r => new { r.Status, r.DurationMs }).ToListAsync();
            return Ok(new
            {
                modules,
                queue = new { queued = queued.Count, running, failed24h = failed24, retries24h = retries, oldestSeconds = queued.Count == 0 ? 0 : (now - queued.Min(q => q.CreatedAt)).TotalSeconds, byKind = queued.GroupBy(q => q.Kind).Select(g => new { kind = g.Key, n = g.Count() }) },
                runbox = new { active = await execution.Sessions.CountAsync(s => s.Status != "Ended"), runs = await execution.Runs.CountAsync(r => r.Status == "Running" || r.Status == "Preparing") },
                ai = new { calls24h = aiRuns.Count, failed24h = aiRuns.Count(r => r.Status == "Failed"), p95Ms = aiRuns.Count == 0 ? 0 : aiRuns.Select(r => r.DurationMs).Order().ElementAt((int)(aiRuns.Count * 0.95 - 0.01)) },
                gitServers = servers.Select(s => new { s.Name, s.Enabled, s.LastProbeAt, s.LastProbeError, capabilities = Json.Deserialize(s.CapabilitiesJson, new Dictionary<string, bool>()) }),
                artifacts = new { bytes = await execution.Artifacts.Where(x => x.DeletedAt == null).SumAsync(x => (long?)x.Size) ?? 0, count = await execution.Artifacts.CountAsync(x => x.DeletedAt == null) },
            });
        });

        a.MapGet("/jobs", async (string? status, JobsDbContext jobs, AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(Permissions.OpsHealth);
            var q = jobs.Jobs.AsNoTracking().Where(j => j.OrgId == user.OrgId);
            if (!string.IsNullOrEmpty(status)) q = q.Where(j => j.Status == status);
            return Ok(await q.OrderByDescending(j => j.UpdatedAt).Take(100).Select(j => new { j.Id, j.Kind, j.Status, j.Attempt, j.MaxAttempts, j.Error, j.WaitReason, j.RunAfter, j.CreatedAt, j.UpdatedAt, j.LeaseOwner, j.CancelRequested }).ToListAsync());
        });

        a.MapPost("/jobs/{id:guid}/retry", async (Guid id, JobsDbContext jobs, AccessPolicy policy, ICurrentUser user, IClock clock, Notifier notifier, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.OpsHealth);
            var n = await jobs.Jobs.Where(j => j.Id == id && j.OrgId == user.OrgId && j.Status == JobStatus.Failed)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.RunAfter, clock.UtcNow).SetProperty(j => j.Attempt, 0));
            if (n == 0) throw AppException.Conflict("not_failed", "Chỉ thử lại được job đã thất bại.");
            notifier.Publish("jobs");
            await audit.WriteAsync("job.retried", "job", id.ToString());
            return Ok(new { ok = true });
        });
    }
}

/// <summary>Applies retention policies and deletes expired artifacts (screenshots, traces, logs).</summary>
public sealed class ArtifactJanitor(IServiceScopeFactory scopes, IClock clock, IConfiguration config, ILogger<ArtifactJanitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
                var usage = scope.ServiceProvider.GetRequiredService<UsageDbContext>();
                var store = scope.ServiceProvider.GetRequiredService<IArtifactStore>();
                foreach (var p in await usage.Retention.AsNoTracking().ToListAsync(stop))
                    await db.Artifacts.Where(a => a.OrgId == p.OrgId && a.Kind == p.ArtifactKind && a.DeletedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAt, a => a.CreatedAt.AddDays(p.TtlDays)), stop);
                var now = clock.UtcNow;
                // Files of Runbox sessions that no longer exist (removed history) go too.
                foreach (var a in await db.Artifacts.Where(a => a.DeletedAt == null && (a.ExpiresAt < now || a.SessionId != null && !db.Sessions.Any(x => x.Id == a.SessionId))).Take(500).ToListAsync(stop))
                {
                    await store.DeleteAsync(a.StorageKey, stop);
                    a.DeletedAt = now;
                }
                await db.SaveChangesAsync(stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "Janitor failed"); }
            await Task.Delay(TimeSpan.FromMinutes(config.GetValue("Storage:JanitorMinutes", 360)), stop).ContinueWith(_ => { });
        }
    }
}

public sealed record AiSettingsRequest(int ReviewContextTokens, int ReviewToolCalls);
public sealed record ProviderRequest(string Name, string Kind, string DefaultModel, Dictionary<string, string>? TaskModels, string[] DataClasses, int Priority, bool Enabled, string? ApiKeySecretRef, decimal InputPricePerMTok, decimal OutputPricePerMTok, Dictionary<string, ModelPrice>? ModelPrices = null);
public sealed record QuotaRequest(string Kind, decimal Limit, Guid? RepoId);
public sealed record RetentionRequest(string ArtifactKind, int TtlDays, bool StoreForPassedRuns);

public sealed record SecretValueRequest(string? Value);
