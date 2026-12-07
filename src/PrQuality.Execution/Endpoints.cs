using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Storage;
using PrQuality.Shared.Text;

namespace PrQuality.Execution;

public static class ExecutionEndpoints
{
    private static object Ok(object? data) => new { data };

    public static object RunDto(Run r, Repository? repo = null) => new
    {
        r.Id, r.RepoId, repo = repo?.FullName, r.PrId, r.PrNumber, r.Kind, r.Status, r.HeadSha, r.VersionLabel, r.TriggeredBy, r.Error,
        r.CreatedAt, r.StartedAt, r.EndedAt, r.ReviewRunId, r.SolutionId, r.DraftVersion, r.RunnerId, r.InputWaitSince,
        privateRun = r.PrivateOwnerId != null, inputs = Json.Deserialize(r.InputsJson, new List<RunboxInput>()),
        results = Json.Deserialize(r.ResultsJson, new List<ScenarioResult>()),
        decision = r.Status == "WaitingDecision" ? Json.Deserialize<RetryDecision?>(r.DecisionJson, null) : null,
    };

    public static object ArtifactDto(Artifact a, ArtifactService svc, Guid userId) => new
    {
        a.Id, a.Kind, a.Name, a.ContentType, a.Size, a.CommitSha, a.VersionLabel, a.RunId, a.SessionId, a.CreatedAt, a.ExpiresAt,
        visual = Json.Deserialize<VisualEvidence?>(a.VisualJson, null),
        expired = a.DeletedAt is not null, url = a.DeletedAt is null ? svc.SignedUrl(a, userId) : null,
    };

    public static void MapExecution(this IEndpointRouteBuilder app)
    {
        var runs = app.MapGroup("/v1/runs");

        runs.MapGet("", async (Guid? repoId, string? status, int? page, RepoAuthorizer auth, ExecutionDbContext db, ProjectsDbContext projects, ICurrentUser user) =>
        {
            var readable = (await auth.ReadableAsync()).ToDictionary(a => a.Repo.Id, a => a.Repo);
            var ids = readable.Keys.Where(k => repoId is null || k == repoId).ToList();
            var q = db.Runs.AsNoTracking().Where(r => ids.Contains(r.RepoId) && (r.PrivateOwnerId == null || r.PrivateOwnerId == user.UserId));
            if (!string.IsNullOrEmpty(status)) q = q.Where(r => r.Status == status);
            var p = Math.Max(1, page ?? 1);
            var items = await q.OrderByDescending(r => r.CreatedAt).Skip((p - 1) * 20).Take(20).ToListAsync();
            return Ok(new { total = await q.CountAsync(), page = p, pageSize = 20, items = items.Select(r => RunDto(r, readable[r.RepoId])) });
        });

        // RUN-02: start verification with chosen scenarios.
        runs.MapPost("", async (StartRunRequest req, RepoAuthorizer auth, ProjectsDbContext projects, RunService svc, ICurrentUser user, IAuditSink audit, IConfiguration config) =>
        {
            var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.PrId) ?? throw AppException.NotFoundOrForbidden("pull request");
            var a = await auth.RequireAsync(pr.RepoId, RepoAction.RunTests);
            var mode = await RunModeAsync(req.DataMode, req.Confirm, pr.RepoId, auth, config);
            var valid = await projects.Scenarios.Where(s => s.RepoId == pr.RepoId && s.Enabled && req.ScenarioIds.Contains(s.Id)).Select(s => s.Id).ToListAsync();
            if (valid.Count == 0) throw AppException.BadRequest("no_scenarios", "Chọn ít nhất một kịch bản đã cấu hình.");
            var run = await svc.CreateAsync(a.Repo, pr, pr.HeadSha, pr.HeadSha[..7], valid, user.DisplayName, null, null, null, default, privateOwnerId: mode ? user.UserId : null);
            await audit.WriteAsync("run.started", "run", run.Id.ToString(), new { pr.Number, scenarios = valid.Count }, pr.RepoId);
            return Ok(RunDto(run));
        });

        runs.MapGet("/{id:guid}", async (Guid id, RepoAuthorizer auth, ExecutionDbContext db, ArtifactService artifacts, ICurrentUser user, JobQueue jobs, IConfiguration config) =>
        {
            var r = await db.Runs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
            RequireRunOwner(r, user);
            var a = await auth.RequireAsync(r.RepoId, RepoAction.Read);
            var arts = await db.Artifacts.AsNoTracking().Where(x => x.RunId == id).OrderBy(x => x.CreatedAt).ToListAsync();
            var job = r.JobId is null ? null : await jobs.GetAsync(r.JobId.Value, default);
            return Ok(new
            {
                run = RunDto(r, a.Repo), dataModes = new { configured = MockCoverage.ConfiguredAllowed(config) && a.Actions().Contains("configure") && a.Actions().Contains("runbox"), mock = a.Actions().Contains("runbox") },
                mocks = Json.Deserialize(r.PublicMocksJson, new System.Text.Json.Nodes.JsonArray()),
                artifacts = arts.Select(x => ArtifactDto(x, artifacts, user.UserId)),
                job = job is null ? null : new { job.Status, job.Attempt, job.MaxAttempts, job.Error, job.WaitReason, job.RunAfter },
            });
        });

        runs.MapPost("/{id:guid}/retry", async (Guid id, RetryRunRequest? req, RepoAuthorizer auth, ExecutionDbContext db, ProjectsDbContext projects, RunService svc, ICurrentUser user, IConfiguration config) =>
        {
            var r = await db.Runs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
            RequireRunOwner(r, user);
            var a = await auth.RequireAsync(r.RepoId, RepoAction.RunTests);
            var mode = await RunModeAsync(req?.DataMode ?? (r.PrivateOwnerId is not null && MockCoverage.ConfiguredAllowed(config) ? "configured" : "mock"), req?.Confirm == true, r.RepoId, auth, config);
            var pr = r.PrId is null ? null : await projects.Pulls.AsNoTracking().FirstAsync(p => p.Id == r.PrId);
            var generated = Json.Deserialize(r.GeneratedJson, new List<GeneratedScenario>());
            if (generated.Any(ScenarioExecutor.HasMissingBrowserSelector))
                throw AppException.Conflict("run_plan_obsolete", "Kịch bản cũ thiếu bộ chọn giao diện. Hãy chạy lại review từ trang pull request để tạo kịch bản mới.");
            var generatedIds = generated.Select(g => g.Id).ToHashSet();
            var configured = Json.Deserialize(r.ScenarioIdsJson, new List<Guid>()).Where(id => !generatedIds.Contains(id));
            var again = await svc.CreateAsync(a.Repo, pr, r.HeadSha, r.VersionLabel, configured, $"{user.DisplayName} (thử lại)", mode ? null : r.ReviewRunId, r.SolutionId, r.DraftVersion, default,
                idempotencyKey: $"run:retry:{Guid.NewGuid()}", generated: generated, snapshot: Json.Deserialize<RunSnapshot?>(r.SnapshotJson, null),
                privateOwnerId: mode ? user.UserId : null);
            return Ok(RunDto(again));
        });

        runs.MapPost("/{id:guid}/inputs", async (Guid id, RunboxInputsRequest req, ExecutionDbContext db, ICurrentUser user,
            RepoAuthorizer auth, PersonalRuntimeInputs inputs, CancellationToken ct) =>
        {
            var run = await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
            RequireRunOwner(run, user);
            await auth.RequireAsync(run.RepoId, RepoAction.RunTests, ct);
            await auth.RequireAsync(run.RepoId, RepoAction.RunboxEnv, ct);
            if (run.PrivateOwnerId is null || run.Status != "WaitingInput")
                throw AppException.Conflict("runbox_not_waiting", "Lượt chạy này hiện không chờ cấu hình cá nhân.");
            await inputs.SaveAsync(new(run.OrgId, run.RepoId, user.UserId), Json.Deserialize(run.InputsJson, new List<RunboxInput>()), req.Values ?? [], req.ExpiresAt, ct);
            return Ok(new { status = "WaitingInput" });
        });

