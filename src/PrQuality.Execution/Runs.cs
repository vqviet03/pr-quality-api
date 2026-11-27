using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PrQuality.Access;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Storage;
using PrQuality.Shared.Text;

namespace PrQuality.Execution;

public sealed record StepResult(string Name, string Status, string? Error);
public sealed record ScenarioResult(Guid ScenarioId, string Name, string Kind, string Status, long DurationMs, List<StepResult> Steps, List<Guid> EvidenceIds, string[] CriteriaTags);

/// <summary>Implemented by Review: maps run results to criteria, evidence and findings.</summary>
public interface IRunCompletionListener { Task OnRunCompletedAsync(Run run, CancellationToken ct); }

/// <summary>Implemented by Fixes: provides the draft changes a Runbox or verification run starts from.</summary>
public interface IDraftSource
{
    Task<DraftSeed?> GetAsync(Guid solutionId, int? version, CancellationToken ct);
}
public sealed record DraftSeed(Guid SolutionId, string Label, int Version, Guid FindingId, string BaseSha, List<FileChange> Changes);

public sealed class ArtifactService(ExecutionDbContext db, IArtifactStore store, LinkSigner signer, IClock clock)
{
    public async Task<Artifact> SaveAsync(Guid orgId, Guid repoId, Guid? runId, Guid? sessionId, string kind, string name, string contentType, Stream content, string sha, string version, int ttlDays, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var key = $"{orgId}/{repoId}/{(runId ?? sessionId)}/{id}-{name}";
        await store.PutAsync(key, content, contentType, ct);
        var a = new Artifact { Id = id, OrgId = orgId, RepoId = repoId, RunId = runId, SessionId = sessionId, Kind = kind, Name = name, StorageKey = key, ContentType = contentType, Size = await store.SizeAsync(key, ct), CommitSha = sha, VersionLabel = version, CreatedAt = clock.UtcNow, ExpiresAt = clock.UtcNow.AddDays(ttlDays) };
        db.Artifacts.Add(a);
        await db.SaveChangesAsync(ct);
        return a;
    }

    /// <summary>Short-lived link (5 min) bound to artifact + user; download re-checks repo permission too.</summary>
    public string SignedUrl(Artifact a, Guid userId)
    {
        var (sig, exp) = signer.Sign($"artifact:{a.Id}", userId, TimeSpan.FromMinutes(5));
        return $"/v1/artifacts/{a.Id}/content?exp={exp}&sig={sig}";
    }
}

public sealed class WorkspaceBuilder(AccessDbContext access, IEnumerable<IGitHost> hosts)
{
    public async Task<Dictionary<string, string>> FilesAsync(Repository repo, string sha, IEnumerable<FileChange>? changes, CancellationToken ct)
    {
        var server = await access.GitServers.AsNoTracking().FirstAsync(s => s.Id == repo.GitServerId, ct);
        var host = hosts.First(h => h.Kind == server.Kind);
        var gref = new GitRepoRef(repo.Owner, repo.Name);
        var files = new Dictionary<string, string>();
        long total = 0;
        foreach (var path in (await host.GetTreeAsync(server, gref, sha, ct)).Take(800))
        {
            var c = await host.GetFileAsync(server, gref, sha, path, ct);
            if (c is null) continue;
            total += c.Length;
            if (total > 20 * 1024 * 1024) throw new AppException(413, "workspace_too_large", "Repository vượt giới hạn workspace của runner server.");
            files[path] = c;
        }
        foreach (var ch in changes ?? []) { if (ch.After is null) files.Remove(ch.Path); else files[ch.Path] = ch.After; }
        return files;
    }
}

