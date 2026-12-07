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
using PrQuality.Usage;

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
public sealed record GeneratedScenario(Guid Id, string Code, string Name, string Kind, string? Command, string ConfigJson, Dictionary<string, string>? Mocks, string? VisualPurpose = null)
{
    public CheckScenario ToScenario(Guid repoId) => new()
    {
        Id = Id, RepoId = repoId, Name = Name, Kind = Kind, Command = Command, ConfigJson = ConfigJson, CriteriaTagsJson = Json.Serialize(new[] { Code }), Required = false,
    };
}
public sealed record ScenarioResult(Guid ScenarioId, string Name, string Kind, string Status, long DurationMs, List<StepResult> Steps, List<Guid> EvidenceIds, string[] CriteriaTags)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CredentialRejected { get; init; }
    public VisualEvidence? Visual { get; init; }
    public string? ChecksStatus { get; init; }
    /// <summary>How many times the failure showed up out of how many runs of the same test (a failure counts only when it repeats).</summary>
    public int[]? Reproduced { get; init; }
    /// <summary>The same test on the pull request's base commit: whether the failure was already there before this pull request.</summary>
    public BaselineCheck? Baseline { get; init; }
    /// <summary>The agent's attempts to make this AI-written test run (diagnosis, change, outcome), oldest first; null when none were needed.</summary>
    public List<TestRepairAttempt>? Repairs { get; init; }
    /// <summary>What the page showed and asked the network for: the evidence the environment agent reads when a page did not render.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PageEvidence? Page { get; init; }
    internal List<PendingBrowserArtifact> PendingBrowserArtifacts { get; } = [];
}

/// <param name="Status">passes (the pull request caused the failure), fails_same (already failing the same way before it), fails_other (failing differently before it), unavailable (the base could not be run).</param>
public sealed record BaselineCheck(string Status, string Sha, string? Failure, string Detail);

internal sealed record PendingBrowserArtifact(string Kind, string Name, string ContentType, byte[] Bytes, int TtlDays, int? StepIndex = null);


/// <summary>One request of the page and how it ended: answered by the app, by a mock, no mock for it, blocked (outside the sandbox) or failed.</summary>
public sealed record NetworkEntry(string Method, string Url, string? Type, int? Status, string Outcome, string? Mock = null, string? Error = null)
{
    public bool Bad => Outcome is "no_mock" or "blocked" or "failed" || Status >= 400;
    public override string ToString() => $"{Method} {Url} → {(Status?.ToString() ?? "no answer")} ({Outcome}{(Mock is null ? "" : " " + Mock)}{(Error is null ? "" : ": " + Error)})";
}

/// <summary>
/// What a browser scenario saw: the route, why the page was not ready (if it was not), errors on the page, its requests, the visible
/// text and a screenshot. A page that never got ready, threw errors or got no data points at the environment first (mocks, the API
/// address, a missing service), which the environment agent checks before anyone blames the code.
/// </summary>
public sealed record PageEvidence(string Route, int[] Viewport, string? CaptureError, List<string> Errors, List<NetworkEntry> Network, string? Title, string? Text, int Elements)
{
    public byte[]? Screenshot { get; init; }
    public string? CaptureIssue { get; init; }
    /// <summary>The links, buttons and tabs on the page (JSON), for agents that fix selectors.</summary>
    public string? Controls { get; init; }

    public bool NotReady => CaptureError is not null;

    /// <summary>Signs that the environment, not the code, kept the page from working.</summary>
    public bool MissingAppData => Network.Any(n => n.Status == 404 && (n.Type is "fetch" or "xhr" or "http"));
    public bool Suspect => MissingAppData || NotReady && CaptureIssue is not ("target_missing" or "wrong_route" or "target_capture") || Network.Any(n => n.Outcome is "no_mock" or "blocked" || (n.Outcome == "failed" && n.Type is "fetch" or "xhr")) ||
        (Errors.Count > 0 && (Text?.Length ?? 0) < 40);

    /// <summary>Same symptoms: used to see whether a change made any progress.</summary>
    public string Signature => string.Join("|", new[] { CaptureError ?? "" }.Concat(Network.Where(n => n.Bad).Select(n => $"{n.Method} {n.Url} {n.Outcome} {n.Status}").Distinct().OrderBy(x => x))
        .Concat(Errors.Take(3)));

    public string Describe(int maxText = 1200)
    {
        var b = new StringBuilder($"Route {Route} at {Viewport[0]}×{Viewport[1]}. ");
        b.Append(CaptureError is null ? "The page became ready." : $"The page was not ready: {CaptureError}").Append('\n');
        b.Append($"Title: {Title ?? "(none)"} · {Elements} elements.\nVisible text: {(string.IsNullOrWhiteSpace(Text) ? "(none: the page is blank)" : Text.Length > maxText ? Text[..maxText] + "…" : Text)}\n");
        if (Errors.Count > 0) b.Append("Page errors:\n").Append(string.Join('\n', Errors.Take(15).Select(e => "- " + (e.Length > 400 ? e[..400] + "…" : e)))).Append('\n');
        var bad = Network.Where(n => n.Bad).ToList();
        b.Append($"Requests: {Network.Count}, problems: {bad.Count}.\n");
        foreach (var n in bad.Take(25)) b.Append("- ").Append(n).Append('\n');
        foreach (var n in Network.Where(n => !n.Bad).Take(15)) b.Append("  ok ").Append(n).Append('\n');
        return b.ToString();
    }

