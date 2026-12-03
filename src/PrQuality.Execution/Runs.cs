using PrQuality.AI;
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

/// <param name="Action">Browser steps: open, click, fill, expect…; Box is where it acted (CSS pixels of the viewport) and
/// Frame the page after it (an artifact), so the run can be replayed to people with a cursor.</param>
public sealed record StepResult(string Name, string Status, string? Error, string? Action = null, StepBox? Box = null, Guid? Frame = null);
public sealed record StepBox(double X, double Y, double W, double H);

/// <summary>
/// A test the review agent wrote for one criterion: kind playwright (route, viewport, steps, screenshot), http (method, path,
/// body, expected status) or command (shell command, optional input and expected output). <see cref="Mocks"/> picks a mock
/// scenario per mock id while it runs.
/// </summary>
public sealed record GeneratedScenario(Guid Id, string Code, string Name, string Kind, string? Command, string ConfigJson, Dictionary<string, string>? Mocks)
{
    public CheckScenario ToScenario(Guid repoId) => new()
    {
        Id = Id, RepoId = repoId, Name = Name, Kind = Kind, Command = Command, ConfigJson = ConfigJson, CriteriaTagsJson = Json.Serialize(new[] { Code }), Required = false,
    };
}
public sealed record ScenarioResult(Guid ScenarioId, string Name, string Kind, string Status, long DurationMs, List<StepResult> Steps, List<Guid> EvidenceIds, string[] CriteriaTags);

/// <summary>Implemented by Review: maps run results to criteria, evidence and findings.</summary>
public interface IRunCompletionListener { Task OnRunCompletedAsync(Run run, CancellationToken ct); }

/// <summary>Implemented by Fixes: provides the draft changes a Runbox or verification run starts from.</summary>
public interface IDraftSource
{
    Task<DraftSeed?> GetAsync(Guid solutionId, int? version, CancellationToken ct);
}
public sealed record DraftSeed(Guid SolutionId, string Label, int Version, Guid FindingId, Guid PrId, Guid RepoId, string BaseSha, List<FileChange> Changes);

public sealed class ArtifactService(ExecutionDbContext db, IArtifactStore store, LinkSigner signer, IClock clock)
{
    public async Task<Artifact> SaveAsync(Guid orgId, Guid repoId, Guid? runId, Guid? sessionId, string kind, string name, string contentType, Stream content, string sha, string version, int ttlDays, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        // The store may add its own prefix (e.g. which bucket holds the object): keep the key it returns.
        var key = await store.PutAsync($"{orgId}/{repoId}/{(runId ?? sessionId)}/{id}-{name}", content, contentType, ct);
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
        const long limit = 20 * 1024 * 1024;
        var files = new WorkspaceSnapshot();
        var utf8 = new System.Text.UTF8Encoding(false, true);
        var tooLarge = new AppException(413, "workspace_too_large", "Repository vượt giới hạn 20 MiB của workspace runner.");
        long total = 0;
        if (host is GitHubHost github)
        {
            var entries = await github.GetWorkspaceTreeAsync(server, gref, sha, ct);
            if (entries.Sum(e => e.Size) > limit) throw tooLarge;
            foreach (var batch in entries.Chunk(8))
            {
                var blobs = await Task.WhenAll(batch.Select(e => github.GetWorkspaceBlobAsync(server, gref, e, ct)));
                for (var i = 0; i < batch.Length; i++)
                {
                    var entry = batch[i];
                    var bytes = blobs[i];
                    total += bytes.Length;
                    if (total > limit) throw tooLarge;
                    try { files.Add(entry.Path, utf8.GetString(bytes)); }
                    catch (System.Text.DecoderFallbackException) { files.BinaryFiles.Add(entry.Path, bytes); }
                    if (entry.Executable) files.ExecutableFiles.Add(entry.Path);
                }
            }
        }
        else
        {
            foreach (var path in await host.GetTreeAsync(server, gref, sha, ct))
            {
                var content = await host.GetFileAsync(server, gref, sha, path, ct)
                    ?? throw new InvalidOperationException($"Không tải được tệp {path} tại commit đã chọn.");
                total += utf8.GetByteCount(content);
                if (total > limit) throw tooLarge;
                files.Add(path, content);
            }
        }
        foreach (var change in changes ?? [])
        {
            files.BinaryFiles.Remove(change.Path);
            if (change.After is null)
            {
                files.Remove(change.Path);
                files.ExecutableFiles.Remove(change.Path);
            }
            else files[change.Path] = change.After;
        }
        if (files.Values.Sum(c => (long)utf8.GetByteCount(c)) + files.BinaryFiles.Values.Sum(c => (long)c.Length) > limit)
            throw tooLarge;
        return files;
    }
}