public sealed class ScenarioExecutor(IRunner runner, ArtifactService artifacts, ILogger<ScenarioExecutor> log)
{
    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "runner-scripts", "scenario.cjs");

    public static bool NeedsApp(CheckScenario s) => s.Kind is "playwright" or "http";

    public async Task<ScenarioResult> ExecuteAsync(string ws, CheckScenario s, RuntimeConfig rc, Guid orgId, Guid repoId, Guid? runId, Guid? sessionId,
        string sha, string version, Func<string, string, string, Task> onLog, CancellationToken ct, int[]? viewportOverride = null, string? routeOverride = null)
    {
        var sw = Stopwatch.StartNew();
        var evidence = new List<Guid>();
        var steps = new List<StepResult>();
        var tags = Json.Deserialize(s.CriteriaTagsJson, Array.Empty<string>());
        var cfg = Json.Deserialize(s.ConfigJson, new Dictionary<string, System.Text.Json.JsonElement>());
        string status;
        try
        {
            switch (s.Kind)
            {
                case "playwright":
                {
                    var outDir = Path.Combine(ws, ".prq", "out", Guid.NewGuid().ToString("N"));
                    var viewport = viewportOverride ?? (cfg.TryGetValue("viewport", out var vp) ? System.Text.Json.JsonSerializer.Deserialize<int[]>(vp.GetRawText()) : null) ?? [1280, 800];
                    var route = routeOverride ?? (cfg.TryGetValue("route", out var r) ? r.GetString() : null) ?? rc.DefaultRoute;
                    var conf = new { socket = runner.SocketPath(ws), route, viewport, steps = cfg.TryGetValue("steps", out var st) ? (object)st : Array.Empty<object>(), outDir, trace = true };
                    var confPath = Path.Combine(ws, ".prq", $"scenario-{Guid.NewGuid():N}.json");
                    await File.WriteAllTextAsync(confPath, Json.Serialize(conf), ct);
                    var res = await RunNodeAsync(confPath, ct);
                    var line = res.Split('\n').LastOrDefault(l => l.StartsWith("PRQ_RESULT ")) ?? "PRQ_RESULT {\"status\":\"error\",\"steps\":[{\"name\":\"runner\",\"status\":\"error\",\"error\":\"no result\"}],\"console\":[]}";
                    var result = System.Text.Json.JsonDocument.Parse(line["PRQ_RESULT ".Length..]).RootElement;
                    status = result.GetProperty("status").GetString()!;
                    foreach (var step in result.GetProperty("steps").EnumerateArray())
                        steps.Add(new StepResult(step.GetProperty("name").GetString()!, step.GetProperty("status").GetString()!, step.TryGetProperty("error", out var e) ? e.GetString() : null));
                    foreach (var c in result.GetProperty("console").EnumerateArray())
                    {
                        var type = c.GetProperty("type").GetString();
                        var text = c.GetProperty("text").GetString() ?? "";
                        var level = type switch { "error" => "error", "warning" => "warn", "debug" => "debug", _ => System.Text.RegularExpressions.Regex.IsMatch(text, @"\bdebug\b|\[DEBUG\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "debug" : "info" };
                        await onLog("browser", level, text);
                    }
                    var label = $"{route} · {viewport[0]}×{viewport[1]}";
                    if (result.TryGetProperty("screenshot", out var shot) && shot.GetString() is { } sp && File.Exists(sp))
                    {
                        await using var f = File.OpenRead(sp);
                        evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "screenshot", $"{s.Name} · {label}.png", "image/png", f, sha, version, 30, ct)).Id);
                    }
                    if (result.TryGetProperty("trace", out var tr) && tr.GetString() is { } tp && File.Exists(tp))
                    {
                        await using var f = File.OpenRead(tp);
                        evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "trace", $"{s.Name} · trace.zip", "application/zip", f, sha, version, 14, ct)).Id);
                    }
                    break;
                }
                case "http":
                {
                    using var client = runner.AppClient(ws);
                    var method = cfg.TryGetValue("method", out var m) ? m.GetString()! : "GET";
                    var path = cfg.TryGetValue("path", out var p) ? p.GetString()! : "/";
                    var expect = cfg.TryGetValue("expectStatus", out var es) ? es.GetInt32() : 200;
                    using var req = new HttpRequestMessage(new HttpMethod(method), path.TrimStart('/'));
                    if (cfg.TryGetValue("body", out var body)) req.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
                    var t = Stopwatch.StartNew();
                    using var res = await client.SendAsync(req, ct);
                    var text = await res.Content.ReadAsStringAsync(ct);
                    await onLog("http", (int)res.StatusCode >= 400 ? "warn" : "info", $"{method} {path} → {(int)res.StatusCode} ({t.ElapsedMilliseconds} ms) {Trim(text, 300)}");
                    status = (int)res.StatusCode == expect ? "passed" : "failed";
                    steps.Add(new StepResult($"{method} {path} trả {expect}", status, status == "passed" ? null : $"Nhận {(int)res.StatusCode}, mong đợi {expect}"));
                    var exchange = Json.Serialize(new { request = new { method, path, body = cfg.GetValueOrDefault("body") }, response = new { status = (int)res.StatusCode, timeMs = t.ElapsedMilliseconds, headers = res.Headers.Concat(res.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value)), body = text } });
                    evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "http", $"{s.Name}.json", "application/json", new MemoryStream(Encoding.UTF8.GetBytes(exchange)), sha, version, 30, ct)).Id);
                    break;
                }
                default:
                {
                    var res = await runner.ExecAsync(ws, s.Command ?? "true", rc, (stream, line) => onLog(stream, stream == "stderr" ? "warn" : "info", line).GetAwaiter().GetResult(), ct);
                    status = res.ExitCode == 0 ? "passed" : "failed";
                    steps.Add(new StepResult(s.Command ?? s.Kind, status, res.TimedOut ? "Hết thời gian" : res.ExitCode == 0 ? null : $"Mã thoát {res.ExitCode}"));
                    var logText = $"$ {s.Command}\n{res.Stdout}\n{res.Stderr}";
                    evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "log", $"{s.Name}.log", "text/plain; charset=utf-8", new MemoryStream(Encoding.UTF8.GetBytes(logText)), sha, version, 30, ct)).Id);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Scenario {Name} errored", s.Name);
            status = "error";
            steps.Add(new StepResult("runner", "error", ex.Message));
            await onLog("system", "error", $"{s.Name}: {ex.Message}");
        }
        return new ScenarioResult(s.Id, s.Name, s.Kind, status, sw.ElapsedMilliseconds, steps, evidence, tags);
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static async Task<string> RunNodeAsync(string confPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(ScriptPath); psi.ArgumentList.Add(confPath);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try { await p.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { p.Kill(true); throw; }
        return await outTask;
    }
}