    public static PageEvidence From(System.Text.Json.JsonElement result, string route, int[] viewport, byte[]? screenshot)
    {
        // Fields the browser left empty (a blocked request has no status) are null, never an error.
        int? Num(System.Text.Json.JsonElement e, string name) => e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
            v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
        string? Str(System.Text.Json.JsonElement e, string name) => e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        var errors = result.TryGetProperty("console", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Array
            ? c.EnumerateArray().Where(x => Str(x, "type") == "error").Select(x => Str(x, "text") ?? "").Where(x => x.Length > 0).Distinct().Take(30).ToList() : [];
        foreach (var step in result.TryGetProperty("steps", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.Array ? st.EnumerateArray() : Enumerable.Empty<System.Text.Json.JsonElement>())
            if (Str(step, "status") == "error" && Str(step, "error") is { Length: > 0 } stepError) errors.Insert(0, stepError);
        var network = result.TryGetProperty("network", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.Array
            ? n.EnumerateArray().Select(x => new NetworkEntry(Str(x, "method") ?? "GET", Str(x, "url") ?? "", Str(x, "type"),
                Num(x, "status"), Str(x, "outcome") ?? "app", Str(x, "mock"), Str(x, "error"))).ToList() : [];
        var page = result.TryGetProperty("page", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object ? p : default;
        return new PageEvidence(Str(result, "capturedRoute") ?? route, viewport, Str(result, "captureError"), errors, network, Str(page, "title"), Str(page, "text"),
            Num(page, "elements") ?? 0) { Screenshot = screenshot, CaptureIssue = Str(result, "captureIssue"),
                Controls = page.ValueKind == System.Text.Json.JsonValueKind.Object && page.TryGetProperty("controls", out var ctl) ? ctl.GetRawText() : null };
    }
}

/// <summary>Implemented by Review: maps run results to criteria, evidence and findings.</summary>
public interface IRunCompletionListener { Task OnRunCompletedAsync(Run run, CancellationToken ct); }

/// <summary>Told when a run stops on a failure of the runner and waits for a person's choice (wait and retry, retry now, stop).</summary>
public interface IRunAttentionListener { Task OnRunNeedsDecisionAsync(Run run, RetryDecision decision, CancellationToken ct); }

/// <summary>Implemented by Fixes: provides the draft changes a Runbox or verification run starts from.</summary>
public interface IDraftSource
{
    Task<DraftSeed?> GetAsync(Guid solutionId, int? version, CancellationToken ct);
}
public sealed record DraftSeed(Guid SolutionId, string Label, int Version, Guid FindingId, Guid PrId, Guid RepoId, string BaseSha, List<FileChange> Changes);

public sealed class ArtifactService(ExecutionDbContext db, IArtifactStore store, LinkSigner signer, IClock clock, UsageDbContext usage)
{
    public async Task<Artifact> SaveAsync(Guid orgId, Guid repoId, Guid? runId, Guid? sessionId, string kind, string name, string contentType, Stream content, string sha, string version, int ttlDays, CancellationToken ct, VisualEvidence? visual = null)
    {
        var id = Guid.NewGuid();
        // The store may add its own prefix (e.g. which bucket holds the object): keep the key it returns.
        var key = await store.PutAsync($"{orgId}/{repoId}/{(runId ?? sessionId)}/{id}-{name}", content, contentType, ct);
        var a = new Artifact { Id = id, OrgId = orgId, RepoId = repoId, RunId = runId, SessionId = sessionId, Kind = kind, Name = name, StorageKey = key, ContentType = contentType, VisualJson = visual is null ? null : Json.Serialize(visual), Size = await store.SizeAsync(key, ct), CommitSha = sha, VersionLabel = version, CreatedAt = clock.UtcNow, ExpiresAt = clock.UtcNow.AddDays(ttlDays) };
        db.Artifacts.Add(a);
        await db.SaveChangesAsync(ct);
        return a;
    }

    internal async Task PublishBrowserAsync(Guid orgId, Guid repoId, Guid? runId, Guid? sessionId, string sha, string version, ScenarioResult result, CancellationToken ct)
    {
        if (result.PendingBrowserArtifacts.Count == 0) return;
        var policies = await usage.Retention.AsNoTracking().Where(p => p.OrgId == orgId).ToDictionaryAsync(p => p.ArtifactKind, ct);
        foreach (var pending in result.PendingBrowserArtifacts)
        {
            var policy = policies.GetValueOrDefault(pending.Kind);
            if (result.Status == "passed" && policy?.StoreForPassedRuns == false) continue;
            using var content = new MemoryStream(pending.Bytes, writable: false);
            var a = await SaveAsync(orgId, repoId, runId, sessionId, pending.Kind, pending.Name, pending.ContentType, content, sha, version,
                policy?.TtlDays ?? pending.TtlDays, ct, pending.Kind == "screenshot" ? result.Visual : null);
            if (pending.StepIndex is { } index) result.Steps[index] = result.Steps[index] with { Frame = a.Id };
            else result.EvidenceIds.Add(a.Id);
        }
        result.PendingBrowserArtifacts.Clear();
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
                var blobs = await github.GetWorkspaceBlobsAsync(server, gref, batch, ct);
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

public sealed class ScenarioExecutor(IRunner runner, ArtifactService artifacts, VisualEvidenceInspector inspector, ILogger<ScenarioExecutor> log)
{
    public static bool NeedsApp(CheckScenario s) => s.Kind is "playwright" or "http";

    internal static bool HasMissingBrowserSelector(GeneratedScenario scenario)
    {
        if (scenario.Kind != "playwright") return false;
        using var config = System.Text.Json.JsonDocument.Parse(scenario.ConfigJson);
        if (!config.RootElement.TryGetProperty("steps", out var steps) || steps.ValueKind != System.Text.Json.JsonValueKind.Array) return false;
        return steps.EnumerateArray().Any(step => step.ValueKind == System.Text.Json.JsonValueKind.Object &&
            step.TryGetProperty("action", out var action) && action.ValueKind == System.Text.Json.JsonValueKind.String &&
            action.GetString() is ("click" or "fill" or "select" or "expectHidden" or "expectDownload" or "expectText" or "expectVisibleInViewport") &&
            (!step.TryGetProperty("selector", out var selector) || selector.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrWhiteSpace(selector.GetString())));
    }

    private static StepResult Step(System.Text.Json.JsonElement step)
    {
        StepBox? box = step.TryGetProperty("box", out var bx) && bx.ValueKind == System.Text.Json.JsonValueKind.Object
            ? new StepBox(bx.GetProperty("x").GetDouble(), bx.GetProperty("y").GetDouble(), bx.GetProperty("w").GetDouble(), bx.GetProperty("h").GetDouble()) : null;
        return new StepResult(step.GetProperty("name").GetString()!, step.GetProperty("status").GetString()!, step.TryGetProperty("error", out var e) ? e.GetString() : null,
            step.TryGetProperty("action", out var ac) ? ac.GetString() : null, box);
    }

    public static string FailureOf(ScenarioResult r) => TestDoctor.FailureOf(r);

    private static List<StepResult> ParseSteps(System.Text.Json.JsonElement result) =>
        result.TryGetProperty("steps", out var list) ? list.EnumerateArray().Select(Step).ToList() : [];

    internal static IEnumerable<(string Level, string Text)> BrowserLogLines(System.Text.Json.JsonElement result)
    {
        var groups = result.GetProperty("console").EnumerateArray().GroupBy(entry => (
            Type: entry.GetProperty("type").GetString(), Text: entry.GetProperty("text").GetString() ?? "",
            Path: entry.TryGetProperty("path", out var path) ? path.GetString() : null));
        foreach (var group in groups)
        {
            var (type, text, path) = group.Key;
            var level = type switch { "error" => "error", "warning" => "warn", "debug" => "debug", _ => System.Text.RegularExpressions.Regex.IsMatch(text, @"\bdebug\b|\[DEBUG\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "debug" : "info" };
            // Older runners return one event per occurrence and do not send a count or resource path.
            var count = group.Sum(entry => entry.TryGetProperty("count", out var n) && n.TryGetInt64(out var times) && times > 0 ? times : 1);
            yield return (level, $"{(count > 1 ? $"[Lặp {count} lần] " : "")}{(path is null ? "" : $"{path} · ")}{text}");
        }
    }

    public async Task<ScenarioResult> ExecuteAsync(string ws, CheckScenario s, RuntimeConfig rc, Guid orgId, Guid repoId, Guid? runId, Guid? sessionId,
        string sha, string version, Func<string, string, string, Task> onLog, CancellationToken ct, int[]? viewportOverride = null, string? routeOverride = null, bool privateRuntime = false, string? visualPurpose = null, bool deferBrowserArtifacts = false, bool recordReplay = false)
    {
        var sw = Stopwatch.StartNew();
        var evidence = new List<Guid>();
        var pending = new List<PendingBrowserArtifact>();
        var steps = new List<StepResult>();
        var tags = Json.Deserialize(s.CriteriaTagsJson, Array.Empty<string>());
        var cfg = Json.Deserialize(s.ConfigJson, new Dictionary<string, System.Text.Json.JsonElement>());
        string status;
        var credentialRejected = false;
        VisualEvidence? visual = null;
        string? checksStatus = null;
        PageEvidence? page = null;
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
                    var traceRequested = Flag("trace");
                    var capture = privateRuntime ? null : new BrowserCaptureOptions(
                        Field("readySelector"), Timeout("navigationTimeoutMs", 60_000), Timeout("dataTimeoutMs", 45_000),
                        Field("expectedRoute"), Field("captureSelector"), RecordSteps: recordReplay || Flag("recordSteps"), KeepTraceOnSuccess: traceRequested,
                        Video: !cfg.TryGetValue("video", out var vid) || vid.ValueKind != System.Text.Json.JsonValueKind.False);
                    string? Field(string name) => cfg.TryGetValue(name, out var field) && field.ValueKind == System.Text.Json.JsonValueKind.String ? field.GetString() : null;
                    bool Flag(string name) => cfg.TryGetValue(name, out var field) && field.ValueKind == System.Text.Json.JsonValueKind.True;
                    int Timeout(string name, int fallback) => cfg.TryGetValue(name, out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number && t.TryGetInt32(out var ms)
                        ? Math.Clamp(ms, 5_000, 120_000) : fallback;
                    System.Text.Json.JsonElement? baseSteps = cfg.TryGetValue("steps", out var st) ? st : null;
                    var purpose = Trim(visualPurpose ?? (tags.Length == 0 ? s.Name : $"{string.Join(", ", tags)} · {s.Name}"), 700);
                    // Capture, look at the image, and capture again with an adjusted route, selector, click or wait while it misses the point.
                    // Only an image that shows the purpose is kept; otherwise the result says why nothing was captured.
                    BrowserResult browse;
                    VisualEvidenceInspector.Inspection? inspection = null;
                    var (captureRoute, captureSteps) = (route, baseSteps);
                    var seenCaptures = new HashSet<string>();
                    var appliedAdjustments = new HashSet<(string? Route, string? Selector, string? Click, int? Wait, string? Zoom)>();
                    var attempt = 0;
                    while (true)
                    {
                        attempt++;
                        seenCaptures.Add(Json.Serialize(new { captureRoute, captureSteps, capture }));
                        browse = await runner.BrowseAsync(ws, new BrowserRequest(captureRoute, viewport, captureSteps, !privateRuntime, role, Capture: !privateRuntime, UseMocks: !privateRuntime, Evidence: capture), ct);
                        if (privateRuntime) break;
                        var observed = PageEvidence.From(browse.Result, captureRoute, viewport, browse.Screenshot);
                        // A direct visit is safe only for assertions. Keep interactive scenarios intact.
                        if (attempt < VisualEvidenceInspector.MaxAttempts && observed.CaptureIssue == "wrong_route" &&
                            capture?.ExpectedRoute is { } target && target != captureRoute && VisualEvidenceInspector.Usable(new VisualRetry("Trang đích", Route: target)) &&
                            (captureSteps is null || captureSteps.Value.ValueKind == System.Text.Json.JsonValueKind.Array &&
                                captureSteps.Value.EnumerateArray().All(step => step.TryGetProperty("action", out var action) &&
                                    action.GetString() is ("expectText" or "expectHidden" or "expectVisibleInViewport" or "expectNoConsole" or "wait"))))
                        {
                            await onLog("system", "info", $"Đang mở trực tiếp trang đích {target} sau khi trình duyệt đến {observed.Route}.");
                            captureRoute = target;
                            continue;
                        }
                        inspection = await inspector.LookAsync(orgId, repoId, browse, captureRoute, viewport, purpose, ParseSteps(browse.Result), ct);
                        // A usable image with a region the inspector could not read is captured again, zoomed on that region, before it is judged.
                        if (inspection.Retry is not { } retry || attempt >= VisualEvidenceInspector.MaxAttempts) break;
                        if (inspection.Passed && retry.Zoom is null) break;
                        if (!appliedAdjustments.Add((retry.Route, retry.ReadySelector, retry.Click, retry.WaitMs, retry.Zoom))) break;
                        var nextRoute = retry.Route ?? captureRoute;
                        var nextSteps = VisualEvidenceInspector.Adjust(captureSteps, retry, beforeSteps: !ParseSteps(browse.Result).All(s => s.Status == "passed"));
                        var nextCapture = retry.ReadySelector is { } sel ? capture! with { ReadySelector = sel } : capture;
                        if (retry.Zoom is { } zoom && nextCapture is not null) nextCapture = nextCapture with { CaptureSelector = zoom };
                        if (nextCapture is not null)
                            nextCapture = VisualEvidenceInspector.AlignRetryCapture(nextCapture, captureRoute, observed.Route, retry);
                        if (seenCaptures.Contains(Json.Serialize(new { captureRoute = nextRoute, captureSteps = nextSteps, capture = nextCapture }))) break;
                        await onLog("system", "info", $"Ảnh lần {attempt} chưa đạt: {inspection.Evidence.Caption} Chụp lại: {retry.Reason}");
                        (captureRoute, captureSteps, capture) = (nextRoute, nextSteps, nextCapture);
                    }
                    route = captureRoute;
                    var result = browse.Result;
                    status = result.GetProperty("status").GetString()!;
                    checksStatus = status == "passed" && !ParseSteps(result).Any(step =>
                        step.Action is "expectText" or "expectVisibleInViewport" or "expectHidden" or "expectDownload" or "expectNoConsole")
                        ? null : status;
                    if (!privateRuntime) page = PageEvidence.From(result, route, viewport, browse.Screenshot);
                    // A page that never showed its content proves nothing: the scenario cannot pass on it, whatever its steps said.
                    if (status == "passed" && capture is not null && page?.CaptureError is { } notShown)
                    {
                        status = "error";
                        steps.Add(page.CaptureIssue == "wrong_route"
                            ? new StepResult("Xác nhận ảnh bằng chứng", "error", notShown)
                            : new StepResult("Trang hiển thị nội dung", "error", $"Trang không hiển thị được nội dung nên không dùng làm bằng chứng: {notShown}"));
                    }
                    foreach (var step in result.GetProperty("steps").EnumerateArray())
                    {
                        if (capture?.RecordSteps == true && step.TryGetProperty("frame", out var fr) && fr.ValueKind == System.Text.Json.JsonValueKind.String &&
                            fr.GetString() is { Length: > 0 and < 2_000_000 } b64)
                        {
                            try { pending.Add(new("frame", $"{s.Name} · bước {steps.Count + 1}.jpg", "image/jpeg", Convert.FromBase64String(b64), 14, steps.Count)); }
                            catch (FormatException) { }
                        }
                        var parsed = Step(step);
                        steps.Add(privateRuntime ? parsed with { Error = parsed.Error is null ? null : "Bước kiểm thử không đạt." } : parsed);
                    }
                    if (!privateRuntime)
                        foreach (var (level, text) in BrowserLogLines(result)) await onLog("browser", level, text);
                    if (inspection is not null)
                    {
                        visual = inspection.Evidence with { Attempts = attempt };
                        if (!inspection.Passed)
                            visual = visual with { Status = visual.Status == "unverified" ? "unverified" : "unusable", Caption = $"Chưa chụp được sau {attempt} lần: {visual.Caption}" };
                        await onLog("system", visual.Status is "issues" or "unusable" or "unverified" ? "warn" : "info", visual.Caption);
                        var blocking = (visual.Observations ?? []).Where(o => o.BlocksPass()).ToArray();
                        if (status == "passed" && tags.Contains("PAGE") && (inspection.Image is null || blocking.Length > 0))
                        {
                            status = inspection.Image is null ? "error" : "failed";
                            steps.Add(new StepResult("Kiểm tra ảnh", status, blocking.Length == 0 ? visual.Caption : string.Join(" · ", blocking.Select(o => $"{o.Location} — {o.Description}"))));
                        }
                        if (inspection.Image is { } shot)
                            pending.Add(new("screenshot", $"{s.Name} · {visual.Route} · {viewport[0]}×{viewport[1]}.png", "image/png", shot, 30));
                    }
                    if (!privateRuntime && browse.AnnotatedScreenshot is { } marked)
                        pending.Add(new("annotated", $"{s.Name} · {route} · {viewport[0]}×{viewport[1]} · đánh dấu lỗi đo được.png", "image/png", marked, 30));
                    if (!privateRuntime && browse.Video is { } recording)
                        pending.Add(new("video", $"{s.Name} · {viewport[0]}×{viewport[1]}.webm", "video/webm", recording, 14));
                    if (!privateRuntime && (status != "passed" || traceRequested) && browse.Trace is { Length: <= 10_000_000 } trace)
                        pending.Add(new("trace", $"{s.Name} · trace.zip", "application/zip", trace, 14));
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
                    if (!privateRuntime) await onLog("http", (int)res.StatusCode >= 400 ? "warn" : "info", $"{method} {path} → {(int)res.StatusCode} ({t.ElapsedMilliseconds} ms) {Trim(text, 300)}");
                    status = (int)res.StatusCode == expect ? "passed" : "failed";
                    credentialRejected = privateRuntime && expect is >= 200 and < 300 && (int)res.StatusCode is 401 or 403;
                    steps.Add(new StepResult($"{method} {path} trả {expect}", status, status == "passed" ? null : $"Nhận {(int)res.StatusCode}, mong đợi {expect}"));
                    if (privateRuntime) break;
                    // An HTTP assertion still hits the real app. Repair its routing/backend, never substitute a passing response.
                    if (status != "passed" && method == "GET" && (int)res.StatusCode == 404 && expect is >= 200 and < 300)
                        page = new(path.Split('?', '#')[0], [1280, 800], null, [], [new(method, path.Split('?', '#')[0], "http", 404, "app")], null, null, 0);
                    var exchange = Json.Serialize(new { request = new { method, path, body = cfg.GetValueOrDefault("body") }, response = new { status = (int)res.StatusCode, timeMs = t.ElapsedMilliseconds, headers = res.Headers.Concat(res.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value)), body = text } });
                    pending.Add(new("http", $"{s.Name}.json", "application/json", Encoding.UTF8.GetBytes(exchange), 30));
                    break;
                }
                default:
                {
                    // Optional input (sent on stdin, base64 so any text is safe) and expected output for terminal programs.
                    var input = cfg.TryGetValue("stdin", out var si) ? si.GetString() : null;
                    var expectOutput = cfg.TryGetValue("expectOutput", out var eo) ? eo.GetString() : null;
                    var command = s.Command ?? "true";
                    var shell = input is null ? command : $"echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(input))} | base64 -d | ( {command} )";
                    var res = await runner.ExecAsync(ws, shell, rc.With(c => c.InstallNetwork = false), privateRuntime ? null : (stream, line) => onLog(stream, stream == "stderr" ? "warn" : "info", line).GetAwaiter().GetResult(), ct);
                    status = res.ExitCode == 0 ? "passed" : "failed";
                    steps.Add(new StepResult(command, status, res.TimedOut ? "Hết thời gian" : res.ExitCode == 0 ? null : $"Mã thoát {res.ExitCode}"));
                    if (expectOutput is not null)
                    {
                        var found = (res.Stdout + res.Stderr).Contains(expectOutput, StringComparison.Ordinal);
                        steps.Add(new StepResult($"Kết quả có \"{Trim(expectOutput, 80)}\"", found ? "passed" : "failed", found ? null : "Không thấy kết quả mong đợi trong output"));
                        if (!found) status = "failed";
                    }
                    if (privateRuntime) break;
                    var logText = $"$ {command}\n" + (input is null ? "" : $"--- input ---\n{input}\n") + $"--- stdout (exit {res.ExitCode}, {res.DurationMs} ms) ---\n{res.Stdout}\n--- stderr ---\n{res.Stderr}";
                    evidence.Add((await artifacts.SaveAsync(orgId, repoId, runId, sessionId, "log", $"{s.Name}.log", "text/plain; charset=utf-8", new MemoryStream(Encoding.UTF8.GetBytes(logText)), sha, version, 30, ct)).Id);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (!deferBrowserArtifacts || !RetryAdvisor.IsTransient(ex)))
        {
            if (!privateRuntime) log.LogWarning(ex, "Scenario {Name} errored", s.Name);
            status = "error";
            var error = privateRuntime ? "Runner không hoàn tất được bước kiểm thử." : ex.Message;
            steps.Add(new StepResult("runner", "error", error));
            await onLog("system", "error", $"{s.Name}: {error}");
        }
        var outcome = new ScenarioResult(s.Id, s.Name, s.Kind, status, sw.ElapsedMilliseconds, steps, evidence, tags)
        { CredentialRejected = credentialRejected, Visual = visual, Page = page, ChecksStatus = checksStatus };
        outcome.PendingBrowserArtifacts.AddRange(pending);
        if (!deferBrowserArtifacts) await artifacts.PublishBrowserAsync(orgId, repoId, runId, sessionId, sha, version, outcome, ct);
        return outcome;
    }

    public Task PublishBrowserAsync(Run run, ScenarioResult outcome, CancellationToken ct) =>
        artifacts.PublishBrowserAsync(run.OrgId, run.RepoId, run.Id, null, run.HeadSha, run.VersionLabel, outcome, ct);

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
        Guid? reviewRunId, Guid? solutionId, int? draftVersion, CancellationToken ct, string? idempotencyKey = null, IReadOnlyList<GeneratedScenario>? generated = null, RunSnapshot? snapshot = null, string? groupKey = null, Guid? privateOwnerId = null)
    {
        if (privateOwnerId is not null) reviewRunId = null;
        var ids = scenarioIds.Concat((generated ?? []).Select(g => g.Id)).ToList();
        var key = idempotencyKey ?? (reviewRunId is { } rr ? $"run:review:{rr}:{string.Join(',', ids.OrderBy(x => x))}" : $"run:{Guid.NewGuid()}");
        var run = new Run
        {
            Id = Guid.NewGuid(), OrgId = repo.OrgId, RepoId = repo.Id, PrivateOwnerId = privateOwnerId, PrId = pr?.Id, PrNumber = pr?.Number, HeadSha = sha, VersionLabel = version,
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
public sealed class RunCheckpoint
{
    public string? ProfileHash { get; set; }
    public RuntimeConfig? PreparedProfile { get; set; }
    public List<string> RequiredNames { get; set; } = [];
    public List<ScenarioResult> Done { get; set; } = [];
    /// <summary>Failures of the runner so far (each read by the agent), and whether the one automatic retry of an agent's run was used.</summary>
    public int Retries { get; set; }
    public bool AutoRetried { get; set; }
    public List<string> Failures { get; set; } = [];
}

public sealed class RunVerifyHandler(ExecutionDbContext db, ProjectsDbContext projects, WorkspaceBuilder builder, IRunner runner, ScenarioExecutor exec, RunboxEnvRunner envRunner,
    IEnumerable<IDraftSource> drafts, IEnumerable<IRunCompletionListener> listeners, IUsageMeter usage, IClock clock, ILogger<RunVerifyHandler> log, RunLogSink logs, JobQueue jobs, RunboxEnvAgent envAgent, PersonalRuntimeInputs personalInputs, CurrentUserAccessor actor, RepoAuthorizer auth,
    RetryAdvisor advisor, IEnumerable<IRunAttentionListener> attention, TestDoctor testDoctor) : IJobHandler
{
    public string Kind => "run.verify";

    /// <summary>How many times the agent may repair the environment for one scenario's page.</summary>
    public const int MaxPageRepairs = 2;
    public const int MaxPageRepairsPerRun = 4;
    /// <summary>Diagnoses of failed AI-written tests per run (each scenario gets at most <see cref="TestDoctor.MaxAttempts"/> runs).</summary>
    public const int MaxTestRepairsPerRun = 12;
    /// <summary>Runs of a solution check (old code vs the fix): their tests are expected to fail on the old code, so they are compared, not repaired.</summary>
    private static bool SolutionCheck(Run run) => run.SolutionId is not null || run.TriggeredBy.StartsWith("kiểm tra ", StringComparison.Ordinal);

    private static string PublicMocks(RuntimeConfig rc) => Json.Serialize(rc.Mocks.Select(m => new
    {
        m.Id, m.Name, m.Method, m.Path, m.Description, m.Body,
        scenarios = m.Scenarios.Select(s => new { s.Name, s.Status, s.Body }),
    }));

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
        rc.ResolvedSecrets = [];
        var cp = ctx.Checkpoint<RunCheckpoint>();
        var privateRun = run.PrivateOwnerId is not null;
        var personalScope = new PersonalRuntimeScope(run.OrgId, run.RepoId, run.PrivateOwnerId.GetValueOrDefault());
        var trial = privateRun ? new RunboxTrial() : null;
        var needsApp = scenarios.Any(ScenarioExecutor.NeedsApp);
        var ws = "";
        var started = Stopwatch.StartNew();
        // Runner notes (starting the VM, waiting for a place on it, why it could not start) go to this run's log.
        using var notice = RunnerNotice.Use(text => Log(run.Id, "system", "info", "runner", text, CancellationToken.None));
        try
        {
            if (privateRun)
            {
                await personalInputs.EstablishOwnerAsync(personalScope, actor, ct);
                await auth.RequireAsync(run.RepoId, RepoAction.RunTests, ct);
                await auth.RequireAsync(run.RepoId, RepoAction.RunboxEnv, ct);
            }
            if (run.Status == "WaitingDecision" && Json.Deserialize<RetryDecision?>(run.DecisionJson, null) is { } pending)
            {
                if (pending.Choice is null)
                {
                    if (clock.UtcNow < pending.ExpiresAt)
                        return new JobOutcome.WaitUntil(Min(clock.UtcNow.AddSeconds(10), pending.ExpiresAt), "waiting_decision");
                    return await StopAsync(run, cp, privateRun, $"Không ai chọn hướng tiếp theo trong {Math.Round(advisor.DecisionTimeout.TotalMinutes)} phút nên lượt chạy đã dừng. Lỗi: {pending.Summary}");
                }
                if (pending.Choice == RetryDecision.Stop)
                    return await StopAsync(run, cp, privateRun, $"Đã dừng theo lựa chọn của bạn. Lỗi: {pending.Summary}");
                run.DecisionJson = null; run.Error = null; run.Status = "Queued";
                await db.SaveChangesAsync(ct);
                var max = await advisor.MaxRetriesAsync(ct);
                if (pending.Choice == RetryDecision.WaitRetry)
                {
                    await Log(run.Id, "system", "info", "", $"Đã chọn: chờ {RetryAdvisor.Describe(pending.WaitSeconds)} rồi thử lại (lần {cp.Retries + 1}/{max + 1}).", ct);
                    return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(pending.WaitSeconds), "retry_after_decision");
                }
                await Log(run.Id, "system", "info", "", $"Đã chọn: thử lại ngay (lần {cp.Retries + 1}/{max + 1}).", ct);
            }
            if (trial is not null && run.Status == "WaitingInput")
            {
                if (run.InputWaitSince <= clock.UtcNow.AddDays(-1))
                    throw AppException.Conflict("runtime_input_wait_expired", "Đã hết thời gian chờ cấu hình thử nghiệm. Hãy chạy lại.");
                trial.Add(cp.RequiredNames, "startup");
                await personalInputs.LoadAsync(personalScope, trial, ct);
                if (trial.Missing().Count > 0) return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(20), "waiting_personal_inputs");
            }
            run.Status = "Preparing"; run.StartedAt ??= clock.UtcNow; run.RunnerId = runner.Id;
            run.InputWaitSince = null;
            await db.SaveChangesAsync(ct);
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
            await Log(run.Id, "system", "info", "", $"Bắt đầu lượt chạy ({scenarios.Count} kịch bản) do {run.TriggeredBy} khởi chạy. Đang lấy mã nguồn tại commit {run.HeadSha[..Math.Min(7, run.HeadSha.Length)]}{(changes is null ? "" : $" kèm bản sửa {run.VersionLabel}")}.", ct);
            var files = await builder.FilesAsync(repo, run.HeadSha, changes, ct);
            if (needsApp)
            {
                if (cp.PreparedProfile is null)
                {
                    rc.ResolvedSecrets = [];
                    if (privateRun || rc.Mocks.Count == 0)
                    {
                        await Log(run.Id, "system", "info", "env.setup", privateRun
                            ? "Đang xác định cấu hình cá nhân mà dự án cần."
                            : "Đang phân tích và tạo dữ liệu giả lập cho các API cần kiểm thử.", ct);
                        var proposal = await envAgent.ProposeTrialAsync(repo, files, useMocks: !privateRun, ct);
                        if (proposal is null)
                            await Log(run.Id, "system", "warn", "env.setup", "Agent chưa phân tích được dự án (lỗi AI hoặc trả lời không hợp lệ); dùng hồ sơ đã lưu hoặc lệnh chạy phát hiện tự động.", ct);
                        if (!privateRun && proposal is not null)
                        {
                            if (proposal.Dependencies is { Count: > 0 } deps)
                                await Log(run.Id, "system", "info", "env.dependencies", "Kết nối ra ngoài: " + string.Join("; ", deps.Select(d =>
                                    $"{d.Name} → {d.Handling switch { "mock" => "giả lập", "builtin" => "chế độ giả lập có sẵn", "not_needed" => "không cần", _ => "không giả lập được" }}")), ct);
                            // Synthetic data only: stop before install when a needed connection cannot be mocked.
                            if (MockCoverage.Blocker(proposal) is { } blocked) throw new InvalidOperationException(blocked);
                        }
                        if (proposal?.Profile is { } proposed)
                        {
                            var suggested = RunboxProfiles.FromJson(proposed, rc);
                            var hasConfiguredProfile = RunboxProfiles.IsConfigured(profile?.ConfigJson) || snapshot is not null;
                            if (!hasConfiguredProfile || privateRun) rc = suggested;
                            else if (suggested.Mocks.Count > 0)
                            {
                                rc.Mocks = suggested.Mocks;
                                foreach (var pair in suggested.Env.Where(pair => pair.Value.Contains("{{mock}}") ||
                                    pair.Key.EndsWith("USE_MOCK", StringComparison.Ordinal) || pair.Key.EndsWith("ENABLE_MOCK", StringComparison.Ordinal)))
                                    rc.Env[pair.Key] = pair.Value;
                            }
                        }
                        else if (profile is null && snapshot is null && RunboxFallback.Detect(files) is { } fallback) rc = fallback;
                        cp.RequiredNames = proposal?.RequiredVariables?.Where(RunboxTrial.ValidName).Distinct().Take(40).ToList() ?? [];
                    }
                    if (trial is not null)
                    {
                        rc = trial.ConfigureProfile(rc, files, cp.RequiredNames);
                        cp.RequiredNames = trial.Fields.Select(f => f.Name).ToList();
                    }
                    else
                    {
                        rc.SecretEnv = [];
                        await Log(run.Id, "system", "info", "env.profile", rc.Mocks.Count > 0
                            ? $"Đã chuẩn bị {rc.Mocks.Count} API giả lập cho lượt kiểm thử."
                            : "Chưa tìm thấy API có thể giả lập. Sẽ kiểm tra khả năng khởi động của dự án.", ct);
                    }
                    cp.PreparedProfile = rc;
                    if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                }
                rc = cp.PreparedProfile;
                if (trial is not null)
                {
                    trial.Add(cp.RequiredNames, "startup");
                    await personalInputs.LoadAsync(personalScope, trial, ct);
                    if (trial.Missing().Count > 0) return await WaitForInputsAsync(run, ctx, cp, trial);
                }
            }
            // The agent's own steps keep their fields for the terminal; other events are one line for people.
            Task OnEvent(string type, object payload) => type.StartsWith("agent.", StringComparison.Ordinal)
                ? Log(run.Id, "agent", "info", type, Json.Serialize(payload), CancellationToken.None)
                : Log(run.Id, "system", "info", type, EventText(payload), CancellationToken.None);
            Task OnOutput(string src, string stream, string line) => Log(run.Id, stream, stream == "stderr" ? "warn" : "info", src, line, CancellationToken.None);
            ws = $"run-{run.Id:N}";
            await runner.PrepareAsync(ws, files, rc, ct, waitForVm: false);
            await Log(run.Id, "system", "info", "", $"Workspace sẵn sàng tại commit {run.HeadSha[..Math.Min(7, run.HeadSha.Length)]} · phiên bản {run.VersionLabel}", ct);
            run.Status = "Running";
            await db.SaveChangesAsync(ct);
            if (needsApp)
            {
                // Same start as Runbox: mocks, cached dependency install, build, start, readiness from the repository's environment profile.
                var boot = await envRunner.RunAsync(repo, ws, rc, files, null, OnEvent, OnOutput,
                    maxRepairs: await advisor.MaxRetriesAsync(ct), ct, sessionDraft: true, trial: trial, allowSharedSecrets: false);
                if (!boot.Ok && boot.Diagnosis?.MissingVariables is { Count: > 0 } missing)
                {
                    if (trial is not null)
                    {
                        await personalInputs.InvalidateAsync(personalScope, trial, missing, ct);
                        trial.Add(missing, "startup");
                        if (trial.Missing().Count > 0)
                        {
                            cp.PreparedProfile = boot.Config;
                            await personalInputs.LoadAsync(personalScope, trial, ct);
                            if (trial.Missing().Count > 0) return await WaitForInputsAsync(run, ctx, cp, trial);
                            cp.RequiredNames = trial.Fields.Select(f => f.Name).ToList();
                            if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                            return new JobOutcome.WaitUntil(clock.UtcNow, "retry_saved_configuration");
                        }
                    }
                    else
                    {
                        var requested = new RunboxTrial();
                        requested.Add(missing, "startup");
                        run.InputsJson = Json.Serialize(requested.Fields);
                        throw AppException.Conflict("run_needs_data", "Thiếu dữ liệu chạy thử. Hãy chạy bằng cấu hình cá nhân hoặc cập nhật mock của dự án.");
                    }
                }
                if (!boot.Ok && boot.Diagnosis?.Kind == "infrastructure")
                    throw new RunboxBootFailed(boot.Diagnosis.Summary, true, boot.Last.Step, privateRun ? null : boot.Last.LogTail);
                if (!boot.Ok) throw new InvalidOperationException(boot.Diagnosis?.Summary ?? boot.Last.Message);
                rc = boot.Config;
            }
            if (needsApp) cp.PreparedProfile = rc;
            if (!privateRun) run.PublicMocksJson = PublicMocks(rc);
            await db.SaveChangesAsync(ct);
            var profileHash = Hashing.Sha256Hex(Json.Serialize(rc.With(c => c.ResolvedSecrets = [])));
            if (privateRun && cp.Done.Count > 0)
            {
                // A new lease may resolve rotated values. Repeat every scenario in the new private workspace.
                cp.Done.Clear();
                cp.ProfileHash = null;
            }
            if (cp.ProfileHash is not null && cp.ProfileHash != profileHash)
                throw new InvalidOperationException("Môi trường đã thay đổi kể từ lần chạy trước.");
            cp.ProfileHash = profileHash;
            run.EffectiveProfileHash = profileHash;
            // Symptoms the agent could not fix are not handed to it again in this run; the agent is called a few times per run at most.
            var hopeless = new HashSet<string>();
            var pageRepairs = 0;
            var testRepairs = 0;
            foreach (var s in scenarios.Where(s => cp.Done.All(d => d.ScenarioId != s.Id)))
            {
                ct.ThrowIfCancellationRequested();
                await Log(run.Id, "system", "info", s.Name, $"Đang chạy kịch bản {s.Name}.", ct);
                // A generated test may ask for other mock data: switch the mock scenarios (re-read per request) while it runs.
                var scenario = generated.FirstOrDefault(g => g.Id == s.Id);
                var mocks = scenario?.Mocks;
                Task UseScenarioMocks() => mocks is { Count: > 0 } && rc.Mocks.Count > 0
                    ? runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks.Select(m => { var c = Json.Deserialize(Json.Serialize(m), new MockDef()); if (mocks.TryGetValue(m.Id, out var a)) c.Active = a; return c; })))], ct)
                    : Task.CompletedTask;
                await UseScenarioMocks();
                Task<ScenarioResult> Execute(CheckScenario? test = null) => exec.ExecuteAsync(ws, test ?? s, rc, run.OrgId, run.RepoId, run.Id, null, run.HeadSha, run.VersionLabel, (src, lvl, text) => Log(run.Id, src, lvl, s.Name, text, CancellationToken.None), ct, privateRuntime: privateRun, visualPurpose: $"{run.TriggeredBy} · {scenario?.VisualPurpose ?? (scenario is null ? s.Name : $"{scenario.Code} · {s.Name}")}", deferBrowserArtifacts: true,
                    recordReplay: scenario is not null && RunnerHistory.RunType(run) == "check");
                var r = await Execute();
                // The page did not work and the signs point at the environment (not ready, requests without data, a crash on an empty page):
                // the agent looks at it like a person would, changes mocks or the profile, and the scenario runs again. A change stays only
                // when the page got better; one that a scenario then passes with is remembered for the repository.
                for (var repair = 0; repair < MaxPageRepairs && pageRepairs < MaxPageRepairsPerRun && needsApp && !privateRun && r.Status != "passed" &&
                    r.Page is { Suspect: true } seen && !hopeless.Contains(seen.Signature); repair++)
                {
                    pageRepairs++;
                    await Log(run.Id, "system", "info", "env.page", $"Trang {seen.Route} của kịch bản {s.Name} chưa hiển thị đúng. Agent đang kiểm tra môi trường.", ct);
                    var before = rc;
                    var fix = await envRunner.RepairPageAsync(repo, ws, rc, files, seen, s.Name, OnEvent, OnOutput, ct);
                    if (!fix.Changed)
                    {
                        hopeless.Add(seen.Signature);
                        if (fix.Diagnosis.Kind == "code")
                            await Log(run.Id, "system", "warn", "env.code_error", $"Lỗi nằm ở code của dự án: {fix.Diagnosis.Summary}", ct);
                        break;
                    }
                    rc = fix.Config;
                    // The mocks the agent ended with are what the scenario runs on (whatever it tried on the way).
                    await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
                    await UseScenarioMocks();
                    var again = await Execute();
                    // Better: it passed, the page now shows its content, or it got past the screen it was stuck on (other text, more of it).
                    // More failing requests do not count against it: a page that gets further makes more calls.
                    var better = again.Status == "passed" || again.Page is { } now &&
                        ((seen.NotReady && !now.NotReady) || (seen.MissingAppData && !now.MissingAppData && !now.NotReady) ||
                         (now.NotReady == seen.NotReady && now.Text != seen.Text && (now.Text?.Length ?? 0) > (seen.Text?.Length ?? 0)));
                    if (!better)
                    {
                        // Same symptoms (or worse): the change was not the cause. Put the environment back as it was.
                        hopeless.Add(seen.Signature);
                        rc = before;
                        if (fix.Restarted) await envRunner.StartAsync(repo, ws, rc, OnOutput, ct);
                        await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
                        await UseScenarioMocks();
                        await Log(run.Id, "system", "warn", "env.page", "Thay đổi của agent không làm trang tốt hơn nên môi trường được trả lại như trước.", ct);
                        break;
                    }
                    r = again;
                    cp.PreparedProfile = rc;
                    profileHash = Hashing.Sha256Hex(Json.Serialize(rc.With(c => c.ResolvedSecrets = [])));
                    cp.ProfileHash = profileHash;
                    run.EffectiveProfileHash = profileHash;
                    run.PublicMocksJson = PublicMocks(rc);
                    await Log(run.Id, "system", "info", "env.page", $"Agent đã sửa môi trường: {fix.Diagnosis.Summary}", ct);
                    if (r.Page is null or { NotReady: false })
                    {
                        try { await envRunner.RememberAsync(repo, rc, fix.Diagnosis.Summary ?? "Agent sửa môi trường theo trang", ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Run {Id}: could not remember the repaired profile", run.Id); }
                    }
                }
                // An AI-written test that still fails: suspect the test before the product. The agent reads the failure, corrects the test
                // (never loosening it) and runs it again, up to TestDoctor.MaxAttempts runs, stopping when the same failure comes back after a
                // change. A test that never ran cleanly is "not verified", never a product bug; only a sound test that fails is.
                if (scenario is not null && !privateRun && !SolutionCheck(run) && r.Status != "passed")
                {
                    var attempts = new List<TestRepairAttempt>();
                    var current = s;
                    var seen = new Dictionary<string, int>();
                    string? cause = null;
                    for (var attempt = 1; attempt < TestDoctor.MaxAttempts && r.Status != "passed" && testRepairs < MaxTestRepairsPerRun; attempt++)
                    {
                        var failure = TestDoctor.FailureOf(r);
                        if ((seen[failure] = seen.GetValueOrDefault(failure) + 1) >= 2 && attempts.Count > 0)
                        {
                            await Log(run.Id, "system", "info", s.Name, "Sau khi sửa, test vẫn lỗi y như trước: dừng thử lại.", ct);
                            break;
                        }
                        testRepairs++;
                        TestRepairAnswer d;
                        try { d = await testDoctor.DiagnoseAsync(run.OrgId, run.RepoId, current, scenario.VisualPurpose ?? scenario.Name, r, attempts, ct); }
                        catch (AiOutputException ex)
                        {
                            // Its corrections kept breaking the rules (loosening the test…): refused, the test stays unverified.
                            attempts.Add(new(attempt, failure, "test", "Agent chỉ đề xuất được bản sửa vi phạm quy tắc.", null, null, string.Join(" ", ex.Errors.Take(4)), null));
                            await Log(run.Id, "system", "warn", s.Name, $"Bản sửa test bị từ chối: {string.Join(" ", ex.Errors.Take(4))}", ct);
                            cause = "unclear";
                            break;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log.LogWarning("Run {Id}: test doctor unavailable: {Error}", run.Id, ex.Message);
                            attempts.Add(new(attempt, failure, "unclear", "Chưa nhận được chẩn đoán hợp lệ của agent.", null, null, null, null));
                            cause = "unclear";
                            break;
                        }
                        cause = d.Cause;
                        if (d.Cause != "test" || d.Parsed() is not { } fixedConfig)
                        {
                            attempts.Add(new(attempt, failure, d.Cause, d.Reason, null, null, null, null));
                            await Log(run.Id, "system", d.Cause == "product" ? "warn" : "info", s.Name, $"Agent xem lỗi test: {d.Reason}", ct);
                            break;
                        }
                        var refused = TestDoctor.Guard(current, d);
                        var (before, after) = TestDoctor.Diff(current.ConfigJson, fixedConfig);
                        if (refused.Count > 0)
                        {
                            attempts.Add(new(attempt, failure, d.Cause, d.Reason, d.Change, d.ExpectationChange, string.Join(" ", refused), null, before, after));
                            await Log(run.Id, "system", "warn", s.Name, $"Bản sửa test bị từ chối: {string.Join(" ", refused)}", ct);
                            cause = "unclear";
                            break;
                        }
                        await Log(run.Id, "system", "info", s.Name, $"Lần {attempt + 1}: agent sửa test ({d.Change}) và chạy lại. {d.Reason}", ct);
                        current = new CheckScenario { Id = s.Id, RepoId = s.RepoId, Name = s.Name, Kind = s.Kind, Command = s.Command, ConfigJson = fixedConfig.GetRawText(), CriteriaTagsJson = s.CriteriaTagsJson, Required = false };
                        await UseScenarioMocks();
                        r = await Execute(current);
                        attempts.Add(new(attempt, failure, d.Cause, d.Reason, d.Change, d.ExpectationChange, null, r.Status, before, after));
                    }
                    if (attempts.Count > 0)
                    {
                        // The test as it finally ran is what the run reports (and what a person re-runs).
                        if (!ReferenceEquals(current, s))
                            generated[generated.FindIndex(g => g.Id == s.Id)] = scenario with { ConfigJson = current.ConfigJson };
                        if (!ReferenceEquals(current, s)) run.GeneratedJson = Json.Serialize(generated);
                        if (r.Status != "passed" && cause != "product")
                        {
                            var why = attempts[^1].Rejected ?? attempts[^1].Reason;
                            r = r with
                            {
                                Status = "error",
                                Steps = [.. r.Steps, new StepResult("Chưa kiểm chứng được", "error",
                                    $"Sau {attempts.Count(a => a.Outcome is not null) + 1} lần chạy, test do AI viết vẫn chưa chạy đúng ({cause switch { "environment" => "môi trường", "test" => "test", _ => "chưa rõ nguyên nhân" }}): {why}")],
                            };
                        }
                        r = r with { Repairs = attempts };
                    }
                }
                if (r.CredentialRejected && trial?.AuthInputs is { Count: > 0 } stale)
                {
                    await personalInputs.InvalidateAsync(personalScope, trial, stale, ct);
                    await Log(run.Id, "system", "warn", "env.inputs_required", "Dịch vụ thử nghiệm từ chối xác thực. Cần xác nhận lại cấu hình cá nhân.", ct);
                    return await WaitForInputsAsync(run, ctx, cp, trial);
                }
                await exec.PublishBrowserAsync(run, r, ct);
                cp.Done.Add(r);
                await Log(run.Id, "system", r.Status == "passed" ? "info" : "warn", s.Name,
                    $"Kịch bản {s.Name}: {r.Status} sau {r.DurationMs / 1000.0:0.#} giây · {r.Steps.Count} bước · {r.EvidenceIds.Count} bằng chứng.", ct);
                if (mocks is { Count: > 0 } && rc.Mocks.Count > 0) await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
                if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                run.ResultsJson = Json.Serialize(cp.Done);
                await db.SaveChangesAsync(ct);
            }
            if (cp.Done.Count != ids.Count || !ids.ToHashSet().SetEquals(cp.Done.Select(d => d.ScenarioId)))
                throw new InvalidOperationException("Lượt chạy chưa có đủ kết quả cho các kịch bản đã yêu cầu.");
            // A failing AI-written test is a finding only when it fails again, and it is the pull request's only when the base commit passes it.
            if (!privateRun && needsApp && !SolutionCheck(run) && generated.Count > 0 && cp.Done.Any(d => d.Status == "failed" && generated.Any(g => g.Id == d.ScenarioId)))
            {
                var oldWs = ws;
                await ConfirmFailuresAsync(run, repo, ws, rc, generated, cp.Done, OnEvent, OnOutput, () => { ws = ""; return runner.DestroyAsync(oldWs, CancellationToken.None); }, ct);
            }
            ct.ThrowIfCancellationRequested();
            run.Error = null;
            run.InputsJson = "[]";
            run.ResultsJson = Json.Serialize(cp.Done);
            run.Status = cp.Done.Any(d => d.Status == "error") ? "Error" : cp.Done.All(d => d.Status == "passed") ? "Passed" : "Failed";
            run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await Log(run.Id, "system", run.Status == "Passed" ? "info" : "warn", "",
                $"Kết thúc: {run.Status} · {cp.Done.Count(d => d.Status == "passed")}/{cp.Done.Count} kịch bản đạt · {started.Elapsed.TotalSeconds:0} giây.", CancellationToken.None);
            await usage.RecordAsync(run.OrgId, "runner_seconds", (decimal)started.Elapsed.TotalSeconds, 0, repoId: run.RepoId, ct: CancellationToken.None);
            foreach (var l in privateRun ? [] : listeners) await l.OnRunCompletedAsync(run, CancellationToken.None);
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
                foreach (var listener in privateRun ? [] : listeners) await listener.OnRunCompletedAsync(run, CancellationToken.None);
            }
            throw;
        }
        catch (Exception ex) when (RetryAdvisor.IsTransient(ex) && !ct.IsCancellationRequested)
        {
            // A known temporary runner failure resumes from the last completed scenario.
            log.LogWarning("Run {Id}: runner failure {Type}", run.Id, ex.GetType().Name);
            var max = await advisor.MaxRetriesAsync(CancellationToken.None);
            var reason = RetryAdvisor.Reason(ex);
            if (trial is not null) reason = trial.Redact(reason);
            var boot = ex as RunboxBootFailed;
            cp.Retries++;
            if (RetryAdvisor.AutomaticDelay(ex, cp.Retries, max) is { } delay)
            {
                cp.Failures.Add($"lần {cp.Retries}: {reason}");
                cp.AutoRetried = true;
                if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                run.Status = "Queued";
                run.ResultsJson = Json.Serialize(cp.Done);
                await db.SaveChangesAsync(CancellationToken.None);
                await Log(run.Id, "system", "info", "", $"{reason}. Tôi sẽ tự thử lại sau {RetryAdvisor.Describe(delay)}.", CancellationToken.None);
                return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(delay), "retry_infrastructure");
            }
            var facts = new FailureFacts(boot is null ? "runner" : "boot", reason, boot?.Step, boot?.LogTail, cp.Retries, max, cp.Failures.ToList(), runner.Id);
            await Log(run.Id, "system", "warn", "", $"{reason}. Agent đang phân tích lỗi để chọn hướng tiếp theo.", CancellationToken.None);
            var advice = await advisor.AdviseAsync(run.OrgId, run.RepoId, facts, CancellationToken.None);
            cp.Failures.Add($"lần {cp.Retries}: {reason} — {advice.Summary}");
            run.ResultsJson = Json.Serialize(cp.Done);
            await Log(run.Id, "system", "warn", "analysis", $"Phân tích: {advice.Summary}{(advice.Explanation is { Length: > 0 } x ? " " + x : "")}", CancellationToken.None);
            if (advice.Action == "stop")
                return await StopAsync(run, cp, privateRun, advice.AdminAction is { Length: > 0 } who ? $"{advice.Summary} {who}" : advice.Summary);
            if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
            if (RunnerHistory.RunType(run) != "run" && !cp.AutoRetried)
            {
                cp.AutoRetried = true;
                if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
                run.Status = "Queued";
                await db.SaveChangesAsync(CancellationToken.None);
                await Log(run.Id, "system", "info", "", $"Lượt chạy do agent khởi tạo: tôi tự chờ {RetryAdvisor.Describe(advice.WaitSeconds)} rồi thử lại một lần (lần {cp.Retries + 1}/{max + 1}). Nếu vẫn lỗi, tôi sẽ hỏi bạn.", CancellationToken.None);
                return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(advice.WaitSeconds), "retry_after_analysis");
            }
            var decision = RetryDecision.From(advice, facts, clock.UtcNow, advisor.DecisionTimeout);
            run.Status = "WaitingDecision";
            run.DecisionJson = Json.Serialize(decision);
            run.Error = decision.Summary;
            await db.SaveChangesAsync(CancellationToken.None);
            await Log(run.Id, "system", "warn", "decision", $"Chờ bạn chọn hướng tiếp theo trong {Math.Round(advisor.DecisionTimeout.TotalMinutes)} phút: {string.Join(" · ", decision.Options.Select(o => o.Label))}.", CancellationToken.None);
            foreach (var listener in privateRun ? [] : attention)
            {
                try { await listener.OnRunNeedsDecisionAsync(run, decision, CancellationToken.None); }
                catch (Exception notifyError) { log.LogWarning(notifyError, "Could not announce run {Id} waiting for a choice", run.Id); }
            }
            return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(10), "waiting_decision");
        }
        catch (Exception ex)
        {
            if (!privateRun) log.LogWarning(ex, "Run {Id} interrupted", run.Id);
            else log.LogWarning("Private run {Id} interrupted: {Type}", run.Id, ex.GetType().Name);
            var error = !privateRun || ex is AppException { Code: "runtime_input_wait_expired" } ? ex.Message : "Lượt kiểm thử riêng bị gián đoạn. Xem bước môi trường gần nhất hoặc chạy lại bằng mock.";
            run.Status = "Error";
            run.Error = error; run.ResultsJson = Json.Serialize(cp.Done);
            run.EndedAt = clock.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            await Log(run.Id, "system", "error", "", $"Lượt chạy gián đoạn: {error}", CancellationToken.None);
            foreach (var listener in privateRun ? [] : listeners) await listener.OnRunCompletedAsync(run, CancellationToken.None);
            return new JobOutcome.Fail(error);
        }
        finally
        {
            if (ws != "") { try { await runner.DestroyAsync(ws, CancellationToken.None); } catch (Exception ex) { log.LogWarning(ex, "Could not remove workspace {Ws}", ws); } }
        }
    }

