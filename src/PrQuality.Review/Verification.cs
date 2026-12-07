using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Code;
using PrQuality.Runner;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Review;

/// <summary>A screenshot set of one screen a review touched (desktop or phone), with the run's evidence ids.</summary>
public sealed record ReviewScreen(string Name, string Status, List<Guid> EvidenceIds, VisualEvidence? Visual = null, List<StepResult>? Steps = null, string? ChecksStatus = null);

/// <summary>
/// Running the project to check findings: the repository's Runbox environment (install, start, mocks) must exist. When it
/// does not, its setup is started once (the AI sets it up, as for a first Runbox) so the next check can run.
/// </summary>
public sealed class FindingVerification(ProjectsDbContext projects, RunboxEnvironments envs, JobQueue jobs)
{
    public enum State { Ready, Pending, Unavailable }

    public async Task<(State State, RuntimeConfig Rc, string? Reason)> EnvironmentAsync(Repository repo, string sha, Guid? by, CancellationToken ct)
    {
        var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repo.Id && r.Enabled, ct);
        var rc = Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
        var env = await envs.GetAsync(repo, ct);
        if (env.Status == "setting_up" && env.SetupStartedAt > DateTimeOffset.UtcNow.AddMinutes(-30)) return (State.Pending, rc, "Đang thiết lập môi trường chạy thử của repository.");
        if (RunboxProfiles.IsConfigured(profile?.ConfigJson)) return (State.Ready, rc, null);
        // A failed setup only covers the commit that was tried. A later PR can fix the boot failure.
        var (job, _) = await jobs.EnqueueAsync(repo.OrgId, RunboxSetupHandler.JobKind,
            new RunboxSetupPayload { RepoId = repo.Id, RequestedBy = by, Sha = sha }, $"{RunboxSetupHandler.JobKind}:{repo.Id}:auto:{sha}", null, null, 3, ct);
        if (job.Status is JobStatus.Failed or JobStatus.Cancelled or JobStatus.Succeeded)
            return (State.Unavailable, rc, "Môi trường chạy thử ở commit này chưa thiết lập được; xem trang Môi trường Runbox của dự án.");
        return (State.Pending, rc, "Đang thiết lập môi trường chạy thử cho repository (cài đặt, lệnh chạy, mock).");
    }

    /// <summary>How the repository's app runs (start command, routes, mocks); empty when it has no environment yet.</summary>
    public async Task<RuntimeConfig> RuntimeAsync(Repository repo, CancellationToken ct)
    {
        var profile = await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repo.Id && r.Enabled, ct);
        return Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
    }

    /// <summary>Instructions for the tests that reproduce findings and the screenshots of the touched screens.</summary>
    public static string Prompt(IReadOnlyList<Finding> findings, bool pages) =>
        (findings.Count == 0 ? "" :
            "\nFindings to check by running the app on its mock data (write at most one test each, with code = the finding code, only for ones visible at runtime: " +
            "a screen, an API response or a program's output). The test checks the correct behaviour, so it fails while the problem is there:\n" +
            string.Join("\n", findings.Select(f => $"{f.Code} {f.FilePath}:{f.Line} {f.Title} — {f.Summary}"))) +
        (pages ? "\nAlso write up to 3 tests with code PAGE, kind playwright, opening the screens this code affects (route; viewport [1280,800] or [390,844]), " +
                 "to verify visible changes. State what each screenshot should demonstrate and give a loaded-content selector; use steps only when necessary to reach that state. Write none if the project has no screens." : "");

    /// <summary>Open functional findings eligible for generated runtime checks. Security findings stay in the static review.</summary>
    public static List<Finding> Reproducible(IEnumerable<Finding> findings) =>
        findings.Where(f => FindingStatus.IsActive(f.Status) && f.Origin == "ai" && f.FilePath is not null && f.Category is not ("duplication" or "security"))
            .OrderBy(f => f.Severity switch { "critical" => 0, "high" => 1, "medium" => 2, _ => 3 }).Take(8).ToList();
}

public sealed class VerifyFindingsPayload { public Guid ReviewRunId { get; set; } }