public sealed class RunService(ExecutionDbContext db, ProjectsDbContext projects, JobQueue jobs, IClock clock)
{
    /// <summary>
    /// Creates a verification run. Review-driven runs are idempotent per review run (a replayed job reuses the run);
    /// user-initiated runs pass no key and always get a fresh run.
    /// </summary>
    public async Task<Run> CreateAsync(Repository repo, PullRequest? pr, string sha, string version, IEnumerable<Guid> scenarioIds, string triggeredBy,
        Guid? reviewRunId, Guid? solutionId, int? draftVersion, CancellationToken ct, string? idempotencyKey = null)
    {
        var ids = scenarioIds.ToList();
        var key = idempotencyKey ?? (reviewRunId is { } rr ? $"run:review:{rr}:{string.Join(',', ids.OrderBy(x => x))}" : $"run:{Guid.NewGuid()}");
        var run = new Run
        {
            Id = Guid.NewGuid(), OrgId = repo.OrgId, RepoId = repo.Id, PrId = pr?.Id, PrNumber = pr?.Number, HeadSha = sha, VersionLabel = version,
            ScenarioIdsJson = Json.Serialize(ids), TriggeredBy = triggeredBy, ReviewRunId = reviewRunId, SolutionId = solutionId, DraftVersion = draftVersion, CreatedAt = clock.UtcNow,
        };
        var (job, created) = await jobs.EnqueueAsync(repo.OrgId, "run.verify", new RunPayload { RunId = run.Id }, Hashing.Sha256Hex(key), pr is null ? null : $"pr:{pr.Id}", ct: ct);
        if (!created)
        {
            var existing = await db.Runs.FirstOrDefaultAsync(r => r.JobId == job.Id, ct);
            if (existing is not null) return existing;
        }
        run.JobId = job.Id;
        db.Runs.Add(run);
        await db.SaveChangesAsync(ct);
        return run;
    }
}

public sealed class RunPayload { public Guid RunId { get; set; } }
public sealed class RunCheckpoint { public List<ScenarioResult> Done { get; set; } = []; }