        // A run stopped on a failure of the runner waits for a choice: wait and retry, retry now, or stop. The job picks it up within seconds.
        runs.MapPost("/{id:guid}/decision", async (Guid id, RetryChoiceRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunLogSink logs, CancellationToken ct) =>
        {
            var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
            RequireRunOwner(run, user);
            await auth.RequireAsync(run.RepoId, RepoAction.RunTests, ct);
            if (req.Choice is not (RetryDecision.WaitRetry or RetryDecision.RetryNow or RetryDecision.Stop))
                throw AppException.BadRequest("invalid_choice", "Lựa chọn không hợp lệ.");
            if (run.Status != "WaitingDecision" || Json.Deserialize<RetryDecision?>(run.DecisionJson, null) is not { Choice: null } decision)
                throw AppException.Conflict("run_not_deciding", "Lượt chạy này hiện không chờ bạn chọn.");
            decision.Choice = req.Choice;
            decision.ChosenBy = user.UserId;
            run.DecisionJson = Json.Serialize(decision);
            await db.SaveChangesAsync(ct);
            await logs.WriteAsync(run.Id, "system", "info", "decision", $"Đã nhận lựa chọn: {decision.Options.First(o => o.Id == req.Choice).Label}.");
            return Ok(new { choice = req.Choice });
        });

        runs.MapGet("/{id:guid}/logs", async (Guid id, string? source, string? level, long? after, RepoAuthorizer auth, ExecutionDbContext db, ICurrentUser user) =>
        {
            var r = await db.Runs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
            RequireRunOwner(r, user);
            await auth.RequireAsync(r.RepoId, RepoAction.Read);
            var q = db.Logs.AsNoTracking().Where(l => l.RunId == id && l.Id > (after ?? 0));
            if (!string.IsNullOrEmpty(source)) q = q.Where(l => l.Source == source);
            if (!string.IsNullOrEmpty(level)) q = q.Where(l => l.Level == level);
            var lines = await q.OrderBy(l => l.Id).Take(2000).ToListAsync();
            // A follow-up read (after=) wants only the new lines; the totals are for the first read.
            var counts = after is > 0 ? null : await db.Logs.AsNoTracking().Where(l => l.RunId == id).GroupBy(l => new { l.Source, l.Level }).Select(g => new { g.Key.Source, g.Key.Level, n = g.Count() }).ToListAsync();
            return Ok(new { versionLabel = r.VersionLabel, lines, counts });
        });