public sealed class ScenarioExecutor(IRunner runner, ArtifactService artifacts, ILogger<ScenarioExecutor> log)
{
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
                    var viewport = viewportOverride ?? (cfg.TryGetValue("viewport", out var vp) ? System.Text.Json.JsonSerializer.Deserialize<int[]>(vp.GetRawText()) : null) ?? [1280, 800];
                    var route = routeOverride ?? (cfg.TryGetValue("route", out var r) ? r.GetString() : null) ?? rc.DefaultRoute;
                    BrowserRole? role = null;
                    if (cfg.TryGetValue("role", out var roleValue) && roleValue.GetString() is { Length: > 0 } roleName &&
                        !rc.BrowserRoles.TryGetValue(roleName, out role))
                        throw new InvalidOperationException($"Chưa cấu hình tài khoản thử nghiệm cho vai trò {roleName}.");
                    var browse = await runner.BrowseAsync(ws, new BrowserRequest(route, viewport, cfg.TryGetValue("steps", out var st) ? st : null, true, role), ct);
                    var result = browse.Result;
                    status = result.GetProperty("status").GetString()!;
                    var n = 0;
                    foreach (var step in result.GetProperty("steps").EnumerateArray())
                    {
                        n++;
                        Guid? frame = null;
                        if (step.TryGetProperty("frame", out var fr) && fr.ValueKind == System.Text.Json.JsonValueKind.String && fr.GetString() is { Length: > 0 and < 2_000_000 } b64)
                        {
                            try { frame = (await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "frame", $"{s.Name} · bước {n}.jpg", "image/jpeg", new MemoryStream(Convert.FromBase64String(b64)), sha, version, 14, ct)).Id; }
                            catch (FormatException) { }
                        }
                        StepBox? box = step.TryGetProperty("box", out var bx) && bx.ValueKind == System.Text.Json.JsonValueKind.Object
                            ? new StepBox(bx.GetProperty("x").GetDouble(), bx.GetProperty("y").GetDouble(), bx.GetProperty("w").GetDouble(), bx.GetProperty("h").GetDouble()) : null;
                        steps.Add(new StepResult(step.GetProperty("name").GetString()!, step.GetProperty("status").GetString()!, step.TryGetProperty("error", out var e) ? e.GetString() : null,
                            step.TryGetProperty("action", out var ac) ? ac.GetString() : null, box, frame));
                    }
                    foreach (var c in result.GetProperty("console").EnumerateArray())
                    {
                        var type = c.GetProperty("type").GetString();
                        var text = c.GetProperty("text").GetString() ?? "";
                        var level = type switch { "error" => "error", "warning" => "warn", "debug" => "debug", _ => System.Text.RegularExpressions.Regex.IsMatch(text, @"\bdebug\b|\[DEBUG\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "debug" : "info" };
                        await onLog("browser", level, text);
                    }
                    var label = $"{route} · {viewport[0]}×{viewport[1]}";
                    if (browse.Screenshot is { } shot)
                        evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "screenshot", $"{s.Name} · {label}.png", "image/png", new MemoryStream(shot), sha, version, 30, ct)).Id);
                    if (browse.Trace is { } trace)
                        evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "trace", $"{s.Name} · trace.zip", "application/zip", new MemoryStream(trace), sha, version, 14, ct)).Id);
                    break;
                }
                case "http":
                {
                    var method = cfg.TryGetValue("method", out var m) ? m.GetString()! : "GET";
                    var path = cfg.TryGetValue("path", out var p) ? p.GetString()! : "/";
                    var expect = cfg.TryGetValue("expectStatus", out var es) ? es.GetInt32() : 200;
                    using var req = new HttpRequestMessage(new HttpMethod(method), new Uri(path.TrimStart('/'), UriKind.Relative));
                    if (cfg.TryGetValue("body", out var body)) req.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
                    var t = Stopwatch.StartNew();
                    using var res = await runner.SendToAppAsync(ws, req, ct);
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
                    // Optional input (sent on stdin, base64 so any text is safe) and expected output for terminal programs.
                    var input = cfg.TryGetValue("stdin", out var si) ? si.GetString() : null;
                    var expectOutput = cfg.TryGetValue("expectOutput", out var eo) ? eo.GetString() : null;
                    var command = s.Command ?? "true";
                    var shell = input is null ? command : $"echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(input))} | base64 -d | ( {command} )";
                    var res = await runner.ExecAsync(ws, shell, rc.With(c => c.InstallNetwork = false), (stream, line) => onLog(stream, stream == "stderr" ? "warn" : "info", line).GetAwaiter().GetResult(), ct);
                    status = res.ExitCode == 0 ? "passed" : "failed";
                    steps.Add(new StepResult(command, status, res.TimedOut ? "Hết thời gian" : res.ExitCode == 0 ? null : $"Mã thoát {res.ExitCode}"));
                    if (expectOutput is not null)
                    {
                        var found = (res.Stdout + res.Stderr).Contains(expectOutput, StringComparison.Ordinal);
                        steps.Add(new StepResult($"Kết quả có \"{Trim(expectOutput, 80)}\"", found ? "passed" : "failed", found ? null : "Không thấy kết quả mong đợi trong output"));
                        if (!found) status = "failed";
                    }
                    var logText = $"$ {command}\n" + (input is null ? "" : $"--- input ---\n{input}\n") + $"--- stdout (exit {res.ExitCode}, {res.DurationMs} ms) ---\n{res.Stdout}\n--- stderr ---\n{res.Stderr}";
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
}