/// <summary>
/// After a repository scan: runs the project on its mock data to reproduce the findings and capture the main screens. Waits for
/// the repository's environment while the AI sets it up (at most Review:EnvironmentWaitMinutes).
/// </summary>
public sealed class VerifyFindingsHandler(ReviewDbContext db, ProjectsDbContext projects, FindingVerification verification, AgentRunner agents, RepoCode code,
    RunService runs, IConfiguration config, IClock clock, ILogger<VerifyFindingsHandler> log) : IJobHandler
{
    public const string JobKind = "review.verify_findings";
    public string Kind => JobKind;

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var ct = ctx.CancellationToken;
        var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == ctx.Payload<VerifyFindingsPayload>().ReviewRunId, ct);
        if (run is null) return new JobOutcome.Done(new { skipped = "run_missing" });
        using var subject = AgentSubject.Use($"review_run:{run.Id}");
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == run.RepoId, ct);
        var entry = await projects.Pulls.AsNoTracking().FirstAsync(p => p.Id == run.PrId, ct);
        var (state, rc, reason) = await verification.EnvironmentAsync(repo, run.HeadSha, null, ct);
        if (state == FindingVerification.State.Pending && clock.UtcNow - ctx.Job.CreatedAt < TimeSpan.FromMinutes(config.GetValue("Review:EnvironmentWaitMinutes", 20)))
        {
            run.VerificationDetail = reason; run.Verifying = true;
            await db.SaveChangesAsync(ct);
            return new JobOutcome.WaitUntil(clock.UtcNow.AddSeconds(30), "waiting_environment");
        }
        if (state != FindingVerification.State.Ready)
        {
            run.VerificationDetail = $"Chưa chạy thử được: {reason}"; run.Verifying = false;
            await db.SaveChangesAsync(ct);
            return new JobOutcome.Done(new { skipped = "environment" });
        }
        var findings = FindingVerification.Reproducible(await db.Findings.Where(f => f.ReviewRunId == run.Id).OrderBy(f => f.Code).ToListAsync(ct));
        var tools = await code.ToolsAsync(repo, run.HeadSha, null, ct);
        const int toolCalls = 6;
        var rules = new PlannerRules { Runtime = rc, TestCodes = findings.Select(f => f.Code).Append(GeneratedTests.Page).ToList() };
        var planned = await agents.RunStructuredAsync<PlannerAnswer>(repo.OrgId, repo.Id, AgentRole.VerificationPlanner,
            $"Write tests that run the project on the runner (no internet): start `{rc.StartCommand}`, routes {string.Join(", ", rc.Routes)}, " +
            $"mocks {Json.Serialize(rc.Mocks.Select(m => new { m.Id, m.Method, m.Path, scenarios = m.Scenarios.Select(x => x.Name) }))}, roles [{string.Join(", ", rc.BrowserRoles.Keys)}]. " +
            "There are no criteria: plan is []. A playwright test can produce a verified screenshot when the target data is visible. Read the code first to use real selectors, routes and commands." +
            PlannerRules.Format + FindingVerification.Prompt(findings, true) + RepoTools.Hint(toolCalls),
            $"Repository {repo.FullName} at {run.HeadSha[..7]} ({entry.HeadBranch}).",
            new PlannerContext([], []) { Generate = true, DefaultRoute = rc.DefaultRoute, Findings = findings.Select(f => (f.Code, f.Title, f.FilePath)).ToList(), Pages = true },
            [$"findings:{run.Id}"], ct, new AgentCallOptions(await code.SummaryAsync(repo, ct), RepoTools.Definitions, tools.RunAsync, toolCalls) { Enums = rules.Enums() }, a => rules.Check(a), salvage: rules.Salvage);
        var res = planned.Last;
        await code.RecordReadsAsync(res.RunId, tools.Reads, ct);
        var output = planned.Value.ToOutput();
        var generated = GeneratedTests.Clean(output.Generated, findings.Select(f => f.Code).Append(GeneratedTests.Page).ToHashSet(), rc, review: true);
        generated = generated.Select(g => findings.FirstOrDefault(f => f.Code == g.Code) is { } finding
            ? g with { VisualPurpose = $"{finding.Code} · {finding.Title}: {finding.Summary} · {g.VisualPurpose}".TrimEnd(' ', '·') }
            : g).ToList();
        run.AgentRunsJson = Json.Serialize(Json.Deserialize(run.AgentRunsJson, new List<Guid>()).Concat(planned.RunIds));
        if (generated.Count == 0)
        {
            run.VerificationDetail = "Không có phát hiện nào chạy thử được."; run.Verifying = false;
            await db.SaveChangesAsync(ct);
            return new JobOutcome.Done(new { generated = 0 });
        }
        var vr = await runs.CreateAsync(repo, entry, run.HeadSha, run.HeadSha[..7], [], "scan", run.Id, null, null, ct, generated: generated);
        run.VerificationRunId = vr.Id;
        run.VerificationDetail = $"Đang chạy thử {generated.Count} kịch bản trên dữ liệu mock"; run.Verifying = true;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Scan {Run}: {Count} checks queued", run.Id, generated.Count);
        return new JobOutcome.Done(new { generated = generated.Count, verificationRun = vr.Id });
    }
}

/// <summary>Which findings Runbox may show: a run of the app reproduced them and captured the screen (a failed test with a screenshot).</summary>
public sealed class ReviewFindingSource(ReviewDbContext db, ExecutionDbContext execution) : IFindingSource
{
    public async Task<FindingSeed?> GetAsync(Guid findingId, CancellationToken ct)
    {
        var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == findingId, ct);
        if (f is null) return null;
        var shown = await ShownAsync([f], ct);
        // The latest reproduction with a screenshot is where Runbox opens.
        var repro = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>()).LastOrDefault(e => e.Type == "run" && e.Status == "failed" && e.ArtifactIds.Count > 0 && e.RunId is not null);
        return new FindingSeed(f.Id, f.Code, f.Title, f.PrId, f.RepoId, shown.Contains(f.Id), repro?.RunId, repro?.ScenarioId);
    }

    public async Task<List<Guid>> UiReproducedAsync(Guid prId, CancellationToken ct) =>
        (await ShownAsync(await db.Findings.AsNoTracking().Where(x => x.PrId == prId).ToListAsync(ct), ct)).ToList();

    private async Task<HashSet<Guid>> ShownAsync(IReadOnlyList<Finding> findings, CancellationToken ct)
    {
        var evidence = findings.ToDictionary(f => f.Id, f => Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>())
            .Where(e => e.Type == "run" && e.Status == "failed").SelectMany(e => e.ArtifactIds ?? []).ToList());
        var ids = evidence.Values.SelectMany(x => x).Distinct().ToList();
        if (ids.Count == 0) return [];
        var images = (await execution.Artifacts.AsNoTracking().Where(a => ids.Contains(a.Id) && a.DeletedAt == null && a.ContentType.StartsWith("image/")).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
        return evidence.Where(e => e.Value.Any(images.Contains)).Select(e => e.Key).ToHashSet();
    }
}