        app.MapGet("/v1/artifacts/{id:guid}/content", async (Guid id, long exp, string sig, ExecutionDbContext db, LinkSigner signer, ICurrentUser user, RepoAuthorizer auth, IArtifactStore store) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            if (!signer.Verify($"artifact:{id}", user.UserId, exp, sig)) throw AppException.Forbidden("link_expired", "Liên kết bằng chứng đã hết hạn. Mở lại từ Portal.");
            var a = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null) ?? throw AppException.NotFoundOrForbidden("bằng chứng");
            await RequireArtifactAccessAsync(a, db, user, auth);
            var file = await store.OpenAsync(a.StorageKey) ?? throw AppException.NotFoundOrForbidden("bằng chứng");
            return Results.Stream(file.Content, file.ContentType, a.Kind == "trace" ? a.Name : null);
        });

        app.MapGet("/v1/artifacts/{id:guid}", async (Guid id, ExecutionDbContext db, RepoAuthorizer auth, ArtifactService svc, ICurrentUser user) =>
        {
            var a = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("bằng chứng");
            await RequireArtifactAccessAsync(a, db, user, auth);
            return Ok(ArtifactDto(a, svc, user.UserId));
        });

        app.MapGet("/v1/activity/runner-pools", async (ExecutionDbContext db, Access.AccessPolicy policy, ICurrentUser user, Shared.Jobs.JobsDbContext jobs, IClock clock) =>
        {
            await policy.RequireAsync(Access.Permissions.OpsHealth);
            var pools = await db.Pools.AsNoTracking().ToListAsync();
            var running = await db.Runs.CountAsync(r => r.OrgId == user.OrgId && (r.Status == "Running" || r.Status == "Preparing"));
            var sessions = await db.Sessions.CountAsync(s => s.OrgId == user.OrgId && s.Status != "Ended");
            var queued = await jobs.Jobs.AsNoTracking().Where(j => j.OrgId == user.OrgId && (j.Status == "Queued" || j.Status == "Waiting")).Select(j => j.CreatedAt).ToListAsync();
            return Ok(new
            {
                pools = pools.Select(p => new { p.Id, p.Name, p.Kind, p.Region, p.Capacity, p.Status, p.ContractVersion, p.LastHeartbeat }),
                activeRuns = running, activeSessions = sessions, queued = queued.Count,
                oldestQueuedSeconds = queued.Count == 0 ? 0 : (clock.UtcNow - queued.Min()).TotalSeconds,
            });
        });

        // Runner VM: how long it stays on after the last workspace on it ended (0 = stop at once). The VM serves the whole
        // installation, so only organization admins may change it.
        app.MapGet("/v1/admin/runner-vm", async (IServiceProvider sp, Access.AccessPolicy policy, CancellationToken ct) =>
        {
            await policy.RequireAsync(Access.Permissions.OpsHealth);
            return Ok(await RunnerVmDto(sp, ct));
        });
        app.MapPut("/v1/admin/runner-vm", async (RunnerVmRequest req, IServiceProvider sp, ExecutionDbContext db, Access.AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Access.Permissions.OpsRunnerEdit);
            if (sp.GetService<HybridRunner>() is null) throw AppException.Conflict("runner_vm_disabled", "Máy chạy thử chưa được bật cho hệ thống này.");
            if (req.IdleMinutes is < 0 or > HybridRunner.MaxIdleMinutes)
                throw AppException.BadRequest("invalid_idle_minutes", $"Thời gian chờ tắt phải từ 0 đến {HybridRunner.MaxIdleMinutes} phút.");
            if (req.MaxSessions is < 1 or > HybridRunner.MaxSessionsLimit)
                throw AppException.BadRequest("invalid_max_sessions", $"Số phiên cùng lúc phải từ 1 đến {HybridRunner.MaxSessionsLimit}.");
            if (req.MaxRetries is < 0 or > RetryAdvisor.MaxRetriesLimit)
                throw AppException.BadRequest("invalid_max_retries", $"Số lần chạy lại phải từ 0 đến {RetryAdvisor.MaxRetriesLimit}.");
            var row = await db.RunnerSettings.FirstOrDefaultAsync(s => s.Key == "vm", ct);
            if (row is null) db.RunnerSettings.Add(row = new RunnerSetting { Key = "vm" });
            row.IdleMinutes = req.IdleMinutes; row.MaxSessions = req.MaxSessions; row.MaxRetries = req.MaxRetries; row.UpdatedBy = user.UserId; row.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
            sp.GetService<RunnerVmSettings>()?.Forget();
            return Ok(await RunnerVmDto(sp, ct));
        });

        var runbox = app.MapGroup("/v1/runbox");
        MapRunbox(runbox);
        RunboxEnvEndpoints.MapRunboxGuide(runbox);
        app.MapRunboxEnvironments();
        app.MapRunnerHistory();
    }

    private static async Task<object> RunnerVmDto(IServiceProvider sp, CancellationToken ct)
    {
        var hybrid = sp.GetService<HybridRunner>();
        if (hybrid is null) return new { enabled = false };
        var db = sp.GetRequiredService<ExecutionDbContext>();
        var row = await db.RunnerSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "vm", ct);
        string status;
        try { status = await hybrid.VmStatusAsync(ct); } catch (Exception) { status = "UNKNOWN"; }
        var (active, waiting, idleSince) = hybrid.Usage;
        return new
        {
            enabled = true, name = hybrid.VmName, status, busy = active > 0, active, waiting, idleSince = active > 0 ? (DateTimeOffset?)null : idleSince,
            idleMinutes = row?.IdleMinutes, defaultIdleMinutes = (int)hybrid.DefaultIdle.TotalMinutes, maxIdleMinutes = HybridRunner.MaxIdleMinutes,
            maxSessions = row?.MaxSessions, defaultMaxSessions = hybrid.DefaultSessions, maxSessionsLimit = HybridRunner.MaxSessionsLimit,
            maxRetries = row?.MaxRetries, defaultMaxRetries = Math.Clamp(sp.GetRequiredService<IConfiguration>().GetValue("Runner:MaxRetries", RetryAdvisor.DefaultMaxRetries), 0, RetryAdvisor.MaxRetriesLimit),
            maxRetriesLimit = RetryAdvisor.MaxRetriesLimit, decisionMinutes = sp.GetRequiredService<IConfiguration>().GetValue("Runner:DecisionMinutes", 10.0),
            cloudFallback = hybrid.HasCloudFallback,
            updatedAt = row?.UpdatedAt,
        };
    }

    public static void RequireRunOwner(Run run, ICurrentUser user)
    {
        if (!user.IsAuthenticated) throw AppException.Unauthorized();
        if (run.OrgId != user.OrgId || run.PrivateOwnerId is { } owner && owner != user.UserId)
            throw AppException.NotFoundOrForbidden("lượt chạy");
    }

    private static async Task RequireArtifactAccessAsync(Artifact a, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth)
    {
        if (a.RunId is { } runId && await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId) is { } run)
            RequireRunOwner(run, user);
        if (a.SessionId is { } sessionId && await db.Sessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.DataMode == "configured"))
            await RunboxAccess.SessionAsync(db, user, auth, sessionId, allowEnded: true);
        await auth.RequireAsync(a.RepoId, RepoAction.Read);
    }

    public const string ScopeMessage = "Runbox chỉ mở cho lỗi giao diện đã tái hiện được khi chạy app, hoặc giải pháp của lỗi đó.";

    public const string MockOnlyMessage = "Tạm thời chỉ hỗ trợ dữ liệu giả lập: runner không nhận cấu hình hay biến môi trường bí mật của người dùng.";

    private static async Task<bool> RunModeAsync(string? mode, bool confirm, Guid repoId, RepoAuthorizer auth, IConfiguration config)
    {
        if (mode is null or "mock") return false;
        if (mode == "configured" && !MockCoverage.ConfiguredAllowed(config)) throw AppException.Conflict("runner_mock_only", MockOnlyMessage);
        if (mode != "configured" || !confirm)
            throw AppException.BadRequest("runbox_data_mode", "Xác nhận dùng cấu hình cá nhân với mã nguồn của commit này.");
        await auth.RequireAsync(repoId, RepoAction.RunboxEnv);
        return true;
    }

    private static Task<RunboxSession> Owned(ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, Guid id, bool allowEnded = false) =>
        RunboxAccess.SessionAsync(db, user, auth, id, allowEnded);

    /// <param name="idleLeft">Seconds before the session stops for lack of activity (from the live presence when known).</param>
    private static object SessionDto(RunboxSession s, IClock clock, int? idleLeft = null, string? previewBase = null) => new
    {
        s.Id, s.Code, s.RepoId, s.PrId, s.PrNumber, s.CommitSha, s.FindingId, s.FindingCode, s.SolutionId, s.SolutionLabel, s.DraftVersion, s.WorkspaceVersion, s.Status, s.EndReason,
        s.CreatedAt, s.ExpiresAt, s.LastSeq, s.DataMode, remainingSeconds = s.Status == "Ended" ? 0 : idleLeft ?? Math.Max(0, (int)(s.ExpiresAt - clock.UtcNow).TotalSeconds),
        tools = Json.Deserialize(s.ToolsJson, Array.Empty<string>()), settings = Json.Deserialize(s.SettingsJson, new RunboxSettings()),
        previewBase = previewBase ?? $"/v1/runbox/{s.Id}/preview/",
        demo = DemoOf(s),
    };

    internal static RunboxDemo? DemoOf(RunboxSession s) => s.DemoJson is null or "{}" ? null : Json.Deserialize<RunboxDemo?>(s.DemoJson, null) is { Route: { Length: > 0 } } d ? d : null;

    /// <summary>The path of a preview request inside the app, without query or trailing slash ("/" for the root).</summary>
    internal static string AppPath(string? path) { var p = "/" + (path ?? "").Split('?', '#')[0].Trim('/'); return p; }

    /// <summary>Route lock: a page outside the demo's screen is not opened in the demo frame.</summary>
    internal static bool InScope(RunboxDemo demo, string? path) => AppPath(path) == AppPath(demo.Route);

    private static void MapRunbox(RouteGroupBuilder g)
    {
        // Anything a person does in a session (chat, terminal, HTTP, changes, settings…) keeps it alive. Reporting presence,
        // leaving and the app's own preview traffic do not; clicks inside the preview are reported by the page with the heartbeat.
        g.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            var req = ctx.HttpContext.Request;
            if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && req.RouteValues.TryGetValue("id", out var raw) && Guid.TryParse(raw?.ToString(), out var sid)
                && !req.Path.Value!.Contains("/preview/") && !req.Path.Value.EndsWith("/heartbeat") && !req.Path.Value.EndsWith("/close"))
                ctx.HttpContext.RequestServices.GetRequiredService<RunboxLive>().Touch(sid, ctx.HttpContext.RequestServices.GetRequiredService<IClock>().UtcNow);
            return result;
        });

        g.MapPost("", async (OpenRunboxRequest req, RepoAuthorizer auth, ProjectsDbContext projects, ExecutionDbContext db,
            IEnumerable<IDraftSource> drafts, IEnumerable<IFindingSource> findingSources, RunboxEngine engine, RunboxLive live, RunboxEvents events, ICurrentUser user, IClock clock, IConfiguration config, IAuditSink audit, IRunner runner) =>
        {
            // Runbox shows one reproduced UI bug or one of its solutions; the whole project, a branch or a whole PR is not run.
            if (req.PrId is null || req.SolutionId is null && req.FindingId is null)
                throw AppException.BadRequest("runbox_scope", ScopeMessage);
            var mode = req.DataMode ?? "profile";
            if (mode is not ("profile" or "mock" or "configured") || mode == "configured" && req.Confirm != true)
                throw AppException.BadRequest("runbox_data_mode", "Xác nhận trước khi dùng cấu hình thử nghiệm.");
            if (mode == "configured" && !MockCoverage.ConfiguredAllowed(config)) throw AppException.Conflict("runner_mock_only", MockOnlyMessage);
            var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.PrId) ?? throw AppException.NotFoundOrForbidden("pull request");
            var repoId = pr.RepoId;
            var a = await auth.RequireAsync(repoId, RepoAction.Operate);
            if (mode == "configured") await auth.RequireAsync(repoId, RepoAction.RunboxEnv);
            DraftSeed? seed = null;
            if (req.SolutionId is { } sid)
            {
                seed = await drafts.First().GetAsync(sid, req.DraftVersion, default);
                if (seed is null || seed.RepoId != repoId || seed.PrId != pr.Id)
                    throw AppException.NotFoundOrForbidden("giải pháp");
            }
            var findingId = seed?.FindingId ?? req.FindingId!.Value;
            var finding = findingSources.FirstOrDefault() is { } source ? await source.GetAsync(findingId, default) : null;
            if (finding is null || finding.PrId != pr.Id) throw AppException.NotFoundOrForbidden("phát hiện");
            if (!finding.UiReproduced) throw AppException.Conflict("runbox_scope", ScopeMessage);
            var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repoId);
            if (profile is { Enabled: false }) throw AppException.Conflict("runtime_disabled", "Runner đã được tắt trên dự án.");
            var limit = config.GetValue("Runbox:MaxActivePerUser", 2);
            if (await db.Sessions.CountAsync(s => s.OwnerUserId == user.UserId && s.Status != "Ended" && s.Status != "Failed") >= limit)
                throw new AppException(429, "runbox_limit", $"Mỗi người dùng được mở tối đa {limit} phiên Runbox cùng lúc. Dừng phiên cũ trước.");
            var rc = Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
            // Open where the finding's test reproduced it: its screen, steps and mock scenarios, scoped to that part.
            var test = finding.DemoRunId is { } demoRun && await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == demoRun) is { } run
                ? Json.Deserialize(run.GeneratedJson, new List<GeneratedScenario>()).FirstOrDefault(g => g.Id == finding.DemoScenarioId && g.Kind == "playwright") : null;
            var demo = RunboxDemo.From(finding, test, rc, seed is not null);
            var now = clock.UtcNow;
            var s = new RunboxSession
            {
                Id = Guid.NewGuid(), Code = $"RB-{Random.Shared.Next(100, 999)}{Random.Shared.Next(0, 9)}", OrgId = a.Repo.OrgId, OwnerUserId = user.UserId, RepoId = repoId, DataMode = mode,
                PrId = pr.Id, PrNumber = pr.Number, CommitSha = seed?.BaseSha ?? pr.HeadSha, FindingId = finding.Id, FindingCode = finding.Code, SolutionId = seed?.SolutionId, SolutionLabel = seed?.Label, DraftVersion = seed?.Version,
                ToolsJson = mode == "configured" ? "[\"web\"]" : profile?.ToolsJson ?? "[\"web\",\"terminal\",\"http\"]", CreatedAt = now, ExpiresAt = now + RunboxOptions.Of(config).Idle, LastHeartbeat = now, RunnerId = runner.Id,
                SettingsJson = Json.Serialize(new RunboxSettings { Route = demo.Route, Viewport = demo.Viewport }), DemoJson = Json.Serialize(demo),
            };
            db.Sessions.Add(s);
            await db.SaveChangesAsync();
            live.PresenceOf(s.Id, now);
            await audit.WriteAsync("runbox.opened", "runbox", s.Id.ToString(), new { s.Code, s.PrNumber, s.FindingCode, s.SolutionLabel, s.DraftVersion, s.DataMode }, repoId);
            _ = Task.Run(() => engine.StartAsync(s.Id, seed?.Changes, rc));
            return Ok(SessionDto(s, clock));
        });

        g.MapGet("", async (ExecutionDbContext db, ICurrentUser user, IClock clock) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var list = await db.Sessions.AsNoTracking().Where(s => s.OwnerUserId == user.UserId).OrderByDescending(s => s.CreatedAt).Take(20).ToListAsync();
            return Ok(list.Select(s => SessionDto(s, clock)));
        });

        // What runs may use: while configured mode is off, only synthetic data (mocks) and the repository's own mock modes.
        g.MapGet("/eligible", async (Guid prId, ProjectsDbContext projects, RepoAuthorizer auth, IEnumerable<IFindingSource> sources, CancellationToken ct) =>
        {
            var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prId, ct) ?? throw AppException.NotFoundOrForbidden("pull request");
            await auth.RequireAsync(pr.RepoId, RepoAction.Read);
            return Ok(new { findingIds = sources.FirstOrDefault() is { } source ? await source.UiReproducedAsync(prId, ct) : [] });
        });

        g.MapGet("/policy", (IConfiguration config) => Ok(new
        {
            configuredAllowed = MockCoverage.ConfiguredAllowed(config),
            message = MockCoverage.ConfiguredAllowed(config) ? null : MockOnlyMessage,
        }));

        g.MapGet("/{id:guid}", async (Guid id, ExecutionDbContext db, ICurrentUser user, IClock clock, ProjectsDbContext projects, RepoAuthorizer auth, RunboxLive live, IConfiguration config, LinkSigner signer) =>
        {
            var s = await Owned(db, user, auth, id, allowEnded: true);
            var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == s.RepoId);
            var scenarios = await projects.Scenarios.AsNoTracking().Where(x => x.RepoId == s.RepoId && x.Enabled).Select(x => new { x.Id, x.Name, x.Kind }).ToListAsync();
            var rc = live.Sessions.GetValueOrDefault(id)?.Config ?? Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
            // Keep the URL stable across polling. The grant also expires with the portal login and Runbox.
            var expires = new DateTimeOffset(clock.UtcNow.UtcDateTime.Date.AddDays(2));
            var (sig, exp) = signer.Sign($"runbox-preview:{id}", user.SessionId, expires - clock.UtcNow);
            var preview = $"/v1/runbox/{id}/preview/_grant/{user.SessionId}/{exp}/{sig}/";
            return Ok(new
            {
                session = SessionDto(s, clock, live.Presences.ContainsKey(s.Id) ? live.IdleLeft(s.Id, RunboxOptions.Of(config).Idle, clock.UtcNow) : null, preview), scenarios,
                decision = live.Sessions.GetValueOrDefault(id)?.Decision,
                config = new { source = new { commit = s.CommitSha, solution = s.SolutionLabel, draftVersion = s.DraftVersion }, rc.Routes, rc.Viewports, rc.ReadinessPath, rc.HotReloadGlobs, rc.StartCommand, rc.BuildCommand, resources = new { rc.CpuSeconds, rc.MemoryMb, rc.CommandTimeoutSeconds }, network = rc.Network, rc.AllowWriteResend, evidencePolicy = "Lưu ảnh/trace 30 ngày, log 30 ngày" },
            });
        });

        g.MapPost("/{id:guid}/inputs", async (Guid id, RunboxInputsRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxEngine engine) =>
        {
            var s = await Owned(db, user, auth, id);
            if (s.OwnerUserId != user.UserId || s.DataMode != "configured") throw AppException.NotFoundOrForbidden("phiên Runbox");
            await auth.RequireAsync(s.RepoId, RepoAction.RunboxEnv);
            await engine.SupplyAsync(id, req.Values ?? [], req.ExpiresAt);
            return Ok(new { status = "Restarting" });
        });

        // After a failure of the runner or the machine the session waits for a choice: wait and retry, retry now, or stop.
        g.MapPost("/{id:guid}/decision", async (Guid id, RetryChoiceRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxEngine engine) =>
        {
            var s = await Owned(db, user, auth, id);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            await engine.ChooseAsync(id, req.Choice ?? "", user.UserId);
            return Ok(new { choice = req.Choice });
        });

        g.MapPatch("/{id:guid}", async (Guid id, RunboxSettings req, ExecutionDbContext db, ICurrentUser user, IClock clock, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id);
            s.SettingsJson = Json.Serialize(req);
            await db.SaveChangesAsync();
            return Ok(SessionDto(s, clock));
        });

        // Each open view (tab) reports every 15 s, saying whether the person did something since the last report. Nothing
        // is written to the database.
        g.MapPost("/{id:guid}/heartbeat", async (Guid id, string? viewer, bool? active, ExecutionDbContext db, ICurrentUser user, IClock clock, RepoAuthorizer auth, RunboxLive live, IConfiguration config) =>
        {
            var s = await Owned(db, user, auth, id);
            var now = clock.UtcNow;
            live.Seen(s.Id, string.IsNullOrEmpty(viewer) ? $"user:{user.UserId}" : viewer[..Math.Min(64, viewer.Length)], now);
            if (active == true) live.Touch(s.Id, now);
            var left = live.IdleLeft(s.Id, RunboxOptions.Of(config).Idle, now);
            return Ok(new { s.Status, expiresAt = now.AddSeconds(left), remainingSeconds = left, s.LastSeq });
        });

        // A view leaves: its tab closed (navigator.sendBeacon, so no custom header: CSRF-exempt) or the person left the Runbox
        // screen. The session stops shortly after the last view leaves, unless another tab or person still has it open.
        g.MapPost("/{id:guid}/close", async (Guid id, string? viewer, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxLive live, IClock clock) =>
        {
            var s = await Owned(db, user, auth, id, allowEnded: true);
            live.Left(s.Id, string.IsNullOrEmpty(viewer) ? null : viewer, clock.UtcNow);
            return Ok(new { ok = true });
        });

        // Trước / Sau: run the code without the solution's draft, or with it again (hot reload or restart as for any change).
        g.MapPost("/{id:guid}/demo/side", async (Guid id, DemoSideRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxEngine engine, IEnumerable<IDraftSource> drafts) =>
        {
            var s = await Owned(db, user, auth, id);
            if (req.Side is not ("before" or "after")) throw AppException.BadRequest("demo_side", "Chọn Trước hoặc Sau.");
            if (DemoOf(s) is not { Side: { } current } demo || s.SolutionId is not { } sid)
                throw AppException.Conflict("demo_side", "Chỉ phiên của một giải pháp mới chuyển được Trước / Sau.");
            if (current == req.Side) return Ok(new { side = current, mode = "none" });
            var seed = await drafts.First().GetAsync(sid, s.DraftVersion, default) ?? throw AppException.NotFoundOrForbidden("giải pháp");
            var (version, mode) = await engine.ChangeFilesAsync(id, seed.Changes, req.Side == "before", req.Side == "before" ? $"Trước khi sửa · {seed.Label}" : $"Sau khi sửa · {seed.Label}");
            var fresh = await db.Sessions.FirstAsync(x => x.Id == id);
            fresh.DemoJson = Json.Serialize(demo with { Side = req.Side });
            await db.SaveChangesAsync();
            return Ok(new { side = req.Side, mode, version });
        });

        g.MapPost("/{id:guid}/stop", async (Guid id, ExecutionDbContext db, ICurrentUser user, RunboxEngine engine, IAuditSink audit, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id, allowEnded: true);
            await engine.StopAsync(s.Id, "stopped_by_owner");
            await audit.WriteAsync("runbox.stopped", "runbox", s.Id.ToString(), new { s.Code }, s.RepoId);
            return Ok(new { ok = true });
        });

        // Realtime: SSE with per-session sequence numbers. Reconnect with Last-Event-ID (or ?after=) replays what was missed.
        g.MapGet("/{id:guid}/events", async (Guid id, long? after, HttpContext http, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, Notifier notifier) =>
        {
            var s = await Owned(db, user, auth, id, allowEnded: true);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            var last = after ?? (long.TryParse(http.Request.Headers["Last-Event-ID"], out var l) ? l : 0);
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = http.RequestAborted;
            await http.Response.WriteAsync("retry: 2000\n\n", ct);
            var idle = Stopwatch.StartNew();
            // Events are appended in this process, which signals the topic: the database is read when something was
            // appended, and otherwise only once a minute as a safety net, so an open tab does not keep it awake.
            var read = Stopwatch.StartNew();
            var signal = notifier.Next($"runbox:{id}");
            while (!ct.IsCancellationRequested)
            {
                if (signal.IsCompleted) signal = notifier.Next($"runbox:{id}");
                read.Restart();
                var batch = await db.Events.AsNoTracking().Where(e => e.SessionId == id && e.Seq > last).OrderBy(e => e.Seq).Take(500).ToListAsync(ct);
                foreach (var e in batch)
                {
                    await http.Response.WriteAsync($"id: {e.Seq}\nevent: {e.Channel}\ndata: {Json.Serialize(new { e.Seq, e.Channel, e.Type, e.Version, e.CreatedAt, payload = System.Text.Json.JsonDocument.Parse(e.PayloadJson).RootElement })}\n\n", ct);
                    last = e.Seq;
                }
                if (batch.Count > 0) { await http.Response.Body.FlushAsync(ct); idle.Restart(); }
                if (batch.Any(e => e.Type == "session.ended")) break;
                while (!ct.IsCancellationRequested && !signal.IsCompleted && read.Elapsed < TimeSpan.FromSeconds(60))
                {
                    await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(15), ct)).ContinueWith(_ => { });
                    if (!signal.IsCompleted && idle.Elapsed >= TimeSpan.FromSeconds(15) && !ct.IsCancellationRequested)
                    {
                        await http.Response.WriteAsync(": ping\n\n", ct); await http.Response.Body.FlushAsync(ct); idle.Restart();
                    }
                }
            }
        });

        g.MapGet("/{id:guid}/events/history", async (Guid id, long? after, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth) =>
        {
            var session = await Owned(db, user, auth, id, allowEnded: true);
            await auth.RequireAsync(session.RepoId, RepoAction.Operate);
            return Ok(await db.Events.AsNoTracking().Where(e => e.SessionId == id && e.Seq > (after ?? 0)).OrderBy(e => e.Seq).Take(1000)
                .Select(e => new { e.Seq, e.Channel, e.Type, e.Version, e.CreatedAt, payload = e.PayloadJson }).ToListAsync());
        });

        // The answer streams on the chat channel from a background job; the request returns at once with the message id.
        g.MapPost("/{id:guid}/chat", async (Guid id, ChatRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxEvents events, JobQueue jobs) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            // The Runbox chat asks the AI to change code.
            await auth.RequireAsync(s.RepoId, RepoAction.AiEdit);
            if (string.IsNullOrWhiteSpace(req.Text) || req.Text.Length > 4000) throw AppException.BadRequest("invalid_message", "Tin nhắn trống hoặc quá dài.");
            var msgId = Guid.NewGuid();
            await events.AppendAsync(id, Channels.Chat, "chat.user", new { id = msgId, text = req.Text, author = user.DisplayName });
            await events.AppendAsync(id, Channels.Chat, "chat.agent_typing", new { replyTo = msgId });
            await jobs.EnqueueAsync(s.OrgId, RunboxChatHandler.JobKind, new RunboxChatPayload { SessionId = id, MessageId = msgId, Text = req.Text }, $"runbox-chat:{msgId}", $"runbox:{id}", maxAttempts: 1);
            return Results.Json(new { data = new { messageId = msgId, status = "answering" } }, statusCode: StatusCodes.Status202Accepted);
        });

        g.MapGet("/{id:guid}/changes", async (Guid id, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth) =>
        {
            await Owned(db, user, auth, id, allowEnded: true);
            var list = await db.Changes.AsNoTracking().Where(c => c.SessionId == id).OrderBy(c => c.CreatedAt).ToListAsync();
            return Ok(list.Select(c => new
            {
                c.Id, c.Code, c.Kind, c.Title, c.Status, c.ProposedBy, c.AppliedVersion, c.CreatedAt,
                request = c.RequestJson is null ? null : Json.Deserialize<HttpExchangeRequest?>(c.RequestJson, null),
                files = Json.Deserialize(c.ChangesJson, new List<FileChange>()).Select(f => new { f.Path, f.Before, f.After, diff = LineDiff.Diff(f.Before, f.After), patch = LineDiff.UnifiedPatch([f]) }),
            }));
        });

        g.MapPost("/{id:guid}/changes", async (Guid id, UserChangeRequest req, ExecutionDbContext db, ICurrentUser user, RunboxEvents events, IClock clock, RepoAuthorizer auth) =>
        {
            RequireStandardWorkspace(await Owned(db, user, auth, id));
            if (req.Kind is not ("code" or "test" or "mock" or "fixture" or "request")) throw AppException.BadRequest("invalid_kind", "Loại thay đổi không hợp lệ.");
            var change = new RunboxChange { Id = Guid.NewGuid(), SessionId = id, Code = $"C-{await db.Changes.CountAsync(c => c.SessionId == id) + 1}", Kind = req.Kind, Title = req.Title, ProposedBy = "user", ChangesJson = Json.Serialize(req.Changes ?? []), RequestJson = req.Request is null ? null : Json.Serialize(req.Request), CreatedAt = clock.UtcNow };
            db.Changes.Add(change);
            await db.SaveChangesAsync();
            await events.AppendAsync(id, Channels.Activity, "user.change_created", new { changeId = change.Id, change.Code, change.Title, status = "proposed" });
            return Ok(new { change.Id, change.Code });
        });

        g.MapPost("/{id:guid}/changes/{cid:guid}/{op}", async (Guid id, Guid cid, string op, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxEngine engine, RunboxEvents events, IServiceScopeFactory scopes) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            var c = await db.Changes.FirstOrDefaultAsync(x => x.Id == cid && x.SessionId == id) ?? throw AppException.NotFoundOrForbidden("thay đổi");
            var files = Json.Deserialize(c.ChangesJson, new List<FileChange>());
            if (op == "apply")
            {
                if (c.Status == "Applied") throw AppException.Conflict("already_applied", "Thay đổi đã được áp dụng.");
                if (files.Count == 0) { c.Status = "Applied"; await db.SaveChangesAsync(); return Ok(new { version = s.WorkspaceVersion, mode = "none" }); }
                var (version, mode) = await engine.ChangeFilesAsync(id, files, false, $"{c.Code} · {c.Title}");
                c.Status = "Applied"; c.AppliedVersion = version;
                await db.SaveChangesAsync();
                var settings = Json.Deserialize(s.SettingsJson, new RunboxSettings());
                if (settings.RerunOnChange) _ = Task.Run(() => RunboxTests.RerunAsync(scopes, id, null, $"tự chạy lại sau {c.Code}"));
                return Ok(new { version, mode });
            }
            if (op == "revert")
            {
                if (c.Status != "Applied") throw AppException.Conflict("not_applied", "Chỉ hoàn tác được thay đổi đã áp dụng.");
                var (version, mode) = await engine.ChangeFilesAsync(id, files, true, $"Hoàn tác {c.Code}");
                c.Status = "Reverted";
                await db.SaveChangesAsync();
                return Ok(new { version, mode });
            }
            if (op == "discard") { c.Status = "Discarded"; await db.SaveChangesAsync(); return Ok(new { ok = true }); }
            throw AppException.BadRequest("invalid_op", "Thao tác không hợp lệ.");
        });

        g.MapPost("/{id:guid}/terminal", async (Guid id, TerminalRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxLive live, IRunner runner, RunboxEvents events) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            var st = live.Sessions.GetValueOrDefault(id) ?? throw AppException.Conflict("runbox_not_running", "Môi trường chưa sẵn sàng.");
            if (string.IsNullOrWhiteSpace(req.Command) || req.Command.Length > 2000) throw AppException.BadRequest("invalid_command", "Lệnh trống hoặc quá dài.");
            var execId = Guid.NewGuid();
            var version = s.WorkspaceVersion;
            await events.AppendAsync(id, Channels.Env, "terminal.command", new { execId, command = req.Command, cwd = "~/workspace" }, version);
            _ = Task.Run(async () =>
            {
                var r = await runner.ExecAsync(st.Workspace, req.Command, st.Config.With(c => c.InstallNetwork = false), (stream, line) => events.AppendAsync(id, Channels.Env, "terminal.output", new { execId, stream, text = line }, version).GetAwaiter().GetResult(), CancellationToken.None);
                await events.AppendAsync(id, Channels.Env, "terminal.exit", new { execId, exitCode = r.ExitCode, timedOut = r.TimedOut, durationMs = r.DurationMs }, version);
            });
            return Ok(new { execId, version });
        });

        g.MapPost("/{id:guid}/http", async (Guid id, HttpToolRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxLive live, IRunner runner, RunboxEvents events) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            var st = live.Sessions.GetValueOrDefault(id) ?? throw AppException.Conflict("runbox_not_running", "Môi trường chưa sẵn sàng.");
            var result = await RunboxHttp.SendAsync(runner, st, req);
            await events.AppendAsync(id, Channels.Env, "http.exchange", new { request = req, response = result }, s.WorkspaceVersion);
            var settings = Json.Deserialize(s.SettingsJson, new RunboxSettings());
            if (req.Method is "GET" or "HEAD" || settings.AutoResendWrites) { st.RecentRequests.Enqueue(new(req.Method, req.Path, req.Headers, req.Body)); while (st.RecentRequests.Count > 5) st.RecentRequests.TryDequeue(out _); }
            return Ok(new { version = s.WorkspaceVersion, response = result });
        });

        g.MapPost("/{id:guid}/rerun", async (Guid id, RerunRequest req, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, IServiceScopeFactory scopes) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            await auth.RequireAsync(s.RepoId, RepoAction.Operate);
            _ = Task.Run(() => RunboxTests.RerunAsync(scopes, id, req.Target, "chạy lại thủ công"));
            return Ok(new { queued = true, version = s.WorkspaceVersion });
        });

        g.MapPost("/{id:guid}/screenshot", async (Guid id, ScreenshotRequest req, ExecutionDbContext db, ICurrentUser user, IServiceScopeFactory scopes, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id);
            RequireStandardWorkspace(s);
            _ = Task.Run(() => RunboxTests.ScreenshotAsync(scopes, id, req.Route, req.Viewport));
            return Ok(new { queued = true, version = s.WorkspaceVersion });
        });

        g.MapGet("/{id:guid}/artifacts", async (Guid id, ExecutionDbContext db, ICurrentUser user, ArtifactService svc, RepoAuthorizer auth) =>
        {
            await Owned(db, user, auth, id, allowEnded: true);
            var arts = await db.Artifacts.AsNoTracking().Where(a => a.SessionId == id).OrderByDescending(a => a.CreatedAt).ToListAsync();
            return Ok(arts.Select(a => ArtifactDto(a, svc, user.UserId)));
        });

        // The opaque preview origin cannot use the portal cookie for fetch or module assets.
        // A grant authorizes only this Runbox, and the issuing login and repo access are checked again.
        g.Map("/{id:guid}/preview/_grant/{login:guid}/{exp:long}/{sig}/{**path}", async
            (Guid id, Guid login, long exp, string sig, string? path, HttpContext http, ExecutionDbContext db,
                RepoAuthorizer auth, RunboxLive live, IRunner runner, CurrentUserAccessor user, Access.SessionService sessions, LinkSigner signer) =>
        {
            if (!signer.Verify($"runbox-preview:{id}", login, exp, sig)) throw AppException.NotFoundOrForbidden("preview");
            user.IsAuthenticated = false;
            await sessions.ResolveSignedSessionAsync(login, user, http.RequestAborted);
            return await PreviewAsync(id, path, $"/v1/runbox/{id}/preview/_grant/{login}/{exp}/{sig}/", http, db, user, auth, live, runner, true);
        });
        g.Map("/{id:guid}/preview/{**path}", (Guid id, string? path, HttpContext http, ExecutionDbContext db,
            ICurrentUser user, RepoAuthorizer auth, RunboxLive live, IRunner runner) =>
            PreviewAsync(id, path, $"/v1/runbox/{id}/preview/", http, db, user, auth, live, runner, false));
    }

    private static void RequireStandardWorkspace(RunboxSession session)
    {
        if (session.DataMode == "configured")
            throw AppException.Conflict("runbox_private_trial", "Phiên dùng cấu hình thử nghiệm chỉ bật xem trước trong trình duyệt.");
    }

    private static async Task<IResult> PreviewAsync(Guid id, string? path, string previewBase, HttpContext http,
        ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, RunboxLive live, IRunner runner, bool granted)
    {
        var s = await Owned(db, user, auth, id);
        if (granted) await auth.RequireAsync(s.RepoId, RepoAction.Operate);
        http.Response.Headers["Content-Security-Policy"] = "sandbox allow-scripts allow-forms; worker-src 'none'; frame-ancestors 'self'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "no-store";
        if (granted && http.Request.Headers.Origin == "null")
        {
            http.Response.Headers["Access-Control-Allow-Origin"] = "null";
            http.Response.Headers["Access-Control-Expose-Headers"] = string.Join(", ", PreviewResponseHeaders);
            http.Response.Headers.Vary = "Origin";
            if (HttpMethods.IsOptions(http.Request.Method) && http.Request.Headers.ContainsKey("Access-Control-Request-Method"))
            {
                http.Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS";
                http.Response.Headers["Access-Control-Allow-Headers"] = "*";
                return Results.NoContent();
            }
        }
        var st = live.Sessions.GetValueOrDefault(id);
        if (st is null || s.Status is "Starting" || !st.AppStarted) return Results.Content(PreviewNotReady(s.Status), "text/html; charset=utf-8", statusCode: 503);
        var demo = DemoOf(s);
        if (demo is not null && HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["Sec-Fetch-Dest"] == "document" && !InScope(demo, path))
            return Results.Redirect(previewBase + demo.Route.TrimStart('/'));
        var target = (path ?? "") + http.Request.QueryString;
        using var req = new HttpRequestMessage(new HttpMethod(http.Request.Method), new Uri(target, UriKind.Relative));
        foreach (var name in PreviewRequestHeaders)
            if (http.Request.Headers.TryGetValue(name, out var value)) req.Headers.TryAddWithoutValidation(name, value.ToArray());
        if (granted && http.Request.Headers.Origin == "null" && http.Request.Headers.TryGetValue("Authorization", out var authorization))
            req.Headers.TryAddWithoutValidation("Authorization", authorization.ToArray());
        if (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count > 0)
        {
            var ms = new MemoryStream(); await http.Request.Body.CopyToAsync(ms); ms.Position = 0;
            req.Content = new StreamContent(ms);
            if (http.Request.ContentType is { } ctype) req.Content.Headers.TryAddWithoutValidation("Content-Type", ctype);
        }
        HttpResponseMessage res;
        try { res = await runner.SendToAppAsync(st.Workspace, req, http.RequestAborted); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Results.Content(PreviewNotReady("Restarting"), "text/html; charset=utf-8", statusCode: 503); }
        using (res)
        {
            foreach (var name in PreviewResponseHeaders)
                if (res.Headers.TryGetValues(name, out var values)) http.Response.Headers[name] = values.ToArray();
            if ((int)res.StatusCode is >= 300 and < 400 && res.Headers.Location is { } location &&
                PreviewRedirect(previewBase, path ?? "", location) is { } scoped)
                http.Response.Headers.Location = scoped;
            var type = res.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            {
                await auth.RequireAsync(s.RepoId, RepoAction.Operate);
                var html = Encoding.UTF8.GetString(bytes);
                var bridge = (PreviewDocument.BrowserBridge + (s.DataMode == "configured" ? "" : ConsoleBridge) + StepBridge)
                    .Replace("PREVIEW_BASE", System.Text.Json.JsonSerializer.Serialize(previewBase));
                if (demo is not null)
                    bridge += PreviewDocument.ScopeBridge.Replace("PREVIEW_BASE", System.Text.Json.JsonSerializer.Serialize(previewBase))
                        .Replace("DEMO_SCOPE", System.Text.Json.JsonSerializer.Serialize(new { route = AppPath(demo.Route), focus = demo.Focus }));
                html = PreviewDocument.Scope(html, previewBase, path ?? "", bridge);
                bytes = Encoding.UTF8.GetBytes(html);
            }
            else if (type.StartsWith("text/x-component", StringComparison.OrdinalIgnoreCase) ||
                path?.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) == true && req.Headers.Contains("RSC"))
                bytes = Encoding.UTF8.GetBytes(PreviewDocument.ScopeNextFlight(Encoding.UTF8.GetString(bytes), previewBase));
            http.Response.Headers["X-Runbox-Version"] = s.WorkspaceVersion.ToString();
            http.Response.Headers.CacheControl = "no-store";
            http.Response.StatusCode = (int)res.StatusCode;
            return Results.Bytes(bytes, type);
        }
    }

    private static readonly string[] PreviewRequestHeaders = ["Accept", "RSC", "Next-Url", "Next-Action", "Next-Router-State-Tree", "Next-Router-Prefetch", "Next-Router-Segment-Prefetch"];
    private static readonly string[] PreviewResponseHeaders = ["X-Nextjs-Stale-Time", "X-Nextjs-Postponed", "X-Nextjs-Prerender", "X-Action-Redirect", "X-Action-Revalidated"];

    internal static string? PreviewRedirect(string previewBase, string path, Uri location)
    {
        if (!Uri.TryCreate(new Uri("http://app.runbox/" + path.TrimStart('/')), location, out var next) ||
            next.Scheme is not ("http" or "https") || next.Host != "app.runbox" && !next.IsLoopback)
            return null;
        return previewBase + next.PathAndQuery.TrimStart('/') + next.Fragment;
    }

    // Also tells the Runbox page when the person clicks, types or scrolls in the preview (activity keeps the session alive).
    private const string ConsoleBridge = "(function(){['log','info','warn','error','debug'].forEach(function(k){var o=console[k];console[k]=function(){try{parent.postMessage({prqConsole:true,level:k,text:Array.prototype.map.call(arguments,String).join(' ')},'*')}catch(e){}o.apply(console,arguments)}});window.addEventListener('error',function(e){try{parent.postMessage({prqConsole:true,level:'error',text:String(e.message)},'*')}catch(_){}})})();(function(){var t=0;['pointerdown','keydown','wheel','touchstart'].forEach(function(e){addEventListener(e,function(){var n=Date.now();if(n-t>5000){t=n;try{parent.postMessage({prqActivity:true},'*')}catch(x){}}},{capture:true,passive:true})})})();";

    private const string StepBridge = """
        const previewChannel = new MessageChannel();
        if (parent !== window) parent.postMessage({ prqPreviewReady: PREVIEW_BASE }, location.origin, [previewChannel.port2]);
        previewChannel.port1.onmessage = async function (event) {
          const request = event.data?.prqPreviewCommand;
          if (!request) return;
          const { id, action, selector, value } = request;
          const reply = (result) => previewChannel.port1.postMessage({ prqPreviewResult: { id, result } });
          try {
            if (action === 'back') { history.back(); return; }
            if (action === 'forward') { history.forward(); return; }
            if (action === 'reload') { location.reload(); return; }
            let element;
            for (let i = 0; i < 20; i++) {
              element = selector && document.querySelector(selector);
              if (element) break;
              await new Promise(resolve => setTimeout(resolve, 150));
            }
            if (!element) { reply('missing'); return; }
            element.scrollIntoView({ block: 'center' });
            if (action === 'click') element.click();
            else if (action === 'fill' || action === 'select') {
              Object.getOwnPropertyDescriptor(Object.getPrototypeOf(element), 'value')?.set?.call(element, value ?? '');
              element.dispatchEvent(new Event('input', { bubbles: true }));
              element.dispatchEvent(new Event('change', { bubbles: true }));
            }
            reply('done');
          } catch { reply('error'); }
        };
        """;

    private static string PreviewNotReady(string status) =>
        $"<!doctype html><meta charset=utf-8><body style='font-family:Roboto,system-ui;display:grid;place-items:center;height:90vh;color:#506985'><div><b>Môi trường đang {(status == "Failed" ? "lỗi" : "khởi động")}…</b><p>Preview tự tải lại khi readiness đạt.</p></div><script>setTimeout(function(){{location.reload()}},2000)</script></body>";
}