public sealed record RunSnapshot(RuntimeConfig Profile, List<CheckScenario> Scenarios);

public sealed class RunService(ExecutionDbContext db, ProjectsDbContext projects, JobQueue jobs, IClock clock)
{
    /// <summary>
    /// Creates a verification run. Review-driven runs are idempotent per review run (a replayed job reuses the run);
    /// user-initiated runs pass no key and always get a fresh run.
    /// </summary>
    public async Task<RunSnapshot> SnapshotAsync(Guid repoId, IEnumerable<Guid> required, CancellationToken ct)
    {
        var ids = required.ToList();
        var scenarios = await projects.Scenarios.AsNoTracking()
            .Where(s => s.RepoId == repoId && s.Enabled && ids.Contains(s.Id)).OrderBy(s => s.Id).ToListAsync(ct);
        if (scenarios.Count != ids.Count) throw AppException.Conflict("scenarios_changed", "Danh sách kịch bản đã thay đổi.");
        var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repoId && r.Enabled, ct);
        var rc = Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
        rc.ResolvedSecrets = [];
        return new RunSnapshot(rc, scenarios);
    }

    public async Task<Run> CreateAsync(Repository repo, PullRequest? pr, string sha, string version, IEnumerable<Guid> scenarioIds, string triggeredBy,
        Guid? reviewRunId, Guid? solutionId, int? draftVersion, CancellationToken ct, string? idempotencyKey = null, IReadOnlyList<GeneratedScenario>? generated = null, RunSnapshot? snapshot = null, string? groupKey = null)
    {
        var ids = scenarioIds.Concat((generated ?? []).Select(g => g.Id)).ToList();
        var key = idempotencyKey ?? (reviewRunId is { } rr ? $"run:review:{rr}:{string.Join(',', ids.OrderBy(x => x))}" : $"run:{Guid.NewGuid()}");
        var run = new Run
        {
            Id = Guid.NewGuid(), OrgId = repo.OrgId, RepoId = repo.Id, PrId = pr?.Id, PrNumber = pr?.Number, HeadSha = sha, VersionLabel = version,
            SnapshotJson = snapshot is null ? null : Json.Serialize(snapshot), ScenarioIdsJson = Json.Serialize(ids), GeneratedJson = Json.Serialize(generated ?? []), TriggeredBy = triggeredBy, ReviewRunId = reviewRunId, SolutionId = solutionId, DraftVersion = draftVersion, CreatedAt = clock.UtcNow,
        };
        var (job, created) = await jobs.EnqueueAsync(repo.OrgId, "run.verify", new RunPayload { RunId = run.Id }, Hashing.Sha256Hex(key), groupKey ?? (pr is null ? null : $"pr:{pr.Id}"), ct: ct);
        if (!created)
        {
            var existing = await db.Runs.FirstOrDefaultAsync(r => r.JobId == job.Id, ct);
            if (existing is not null) return existing;
            run.Id = Json.Deserialize(job.PayloadJson, new RunPayload()).RunId;
        }
        run.JobId = job.Id;
        db.Runs.Add(run);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(run).State = EntityState.Detached;
            var existing = await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == run.Id && r.JobId == job.Id, ct);
            if (existing is null) throw;
            return existing;
        }
        return run;
    }
}