    /// <summary>
    /// Confirms each failing AI-written test: it runs again (a failure that does not repeat is unstable, not a finding), then the head
    /// workspace is removed and the same tests run on the pull request's base commit, to tell a failure the pull request caused from
    /// one that was already there.
    /// </summary>
    private async Task ConfirmFailuresAsync(Run run, Repository repo, string ws, RuntimeConfig rc, List<GeneratedScenario> generated, List<ScenarioResult> done,
        Func<string, object, Task> onEvent, Func<string, string, string, Task> onOutput, Func<Task> releaseHead, CancellationToken ct)
    {
        Task UseMocks(GeneratedScenario g) => g.Mocks is { Count: > 0 } chosen && rc.Mocks.Count > 0
            ? runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks.Select(m => { var c = Json.Deserialize(Json.Serialize(m), new MockDef()); if (chosen.TryGetValue(m.Id, out var a)) c.Active = a; return c; })))], ct)
            : runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
        Task<ScenarioResult> Run(string workspace, GeneratedScenario g) => exec.ExecuteAsync(workspace, g.ToScenario(run.RepoId), rc, run.OrgId, run.RepoId, null, null, run.HeadSha, run.VersionLabel,
            (src, lvl, text) => Log(run.Id, src, lvl, g.Name, text, CancellationToken.None), ct, visualPurpose: g.VisualPurpose, deferBrowserArtifacts: true);
        var failing = done.Select((d, i) => (d, i)).Where(x => x.d.Status == "failed" && generated.Any(g => g.Id == x.d.ScenarioId)).Take(4).ToList();
        var confirmed = new List<(int Index, GeneratedScenario Test, string Failure)>();
        foreach (var (d, i) in failing)
        {
            var g = generated.First(x => x.Id == d.ScenarioId);
            await Log(run.Id, "system", "info", g.Name, "Test lỗi: chạy lại lần nữa để chắc lỗi lặp lại được.", ct);
            await UseMocks(g);
            var again = await Run(ws, g);
            if (again.Status == "passed")
            {
                done[i] = d with
                {
                    Status = "error", Reproduced = [1, 2],
                    Steps = [.. d.Steps, new StepResult("Chưa kiểm chứng được", "error", "Kết quả không ổn định: chạy lại cùng điều kiện thì đạt. Không tính là lỗi.")],
                };
                await Log(run.Id, "system", "warn", g.Name, "Lần chạy lại đạt: kết quả không ổn định, không tính là lỗi.", ct);
                continue;
            }
            done[i] = d with { Reproduced = [2, 2] };
            confirmed.Add((i, g, ScenarioExecutor.FailureOf(d)));
        }
        await runner.WriteFilesAsync(ws, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
        if (confirmed.Count == 0) return;
        var pr = run.PrId is { } prId ? await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prId, ct) : null;
        var baseSha = pr?.BaseSha;
        void Mark(string status, string? failure, string detail, int index) => done[index] = done[index] with { Baseline = new(status, baseSha ?? "", failure, detail) };
        if (string.IsNullOrEmpty(baseSha) || baseSha == run.HeadSha || pr!.Kind != "pull")
        {
            foreach (var c in confirmed) Mark("unavailable", null, "Không có commit gốc để so sánh.", c.Index);
            return;
        }
        // One workspace at a time on the runner: the head one is no longer needed.
        await releaseHead();
        var baseWs = $"base-{run.Id:N}";
        try
        {
            await Log(run.Id, "system", "info", "", $"Chạy đối chứng {confirmed.Count} test lỗi trên commit gốc {baseSha[..Math.Min(7, baseSha.Length)]} của PR.", ct);
            var files = await builder.FilesAsync(repo, baseSha, null, ct);
            await runner.PrepareAsync(baseWs, files, rc, ct, waitForVm: false);
            var boot = await envRunner.RunAsync(repo, baseWs, rc, files, null, onEvent, onOutput, maxRepairs: 1, ct, sessionDraft: true, allowSharedSecrets: false);
            if (!boot.Ok)
            {
                foreach (var c in confirmed) Mark("unavailable", null, $"Không khởi động được app ở commit gốc: {boot.Diagnosis?.Summary ?? boot.Last.Message}", c.Index);
                return;
            }
            foreach (var (index, g, failure) in confirmed)
            {
                if (g.Mocks is { Count: > 0 } chosen && rc.Mocks.Count > 0)
                    await runner.WriteFilesAsync(baseWs, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks.Select(m => { var c = Json.Deserialize(Json.Serialize(m), new MockDef()); if (chosen.TryGetValue(m.Id, out var a)) c.Active = a; return c; })))], ct);
                var before = await Run(baseWs, g);
                var then = ScenarioExecutor.FailureOf(before);
                var (status, detail) = before.Status switch
                {
                    "passed" => ("passes", "Commit gốc chạy đạt: lỗi do PR này gây ra."),
                    "failed" when StepOf(then) == StepOf(failure) => ("fails_same", $"Commit gốc cũng lỗi ở cùng bước: lỗi có từ trước PR, không do PR gây ra. Commit gốc: {then}"),
                    "failed" => ("fails_other", $"Commit gốc cũng lỗi nhưng khác: {then}"),
                    _ => ("unavailable", $"Không chạy được test ở commit gốc: {then}"),
                };
                Mark(status, before.Status == "passed" ? null : then, detail, index);
                await Log(run.Id, "system", status == "passes" ? "warn" : "info", g.Name, detail, ct);
                if (g.Mocks is { Count: > 0 }) await runner.WriteFilesAsync(baseWs, [(RunboxBooter.MocksFile, Json.Serialize(rc.Mocks))], ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Run {Id}: baseline check failed", run.Id);
            foreach (var c in confirmed.Where(c => done[c.Index].Baseline is null)) Mark("unavailable", null, "Không chạy được đối chứng ở commit gốc.", c.Index);
        }
        finally
        {
            try { await runner.DestroyAsync(baseWs, CancellationToken.None); } catch (Exception ex) { log.LogWarning(ex, "Could not remove workspace {Ws}", baseWs); }
        }
    }

    /// <summary>The failing step's name (before the error text, which may quote page content that differs between commits).</summary>
    private static string StepOf(string failure) => failure.Split(": ", 2)[0];

    /// <summary>Ends a run that is not tried again (the agent said retrying cannot help, the person chose to stop, nobody chose in time).</summary>
    private async Task<JobOutcome> StopAsync(Run run, RunCheckpoint cp, bool privateRun, string error)
    {
        run.Status = "Error";
        run.Error = error; run.ResultsJson = Json.Serialize(cp.Done);
        run.EndedAt = clock.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        await Log(run.Id, "system", "error", "", $"Lượt chạy dừng: {error}", CancellationToken.None);
        foreach (var listener in privateRun ? [] : listeners) await listener.OnRunCompletedAsync(run, CancellationToken.None);
        return new JobOutcome.Fail(error);
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private async Task<JobOutcome> WaitForInputsAsync(Run run, JobContext ctx, RunCheckpoint cp, RunboxTrial trial)
    {
        cp.RequiredNames = trial.Fields.Select(f => f.Name).ToList();
        if (!await ctx.SaveCheckpointAsync(cp)) return new JobOutcome.Cancelled();
        run.Status = "WaitingInput";
        run.InputWaitSince ??= clock.UtcNow;
        run.InputsJson = Json.Serialize(trial.Missing());
        await db.SaveChangesAsync(ctx.CancellationToken);
        return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(20), "waiting_personal_inputs");
    }

    /// <summary>An environment event as a log line: its message for people, not the raw payload.</summary>
    internal static string EventText(object payload)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(payload, Json.Options) as System.Text.Json.Nodes.JsonObject;
        return node?["message"]?.ToString() is { Length: > 0 } message ? message : Json.Serialize(payload);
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