public static class RunboxHttp
{
    private static readonly HashSet<string> Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    /// <summary>Only targets inside the session's own app are allowed: a path, never an absolute URL or another host.</summary>
    public static async Task<object> SendAsync(IRunner runner, RunboxLive.State st, HttpToolRequest req)
    {
        if (!Methods.Contains(req.Method)) throw AppException.BadRequest("invalid_method", "Method không hợp lệ.");
        if (!req.Path.StartsWith('/') || req.Path.StartsWith("//") || req.Path.Contains("://") || req.Path.Contains('\\'))
            throw AppException.BadRequest("target_not_allowed", "Chỉ được gửi tới ứng dụng của phiên (đường dẫn bắt đầu bằng /).");
        var query = req.Query is { Count: > 0 } ? "?" + string.Join("&", req.Query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}")) : "";
        using var msg = new HttpRequestMessage(new HttpMethod(req.Method), new Uri(req.Path.TrimStart('/') + query, UriKind.Relative));
        if (!string.IsNullOrEmpty(req.Body) && req.Method is not ("GET" or "HEAD")) msg.Content = new StringContent(req.Body, Encoding.UTF8, "application/json");
        foreach (var (k, v) in req.Headers ?? [])
        {
            if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) || k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue;
            if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { if (msg.Content is not null) msg.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(v); continue; }
            msg.Headers.TryAddWithoutValidation(k, v);
        }
        var sw = Stopwatch.StartNew();
        using var res = await runner.SendToAppAsync(st.Workspace, msg, CancellationToken.None);
        var body = await res.Content.ReadAsStringAsync();
        return new
        {
            status = (int)res.StatusCode, reason = res.ReasonPhrase, timeMs = sw.ElapsedMilliseconds,
            headers = res.Headers.Concat(res.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value)),
            body = body.Length > 100_000 ? body[..100_000] : body,
        };
    }
}