public sealed class RunPayload { public Guid RunId { get; set; } }
public sealed class RunCheckpoint { public string? ProfileHash { get; set; } public List<ScenarioResult> Done { get; set; } = []; }

public sealed class RunVerifyHandler(ExecutionDbContext db, ProjectsDbContext projects, WorkspaceBuilder builder, IRunner runner, ScenarioExecutor exec, RunboxEnvRunner envRunner,
    IEnumerable<IDraftSource> drafts, IEnumerable<IRunCompletionListener> listeners, IUsageMeter usage, IClock clock, ILogger<RunVerifyHandler> log, RunLogSink logs, JobQueue jobs) : IJobHandler
{
    public string Kind => "run.verify";

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var ct = ctx.CancellationToken;
        var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == ctx.Payload<RunPayload>().RunId, ct);
        if (run is null) return clock.UtcNow - ctx.Job.CreatedAt < TimeSpan.FromMinutes(1) ? new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(1), "awaiting_record") : new JobOutcome.Fail("run missing");
        if (ctx.Job.CancelRequested) { run.Status = "Cancelled"; await db.SaveChangesAsync(ct); return new JobOutcome.Cancelled(); }
        using var subject = AgentSubject.Use($"run:{run.Id}");
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == run.RepoId, ct);
        var ids = Json.Deserialize(run.ScenarioIdsJson, new List<Guid>());
        var snapshot = Json.Deserialize<RunSnapshot?>(run.SnapshotJson, null);
        var scenarios = snapshot?.Scenarios ?? await projects.Scenarios.AsNoTracking().Where(s => s.RepoId == repo.Id && s.Enabled && ids.Contains(s.Id)).ToListAsync(ct);
        var generated = Json.Deserialize(run.GeneratedJson, new List<GeneratedScenario>());
        scenarios.AddRange(generated.Select(g => g.ToScenario(run.RepoId)));
        var profile = snapshot is null ? await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repo.Id && r.Enabled, ct) : null;
        var rc = snapshot?.Profile ?? Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
        var cp = ctx.Checkpoint<RunCheckpoint>();
        run.Status = "Preparing"; run.StartedAt ??= clock.UtcNow; run.RunnerId = runner.Id;
        await db.SaveChangesAsync(ct);
        var ws = "";
        var started = Stopwatch.StartNew();
        try
        {
            if (ids.Count == 0 || ids.Count != scenarios.Count || !ids.ToHashSet().SetEquals(scenarios.Select(s => s.Id)))
                throw new InvalidOperationException("Danh sách kịch bản trống hoặc có kịch bản không còn khả dụng.");
            List<FileChange>? changes = null;
            if (run.SolutionId is { } sid)
            {
                var seed = await drafts.First().GetAsync(sid, run.DraftVersion, ct);
                if (seed is null || seed.RepoId != run.RepoId || seed.PrId != run.PrId || seed.BaseSha != run.HeadSha)
                    throw new InvalidOperationException("Không tìm thấy bản sửa cần kiểm thử tại commit này.");
                changes = seed.Changes;
            }
            var files = await builder.FilesAsync(repo, run.HeadSha, changes, ct);
            ws = $"run-{run.Id:N}";
            await runner.PrepareAsync(ws, files, rc, ct, waitForVm: false);
            await Log(run.Id, "system", "info", "", $"Workspace sẵn sàng tại commit {run.HeadSha[..Math.Min(7, run.HeadSha.Length)]} · phiên bản {run.VersionLabel}", ct);
            run.Status = "Running";
            await db.SaveChangesAsync(ct);
            if (scenarios.Any(ScenarioExecutor.NeedsApp))
            {
                // Same start as Runbox: mocks, cached dependency install, build, start, readiness from the repository's environment profile.
                var boot = await envRunner.RunAsync(repo, ws, rc, files, null,
                    (type, payload) => Log(run.Id, "system", "info", type, Json.Serialize(payload), CancellationToken.None),
                    (src, stream, line) => Log(run.Id, stream, stream == "stderr" ? "warn" : "info", src, line, CancellationToken.None),
                    maxRepairs: 2, ct, sessionDraft: true);
                if (!boot.Ok) throw new InvalidOperationException(boot.Diagnosis?.Summary ?? boot.Last.Message);
                rc = boot.Config;
            }
            var profileHash = Hashing.Sha256Hex(Json.Serialize(rc.With(c => c.ResolvedSecrets = [])));
            if (cp.ProfileHash is not null && cp.ProfileHash != profileHash)
                throw new InvalidOperationException("Môi trường đã thay đổi kể từ lần chạy trước.");
            cp.ProfileHash = profileHash;
            run.EffectiveProfileHash = profileHash;
            foreach (var s in scenarios.Where(s => cp.Done.All(d => d.ScenarioId != s.Id)))
            {
                ct.ThrowIfCancellationRequested();
                await Log(run.Id, "system", "info", s.Name, $"Đang chạy kịch bản {s.Name}.", ct);
                // A generated test may ask for other mock data: switch the mock scenarios (re-read per request) while it runs.
                var mocks = generated.FirstOrDefault(g => g.Id == s.Id)?.Mocks;
                if (mocks is { Count: > 0 } && rc.Mocks.Count > 0)
                    await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks.Select(m => { var c = Json.Deserialize(Json.Serialize(m), new MockDef()); if (mocks.TryGetValue(m.Id, out var a)) c.Active = a; return c; })))], ct);
                var r = await exec.ExecuteAsync(ws, s, rc, run.OrgId, run.RepoId, run.Id, null, run.HeadSha, run.VersionLabel, (src, lvl, text) => Log(run.Id, src, lvl, s.Name, text, CancellationToken.None), ct);
                cp.Done.Add(r);
                if (mocks is { Count: > 0 } && rc.Mocks.Count > 0) await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
                if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                run.ResultsJson = Json.Serialize(cp.Done);
                await db.SaveChangesAsync(ct);
            }
            if (cp.Done.Count != ids.Count || !ids.ToHashSet().SetEquals(cp.Done.Select(d => d.ScenarioId)))
                throw new InvalidOperationException("Lượt chạy chưa có đủ kết quả cho các kịch bản đã yêu cầu.");
            ct.ThrowIfCancellationRequested();
            run.Error = null;
            run.ResultsJson = Json.Serialize(cp.Done);
            run.Status = cp.Done.Any(d => d.Status == "error") ? "Error" : cp.Done.All(d => d.Status == "passed") ? "Passed" : "Failed";
            run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await usage.RecordAsync(run.OrgId, "runner_seconds", (decimal)started.Elapsed.TotalSeconds, 0, repoId: run.RepoId, ct: CancellationToken.None);
            foreach (var l in listeners) await l.OnRunCompletedAsync(run, CancellationToken.None);
            return new JobOutcome.Done(new { run.Status });
        }
        catch (RunnerBusyException)
        {
            ws = ""; // The busy VM never reserved or prepared this workspace.
            run.Status = "Queued";
            await db.SaveChangesAsync(ct);
            return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(15), "waiting_vm_runner");
        }
        catch (OperationCanceledException)
        {
            if ((await jobs.GetAsync(ctx.Job.Id, CancellationToken.None))?.CancelRequested == true)
            {
                run.Status = "Cancelled"; run.EndedAt = clock.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                foreach (var listener in listeners) await listener.OnRunCompletedAsync(run, CancellationToken.None);
            }
            throw;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Run {Id} interrupted", run.Id);
            var retry = ctx.Job.Attempt < ctx.Job.MaxAttempts && ex is RunnerUnavailableException or HttpRequestException or WorkspaceGoneException;
            run.Status = retry ? "Interrupted" : "Error";
            run.Error = ex.Message; run.ResultsJson = Json.Serialize(cp.Done);
            if (!retry) run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await Log(run.Id, "system", "error", "", $"Lượt chạy gián đoạn: {ex.Message}", CancellationToken.None);
            if (retry) return new JobOutcome.Retry(ex.Message);
            foreach (var listener in listeners) await listener.OnRunCompletedAsync(run, CancellationToken.None);
            return new JobOutcome.Fail(ex.Message);
        }
        finally
        {
            if (ws != "") { try { await runner.DestroyAsync(ws, CancellationToken.None); } catch (Exception ex) { log.LogWarning(ex, "Could not remove workspace {Ws}", ws); } }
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