public sealed class RunVerifyHandler(ExecutionDbContext db, ProjectsDbContext projects, WorkspaceBuilder builder, IRunner runner, ScenarioExecutor exec,
    IEnumerable<IDraftSource> drafts, IEnumerable<IRunCompletionListener> listeners, IUsageMeter usage, IClock clock, ILogger<RunVerifyHandler> log, RunLogSink logs) : IJobHandler
{
    public string Kind => "run.verify";

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var ct = ctx.CancellationToken;
        var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == ctx.Payload<RunPayload>().RunId, ct);
        if (run is null) return clock.UtcNow - ctx.Job.CreatedAt < TimeSpan.FromMinutes(1) ? new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(1), "awaiting_record") : new JobOutcome.Fail("run missing");
        if (ctx.Job.CancelRequested) { run.Status = "Cancelled"; await db.SaveChangesAsync(ct); return new JobOutcome.Cancelled(); }
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == run.RepoId, ct);
        var ids = Json.Deserialize(run.ScenarioIdsJson, new List<Guid>());
        var scenarios = await projects.Scenarios.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repo.Id, ct);
        var rc = Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
        var cp = ctx.Checkpoint<RunCheckpoint>();
        run.Status = "Preparing"; run.StartedAt ??= clock.UtcNow; run.RunnerId = runner.Id;
        await db.SaveChangesAsync(ct);
        var ws = "";
        System.Diagnostics.Process? app = null;
        var started = Stopwatch.StartNew();
        try
        {
            List<FileChange>? changes = null;
            if (run.SolutionId is { } sid)
            {
                var seed = await drafts.First().GetAsync(sid, run.DraftVersion, ct);
                changes = seed?.Changes;
            }
            ws = await runner.PrepareAsync($"run-{run.Id:N}", await builder.FilesAsync(repo, run.HeadSha, changes, ct), ct);
            await Log(run.Id, "system", "info", "", $"Workspace sẵn sàng tại commit {run.HeadSha[..Math.Min(7, run.HeadSha.Length)]} · phiên bản {run.VersionLabel}", ct);
            run.Status = "Running";
            await db.SaveChangesAsync(ct);
            if (scenarios.Any(ScenarioExecutor.NeedsApp))
            {
                if (rc.BuildCommand is { } build) { var b = await runner.ExecAsync(ws, build, rc, (s, l) => Log(run.Id, s, s == "stderr" ? "warn" : "info", "build", l, CancellationToken.None).GetAwaiter().GetResult(), ct); if (b.ExitCode != 0) throw new InvalidOperationException("Build thất bại"); }
                app = await runner.StartAppAsync(ws, rc, (s, l) => _ = Log(run.Id, s, s == "stderr" ? "warn" : "info", "app", l, CancellationToken.None), ct);
                if (!await runner.WaitReadyAsync(ws, rc.ReadinessPath, TimeSpan.FromSeconds(30), ct)) throw new InvalidOperationException("Ứng dụng không đạt readiness trong 30 giây");
            }
            foreach (var s in scenarios.Where(s => cp.Done.All(d => d.ScenarioId != s.Id)))
            {
                ct.ThrowIfCancellationRequested();
                var r = await exec.ExecuteAsync(ws, s, rc, run.OrgId, run.RepoId, run.Id, null, run.HeadSha, run.VersionLabel, (src, lvl, text) => Log(run.Id, src, lvl, s.Name, text, CancellationToken.None), ct);
                cp.Done.Add(r);
                if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
            }
            run.ResultsJson = Json.Serialize(cp.Done);
            run.Status = cp.Done.Any(d => d.Status == "error") ? "Error" : cp.Done.All(d => d.Status == "passed") ? "Passed" : "Failed";
            run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await usage.RecordAsync(run.OrgId, "runner_seconds", (decimal)started.Elapsed.TotalSeconds, 0, repoId: run.RepoId, ct: CancellationToken.None);
            foreach (var l in listeners) await l.OnRunCompletedAsync(run, CancellationToken.None);
            return new JobOutcome.Done(new { run.Status });
        }
        catch (OperationCanceledException)
        {
            run.Status = ctx.Job.CancelRequested ? "Cancelled" : "Interrupted"; run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Run {Id} interrupted", run.Id);
            run.Status = "Interrupted"; run.Error = ex.Message; run.ResultsJson = Json.Serialize(cp.Done);
            await db.SaveChangesAsync(CancellationToken.None);
            await Log(run.Id, "system", "error", "", $"Lượt chạy gián đoạn: {ex.Message}", CancellationToken.None);
            return new JobOutcome.Retry(ex.Message);
        }
        finally
        {
            if (app is not null) { try { app.Kill(true); } catch { } app.Dispose(); }
            if (ws != "") runner.Destroy(ws);
        }
    }

    private Task Log(Guid runId, string source, string level, string scenario, string text, CancellationToken ct) => logs.WriteAsync(runId, source, level, scenario, text);
}

/// <summary>Serialised log writer with its own DbContext (process output arrives on other threads).</summary>
public sealed class RunLogSink(Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopes, IClock clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public async Task WriteAsync(Guid runId, string source, string level, string scenario, string text)
    {
        await _gate.WaitAsync();
        try
        {
            using var scope = scopes.CreateScope();
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ExecutionDbContext>(scope.ServiceProvider);
            db.Logs.Add(new RunLog { RunId = runId, Source = source, Level = level, Scenario = scenario, Text = text.Length > 4000 ? text[..4000] : text, CreatedAt = clock.UtcNow });
            await db.SaveChangesAsync();
        }
        finally { _gate.Release(); }
    }
}