public static class RunboxTests
{
    /// <summary>Runs the repo's Playwright/HTTP scenarios plus tests/runbox/*.scenario.json against the current workspace version.</summary>
    public static async Task RerunAsync(IServiceScopeFactory scopes, Guid sessionId, string? target, string reason)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ExecutionDbContext>();
        var projects = sp.GetRequiredService<ProjectsDbContext>();
        var live = sp.GetRequiredService<RunboxLive>();
        var events = sp.GetRequiredService<RunboxEvents>();
        var exec = sp.GetRequiredService<ScenarioExecutor>();
        var s = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
        if (s.DataMode == "configured" || !live.Sessions.TryGetValue(sessionId, out var st)) return;
        using var subject = AgentSubject.Use($"runbox:{sessionId}");
        var scenarios = await projects.Scenarios.AsNoTracking().Where(x => x.RepoId == s.RepoId && x.Enabled && (x.Kind == "playwright" || x.Kind == "http")).ToListAsync();
        var runner = sp.GetRequiredService<IRunner>();
        foreach (var (f, content) in (await runner.ListFilesAsync(st.Workspace, "tests/runbox", ".scenario.json", 50, CancellationToken.None)).OrderBy(x => x.Key))
        {
            System.Text.Json.JsonElement doc;
            try { doc = System.Text.Json.JsonDocument.Parse(content).RootElement.Clone(); }
            catch (System.Text.Json.JsonException ex) { await events.AppendAsync(sessionId, Channels.Env, "log", new { source = "system", level = "warn", text = $"{f}: {ex.Message}" }); continue; }
            scenarios.Add(new CheckScenario { Id = Guid.NewGuid(), RepoId = s.RepoId, Name = doc.TryGetProperty("name", out var n) ? n.GetString()! : Path.GetFileName(f), Kind = "playwright", ConfigJson = doc.GetRawText() });
        }
        if (target is not null) scenarios = scenarios.Where(x => x.Id.ToString() == target || x.Name == target).ToList();
        var version = s.WorkspaceVersion;
        await events.AppendAsync(sessionId, Channels.Activity, "scenario.rerun_started", new { reason, count = scenarios.Count }, version);
        foreach (var sc in scenarios)
        {
            await events.AppendAsync(sessionId, Channels.Activity, "scenario.started", new { name = sc.Name, kind = sc.Kind, status = "running" }, version);
            var r = await exec.ExecuteAsync(st.Workspace, sc, st.Config, s.OrgId, s.RepoId, null, sessionId, s.CommitSha, $"{s.SolutionLabel ?? s.CommitSha[..7]}·v{version}",
                (src, lvl, text) => events.AppendAsync(sessionId, Channels.Env, "log", new { source = src, level = lvl, text, scenario = sc.Name }, version), CancellationToken.None);
            await events.AppendAsync(sessionId, Channels.Activity, "scenario.finished", new { name = sc.Name, kind = sc.Kind, status = r.Status, steps = r.Steps, evidence = r.EvidenceIds, visual = r.Visual, durationMs = r.DurationMs }, version);
            foreach (var e in r.EvidenceIds) await events.AppendAsync(sessionId, Channels.Env, "artifact.created", new { artifactId = e, scenario = sc.Name }, version);
        }
        // Optional automatic resend of recent requests against the new version (write requests only when enabled and allowed).
        var settings = Json.Deserialize(s.SettingsJson, new RunboxSettings());
        foreach (var req in st.RecentRequests.ToArray())
        {
            var isWrite = req.Method is not ("GET" or "HEAD");
            if (isWrite && !(settings.AutoResendWrites && st.Config.AllowWriteResend)) continue;
            try
            {
                var res = await RunboxHttp.SendAsync(runner, st, new HttpToolRequest(req.Method, req.Path, null, req.Headers, req.Body));
                await events.AppendAsync(sessionId, Channels.Env, "http.exchange", new { request = req, response = res, resent = true }, version);
            }
            catch (Exception ex) { await events.AppendAsync(sessionId, Channels.Env, "log", new { source = "http", level = "warn", text = ex.Message }, version); }
        }
    }

    public static async Task ScreenshotAsync(IServiceScopeFactory scopes, Guid sessionId, string? route, int[]? viewport)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ExecutionDbContext>();
        var live = sp.GetRequiredService<RunboxLive>();
        var events = sp.GetRequiredService<RunboxEvents>();
        var s = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
        if (!live.Sessions.TryGetValue(sessionId, out var st)) return;
        if (s.DataMode == "configured") return;
        using var subject = AgentSubject.Use($"runbox:{sessionId}");
        await events.AppendAsync(sessionId, Channels.Env, "screenshot.preparing", new { caption = "Đang đợi giao diện lên dữ liệu và kiểm tra ảnh chụp." });
        var requestRoute = route ?? "/";
        var sc = new CheckScenario { Id = Guid.NewGuid(), Name = "Ảnh chụp thủ công", Kind = "playwright", ConfigJson = Json.Serialize(new { route = route ?? "/", viewport = viewport ?? [1280, 800], steps = Array.Empty<object>() }) };
        var r = await sp.GetRequiredService<ScenarioExecutor>().ExecuteAsync(st.Workspace, sc, st.Config, s.OrgId, s.RepoId, null, sessionId, s.CommitSha, $"v{s.WorkspaceVersion}", (_, _, _) => Task.CompletedTask, CancellationToken.None,
            visualPurpose: s.SolutionLabel is { } label ? $"Giải pháp {label} · {requestRoute}" : $"Kiểm tra thủ công màn hình {requestRoute}");
        var visual = r.Visual;
        await events.AppendAsync(sessionId, Channels.Env, "screenshot.reviewed", new
        {
            status = visual?.Status ?? "unusable",
            caption = visual?.Caption ?? r.Steps.LastOrDefault()?.Error ?? "Không chụp được ảnh.",
            purpose = visual?.Purpose,
            issues = visual?.Issues ?? [],
        });
        foreach (var e in r.EvidenceIds) await events.AppendAsync(sessionId, Channels.Env, "artifact.created", new { artifactId = e, scenario = sc.Name });
    }
}