/// <summary>
/// A finding Runbox may open for: Runbox only shows a bug that running the app reproduced on screen (a failed run with a
/// screenshot), or a solution of such a bug. Everything else is explained without running the whole project.
/// </summary>
/// <param name="DemoRunId">The run whose test reproduced the finding on screen, and that test (<see cref="GeneratedScenario"/>): Runbox opens where it did.</param>
public sealed record FindingSeed(Guid Id, string Code, string Title, Guid PrId, Guid RepoId, bool UiReproduced, Guid? DemoRunId = null, Guid? DemoScenarioId = null);

public interface IFindingSource
{
    Task<FindingSeed?> GetAsync(Guid findingId, CancellationToken ct);
    /// <summary>Ids of the pull request's findings reproduced on screen.</summary>
    Task<List<Guid>> UiReproducedAsync(Guid prId, CancellationToken ct);
}

/// <summary>
/// The scoped demo frame of a Runbox session: the screen where the finding's test reproduced it (route, viewport, steps,
/// mock scenarios), the element to isolate (component view) and, for a solution, which side of the fix is running.
/// Navigation outside <see cref="Route"/> is blocked (route lock); without an element the whole locked screen is shown.
/// </summary>
public sealed record RunboxDemo(string Route, int[] Viewport, System.Text.Json.JsonElement? Steps, string? Focus, Dictionary<string, string>? Mocks,
    string Title, string? Scenario, string? Side = null)
{
    public static RunboxDemo From(FindingSeed finding, GeneratedScenario? test, RuntimeConfig rc, bool solution)
    {
        var cfg = Json.Deserialize(test?.ConfigJson, new Dictionary<string, System.Text.Json.JsonElement>());
        string? Text(string name) => cfg.TryGetValue(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        var route = Text("route") is { Length: > 0 } r && r.StartsWith('/') ? r : rc.DefaultRoute;
        var viewport = cfg.TryGetValue("viewport", out var vp) && vp.ValueKind == System.Text.Json.JsonValueKind.Array && vp.GetArrayLength() == 2
            ? vp.EnumerateArray().Select(x => x.GetInt32()).ToArray() : rc.Viewports.FirstOrDefault() ?? [1280, 800];
        System.Text.Json.JsonElement? steps = cfg.TryGetValue("steps", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.Array ? st.Clone() : null;
        // The part to isolate: what the test waited for, else the element its last check looked at.
        var selectors = steps?.EnumerateArray().Where(x => x.TryGetProperty("selector", out var sel) && sel.ValueKind == System.Text.Json.JsonValueKind.String).ToList() ?? [];
        var focus = Text("readySelector")
            ?? selectors.LastOrDefault(x => x.GetProperty("action").GetString()?.StartsWith("expect", StringComparison.Ordinal) == true).TryGetSelector()
            ?? selectors.LastOrDefault().TryGetSelector();
        return new RunboxDemo(route, viewport, steps, focus is { Length: > 0 and <= 240 } ? focus : null, test?.Mocks, $"{finding.Code} · {finding.Title}", test?.Name.Replace("[AI] ", ""), solution ? "after" : null);
    }
}

internal static class DemoJson
{
    public static string? TryGetSelector(this System.Text.Json.JsonElement e) =>
        e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty("selector", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String ? s.GetString() : null;
}