public sealed class RunboxSettings
{
    public string Route { get; set; } = "/";
    public int[] Viewport { get; set; } = [1280, 800];
    public bool RerunOnChange { get; set; } = true;
    public bool AutoResendWrites { get; set; }
}

public sealed record StartRunRequest(Guid PrId, Guid[] ScenarioIds, string? DataMode = null, bool Confirm = false);
public sealed record RetryRunRequest(string? DataMode = null, bool Confirm = false);
public sealed record OpenRunboxRequest(Guid? PrId, Guid? SolutionId, int? DraftVersion, Guid? FindingId = null, string? DataMode = null, bool? Confirm = null);
public sealed record RetryChoiceRequest(string? Choice);
public sealed record RunboxInputsRequest(Dictionary<string, string>? Values, DateTimeOffset? ExpiresAt = null);
public sealed record ChatRequest(string Text);
public sealed record UserChangeRequest(string Kind, string Title, List<FileChange>? Changes, HttpExchangeRequest? Request);
public sealed record TerminalRequest(string Command);
public sealed record HttpToolRequest(string Method, string Path, Dictionary<string, string>? Query, Dictionary<string, string>? Headers, string? Body);
public sealed record RerunRequest(string? Target);
public sealed record ScreenshotRequest(string? Route, int[]? Viewport);
public sealed record DemoSideRequest(string? Side);
public sealed record RunnerVmRequest(int? IdleMinutes, int? MaxSessions = null, int? MaxRetries = null);

public static class ExecutionRegistration
{
    public static IServiceCollection AddExecution(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<ExecutionDbContext>(config, "Execution");
        // Runner:Mode=local runs workspaces in this process's machine; remote sends them to a runner service (Runner:Remote:Url).
        if (config.GetValue("Runner:Vm:Enabled", false))
        {
            s.AddSingleton<ComputeVm>();
            s.AddSingleton<HybridRunner>();
            s.AddSingleton<IRunner>(sp => sp.GetRequiredService<HybridRunner>());
            s.AddHostedService(sp => sp.GetRequiredService<HybridRunner>());
        }
        else if (string.Equals(config["Runner:Mode"], "remote", StringComparison.OrdinalIgnoreCase)) s.AddSingleton<IRunner, RemoteRunner>();
        else s.AddSingleton<IRunner, LocalSandboxRunner>();
        s.AddSingleton<RunnerVmSettings>();
        s.AddSingleton<IRunnerVmSettings>(sp => sp.GetRequiredService<RunnerVmSettings>());
        s.AddScoped<RetryAdvisor>();
        s.AddSingleton<RunboxLive>();
        s.AddSingleton<RunboxEvents>();
        s.AddSingleton<RunLogSink>();
        s.AddScoped<RunboxEngine>();
        s.AddScoped<ArtifactService>();
        s.AddScoped<WorkspaceBuilder>();
        s.AddScoped<ScenarioExecutor>();
        s.AddScoped<VisualEvidenceInspector>();
        s.AddScoped<TestDoctor>();
        s.AddScoped<IFixtureResponder, TestRepairFixture>();
        s.AddScoped<IFixtureResponder, VisualEvidenceFixture>();
        s.AddScoped<RunService>();
        s.AddScoped<PersonalRuntimeInputs>();
        s.AddScoped<IJobHandler, RunVerifyHandler>();
        s.AddScoped<IJobHandler, RunboxChatHandler>();
        s.AddScoped<IFixtureResponder, FixProposerFixture>();
        s.AddScoped<IFixtureResponder, RunboxEnvFixture>();
        s.AddScoped<RunboxBooter>();
        s.AddScoped<RunboxEnvAgent>();
        s.AddScoped<RunboxEnvironments>();
        s.AddScoped<RunboxEnvRunner>();
        s.AddScoped<AccessDbContextAccessor>();
        s.AddScoped<IJobHandler, RunboxSetupHandler>();
        if (config.GetValue("Runbox:Enabled", true)) s.AddHostedService<RunboxReaper>();
        return s;
    }
}
