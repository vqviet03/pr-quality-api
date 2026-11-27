using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Text;

namespace PrQuality.Review;

public static class ReviewEndpoints
{
    private static object Ok(object? data) => new { data };
    private static readonly string[] SeverityOrder = ["critical", "high", "medium", "low", "info"];

    public static async Task<(PullRequest Pr, RepoAccess Access)> LoadPr(Guid prId, ProjectsDbContext projects, RepoAuthorizer auth, RepoAction action = RepoAction.Read)
    {
        var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prId) ?? throw AppException.NotFoundOrForbidden("pull request");
        var a = await auth.RequireAsync(pr.RepoId, action);
        return (pr, a);
    }

    private static async Task<ReviewRun?> LatestRun(ReviewDbContext db, Guid prId, Guid? runId = null) =>
        runId is { } id ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.PrId == prId)
            : await db.Runs.AsNoTracking().Where(r => r.PrId == prId).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync();

    /// <summary>Latest run whose results are shown (newest non-cancelled); stale flag tells the UI to label them.</summary>
    private static async Task<ReviewRun?> DisplayRun(ReviewDbContext db, Guid prId) =>
        await db.Runs.AsNoTracking().Where(r => r.PrId == prId && r.Status != "Cancelled" && (r.Status == "Completed" || r.Status == "Stale" || r.Status == "Verifying" || r.Status == "Publishing" || r.Status == "WaitingCi"))
            .OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync() ?? await LatestRun(db, prId);

    public static object FindingDto(Finding f, ReviewRun? run, PullRequest pr) => new
    {
        f.Id, f.Code, f.Title, f.Summary, f.Severity, f.Verification, f.Status, f.FilePath, f.Line, f.EndLine, f.CommitSha, f.Category, f.CreatedAt, f.RequirementId,
        f.GitCommentUrl, stale = run is not null && (run.Status == "Stale" || run.HeadSha != pr.HeadSha), reviewRunId = f.ReviewRunId,
    };

    public static void MapReview(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1");

        g.MapGet("/pulls", async (Guid? repoId, string? q, string? state, string? author, string? severity, string? review, string? sort, string? dir, int? page, int? pageSize,
            RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db) =>
        {
            var readable = (await auth.ReadableAsync()).ToDictionary(a => a.Repo.Id);
            var ids = readable.Keys.Where(k => repoId is null || k == repoId).ToList();
            var query = projects.Pulls.AsNoTracking().Where(p => ids.Contains(p.RepoId));
            if (!string.IsNullOrWhiteSpace(state) && state != "all") query = query.Where(p => p.State == state);
            if (!string.IsNullOrWhiteSpace(author)) query = query.Where(p => p.AuthorLogin == author);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().TrimStart('#');
                query = int.TryParse(term, out var num) ? query.Where(p => p.Number == num || EF.Functions.ILike(p.Title, $"%{term}%"))
                    : query.Where(p => EF.Functions.ILike(p.Title, $"%{term}%") || EF.Functions.ILike(p.AuthorLogin, $"%{term}%") || EF.Functions.ILike(p.HeadBranch, $"%{term}%"));
            }
            var pulls = await query.ToListAsync();
            var prIds = pulls.Select(p => p.Id).ToList();
            var runs = await db.Runs.AsNoTracking().Where(r => prIds.Contains(r.PrId)).ToListAsync();
            var latest = runs.GroupBy(r => r.PrId).ToDictionary(x => x.Key, x => x.OrderByDescending(r => r.CreatedAt).First());
            var shown = runs.Where(r => r.Status is "Completed" or "Stale" or "Verifying" or "Publishing").GroupBy(r => r.PrId).ToDictionary(x => x.Key, x => x.OrderByDescending(r => r.CreatedAt).First().Id);
            var shownIds = shown.Values.ToList();
            var counts = await db.Findings.AsNoTracking().Where(f => shownIds.Contains(f.ReviewRunId) && f.Status != "dismissed").GroupBy(f => new { f.ReviewRunId, f.Severity }).Select(x => new { x.Key.ReviewRunId, x.Key.Severity, n = x.Count() }).ToListAsync();
            var rows = pulls.Select(p =>
            {
                var lr = latest.GetValueOrDefault(p.Id);
                var sid = shown.GetValueOrDefault(p.Id);
                var sev = SeverityOrder.ToDictionary(s => s, s => counts.Where(c => c.ReviewRunId == sid && c.Severity == s).Sum(c => c.n));
                var a = readable[p.RepoId];
                return new
                {
                    p.Id, p.Number, p.Title, repo = a.Repo.FullName, repoId = p.RepoId, author = new { login = p.AuthorLogin, name = p.AuthorName }, p.CreatedAt, p.UpdatedAt,
                    p.HeadBranch, p.BaseBranch, p.HeadSha, p.State, p.Draft, p.HtmlUrl,
                    review = lr is null ? null : new { lr.Id, lr.Status, lr.HeadSha, stale = lr.HeadSha != p.HeadSha || lr.Status == "Stale", lr.CompletedAt },
                    findings = sev, findingsTotal = sev.Values.Sum(), access = a.State,
                };
            }).ToList();
            if (!string.IsNullOrWhiteSpace(severity)) rows = rows.Where(r => r.findings.GetValueOrDefault(severity) > 0).ToList();
            if (!string.IsNullOrWhiteSpace(review)) rows = rows.Where(r => review == "none" ? r.review is null : r.review?.Status == review).ToList();
            var desc = dir != "asc";
            rows = (sort switch
            {
                "created" => desc ? rows.OrderByDescending(r => r.CreatedAt) : rows.OrderBy(r => r.CreatedAt),
                "number" => desc ? rows.OrderByDescending(r => r.Number) : rows.OrderBy(r => r.Number),
                "findings" => desc ? rows.OrderByDescending(r => r.findings["critical"] * 1000 + r.findings["high"] * 100 + r.findingsTotal) : rows.OrderBy(r => r.findingsTotal),
                _ => desc ? rows.OrderByDescending(r => r.UpdatedAt) : rows.OrderBy(r => r.UpdatedAt),
            }).ToList();
            var size = Math.Clamp(pageSize ?? 20, 5, 100); var pg = Math.Max(1, page ?? 1);
            return Ok(new { total = rows.Count, page = pg, pageSize = size, items = rows.Skip((pg - 1) * size).Take(size), authors = pulls.Select(p => p.AuthorLogin).Distinct().Order() });
        });

        g.MapGet("/pulls/{id:guid}", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            var latest = await LatestRun(db, id);
            var shown = await DisplayRun(db, id);
            var findings = shown is null ? [] : await db.Findings.AsNoTracking().Where(f => f.ReviewRunId == shown.Id).OrderBy(f => f.Code).ToListAsync();
            var reqs = shown is null ? [] : await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == shown.Id && r.Kind == "requirement").ToListAsync();
            var top = findings.OrderBy(f => Array.IndexOf(SeverityOrder, f.Severity)).FirstOrDefault();
            return Ok(new
            {
                pr = new
                {
                    pr.Id, pr.Number, pr.Title, pr.Body, author = new { login = pr.AuthorLogin, name = pr.AuthorName }, pr.CreatedAt, pr.UpdatedAt, pr.HeadBranch, pr.BaseBranch,
                    pr.HeadSha, pr.BaseSha, pr.State, pr.Draft, pr.DescVersion, labels = Json.Deserialize(pr.LabelsJson, Array.Empty<string>()), pr.HtmlUrl,
                },
                repo = ProjectsEndpoints.RepoDto(a),
                access = new { state = a.State, actions = a.Actions() },
                latestRun = latest is null ? null : RunDto(latest, pr),
                shownRun = shown is null ? null : RunDto(shown, pr),
                criteria = reqs.GroupBy(r => r.Status).ToDictionary(x => x.Key, x => x.Count()),
                findings = SeverityOrder.ToDictionary(s => s, s => findings.Count(f => f.Severity == s)),
                topFinding = top is null ? null : FindingDto(top, shown, pr),
                links = new
                {
                    pull = pr.HtmlUrl, review = shown?.PublishedUrl, topFindingComment = top?.GitCommentUrl,
                    commit = GitLinks.Commit(a.Server, a.Ref, pr.HeadSha),
                },
            });
        });

        g.MapPost("/pulls/{id:guid}/review", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, WebhookProcessor processor, ICurrentUser user, IAuditSink audit) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            if (!a.Actions().Contains("trigger")) throw AppException.Forbidden("action_denied", "Cần quyền ghi Git và quyền kích hoạt review.");
            var files = (await auth.HostFor(a.Server).GetPullFilesAsync(a.Server, a.Ref, pr.Number, default)).Select(f => f.Path).ToArray();
            var outcome = await processor.EvaluateAndQueueAsync(a.Repo, pr, "manual", user.DisplayName, files, null, null, default);
            await audit.WriteAsync("review.triggered", "pull_request", id.ToString(), new { pr.Number, outcome }, pr.RepoId);
            var run = await projects.TriggerRuns.AsNoTracking().Where(t => t.PrId == id).OrderByDescending(t => t.CreatedAt).FirstAsync();
            return Ok(new { outcome, run.Reason, run.JobId });
        });

        g.MapGet("/pulls/{id:guid}/requirements", async (Guid id, Guid? runId, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db) =>
        {
            var (pr, _) = await LoadPr(id, projects, auth);
            var run = runId is null ? await DisplayRun(db, id) : await LatestRun(db, id, runId);
            if (run is null) return Ok(new { run = (object?)null, items = Array.Empty<object>() });
            var stale = run.HeadSha != pr.HeadSha || run.Status == "Stale";
            var reqs = await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == run.Id).OrderBy(r => r.Order).ToListAsync();
            return Ok(new
            {
                run = RunDto(run, pr), summary = run.Summary, testGuide = run.TestGuide, descriptionVersion = run.DescVersion,
                plan = Json.Deserialize(run.PlanJson, new List<PlanItem>()),
                items = reqs.Select(r => new
                {
                    r.Id, r.Code, r.Text, r.Kind, r.Source, status = stale && r.Kind == "requirement" ? CriterionStatus.Stale : r.Status, originalStatus = r.Status, r.Rationale, r.Reused,
                    evidence = Json.Deserialize(r.EvidenceJson, new List<EvidenceRef>()), sources = Json.Deserialize(r.SourcesJson, new List<SourceRef>()),
                }),
            });
        });

        g.MapGet("/pulls/{id:guid}/findings", async (Guid id, Guid? runId, string? severity, string? status, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db) =>
        {
            var (pr, _) = await LoadPr(id, projects, auth);
            var run = runId is null ? await DisplayRun(db, id) : await LatestRun(db, id, runId);
            if (run is null) return Ok(new { run = (object?)null, items = Array.Empty<object>() });
            var q = db.Findings.AsNoTracking().Where(f => f.ReviewRunId == run.Id);
            if (!string.IsNullOrEmpty(severity)) q = q.Where(f => f.Severity == severity);
            if (!string.IsNullOrEmpty(status)) q = q.Where(f => f.Status == status);
            var list = await q.ToListAsync();
            return Ok(new { run = RunDto(run, pr), items = list.OrderBy(f => Array.IndexOf(SeverityOrder, f.Severity)).ThenBy(f => f.Code).Select(f => FindingDto(f, run, pr)) });
        });

        g.MapGet("/findings/{id:guid}", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, ExecutionDbContext execution, ArtifactService artifacts, ICurrentUser user) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            var (pr, a) = await LoadPr(f.PrId, projects, auth);
            var run = await db.Runs.AsNoTracking().FirstAsync(r => r.Id == f.ReviewRunId);
            var req = f.RequirementId is null ? null : await db.Requirements.AsNoTracking().FirstOrDefaultAsync(r => r.Id == f.RequirementId);
            var evidence = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>());
            if (req is not null) evidence.AddRange(Json.Deserialize(req.EvidenceJson, new List<EvidenceRef>()).Where(e => evidence.All(x => x.RunId != e.RunId || x.ScenarioId != e.ScenarioId)));
            var artIds = evidence.SelectMany(e => e.ArtifactIds).ToList();
            var arts = await execution.Artifacts.AsNoTracking().Where(x => artIds.Contains(x.Id)).ToListAsync();
            var runIds = evidence.Where(e => e.RunId is not null).Select(e => e.RunId!.Value).Distinct().ToList();
            var runs = await execution.Runs.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToListAsync();
            var logs = await execution.Logs.AsNoTracking().Where(l => runIds.Contains(l.RunId)).OrderBy(l => l.Id).Take(500).ToListAsync();
            object? code = null;
            if (f.FilePath is not null)
            {
                var host = auth.HostFor(a.Server);
                var after = await host.GetFileAsync(a.Server, a.Ref, f.CommitSha, f.FilePath, default);
                var before = await host.GetFileAsync(a.Server, a.Ref, pr.BaseSha, f.FilePath, default);
                var diff = LineDiff.Diff(before, after);
                code = new
                {
                    path = f.FilePath, language = Lang(f.FilePath), line = f.Line, baseSha = pr.BaseSha, headSha = f.CommitSha, diff,
                    webUrl = GitLinks.File(a.Server, a.Ref, f.CommitSha, f.FilePath, f.Line, f.EndLine),
                };
            }
            return Ok(new
            {
                finding = FindingDto(f, run, pr), f.Condition, f.Impact, sources = Json.Deserialize(f.SourcesJson, new List<SourceRef>()),
                requirement = req is null ? null : new { req.Id, req.Code, req.Text, req.Status, req.Rationale },
                pr = new { pr.Id, pr.Number, pr.Title, pr.HeadSha, pr.HtmlUrl }, run = RunDto(run, pr), access = new { state = a.State, actions = a.Actions() },
                code, evidence,
                artifacts = arts.Select(x => ExecutionEndpoints.ArtifactDto(x, artifacts, user.UserId)),
                runs = runs.Select(r => ExecutionEndpoints.RunDto(r)),
                logs = logs.Select(l => new { l.Id, l.RunId, l.Source, l.Level, l.Scenario, l.Text, l.CreatedAt }),
            });
        });

        g.MapGet("/pulls/{id:guid}/evidence", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, ExecutionDbContext execution, ArtifactService artifacts, ICurrentUser user) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            var runs = await execution.Runs.AsNoTracking().Where(r => r.PrId == id).OrderByDescending(r => r.CreatedAt).Take(20).ToListAsync();
            var runIds = runs.Select(r => r.Id).ToList();
            var arts = await execution.Artifacts.AsNoTracking().Where(x => x.RunId != null && runIds.Contains(x.RunId.Value)).ToListAsync();
            var checks = await auth.HostFor(a.Server).GetCheckRunsAsync(a.Server, a.Ref, pr.HeadSha, default);
            var shown = await DisplayRun(db, id);
            var reqs = shown is null ? [] : await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == shown.Id && r.Kind == "requirement").OrderBy(r => r.Order).ToListAsync();
            return Ok(new
            {
                headSha = pr.HeadSha, ci = checks,
                criteria = reqs.Select(r => new { r.Code, r.Text, r.Status, evidence = Json.Deserialize(r.EvidenceJson, new List<EvidenceRef>()), missing = r.Status is "unverified" or "needs_clarification" ? r.Rationale : null }),
                runs = runs.Select(r => new { run = ExecutionEndpoints.RunDto(r), stale = r.HeadSha != pr.HeadSha, artifacts = arts.Where(x => x.RunId == r.Id).Select(x => ExecutionEndpoints.ArtifactDto(x, artifacts, user.UserId)) }),
            });
        });

        g.MapGet("/pulls/{id:guid}/history", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db) =>
        {
            var (pr, _) = await LoadPr(id, projects, auth);
            var runs = await db.Runs.AsNoTracking().Where(r => r.PrId == id).OrderByDescending(r => r.CreatedAt).ToListAsync();
            var revisions = await projects.Revisions.AsNoTracking().Where(r => r.PrId == id).OrderByDescending(r => r.CreatedAt).Select(r => new { r.Id, r.Kind, r.HeadSha, r.DescVersion, r.CreatedAt }).ToListAsync();
            var triggers = await projects.TriggerRuns.AsNoTracking().Where(t => t.PrId == id).OrderByDescending(t => t.CreatedAt).Take(50).ToListAsync();
            return Ok(new { runs = runs.Select(r => RunDto(r, pr)), revisions, triggers });
        });

        g.MapGet("/pulls/{id:guid}/diff", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            var files = await auth.HostFor(a.Server).GetPullFilesAsync(a.Server, a.Ref, pr.Number, default);
            return Ok(new { pr.HeadSha, pr.BaseSha, files = files.Select(f => new { f.Path, f.Status, f.Additions, f.Deletions, f.Patch, language = Lang(f.Path), webUrl = GitLinks.File(a.Server, a.Ref, pr.HeadSha, f.Path) }) });
        });

        g.MapPatch("/findings/{id:guid}", async (Guid id, FindingStatusRequest req, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, IAuditSink audit) =>
        {
            var f = await db.Findings.FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            await LoadPr(f.PrId, projects, auth, RepoAction.Operate);
            if (req.Status is not ("open" or "fixing" or "resolved" or "dismissed")) throw AppException.BadRequest("invalid_status", "Trạng thái không hợp lệ.");
            f.Status = req.Status;
            await db.SaveChangesAsync();
            await audit.WriteAsync("finding.status_changed", "finding", id.ToString(), new { req.Status, req.Reason }, f.RepoId);
            return Ok(new { ok = true });
        });

        g.MapGet("/findings/{id:guid}/agent", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            await LoadPr(f.PrId, projects, auth);
            return Ok(await db.Messages.AsNoTracking().Where(m => m.ScopeType == "finding" && m.ScopeId == id).OrderBy(m => m.CreatedAt)
                .Select(m => new { m.Id, m.Role, m.Text, m.Kind, sources = m.SourcesJson, m.CreatedAt }).ToListAsync());
        });

        g.MapPost("/findings/{id:guid}/agent", async (Guid id, AskRequest req, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, ExecutionDbContext execution, AgentRunner agents, ICurrentUser user, IClock clock) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            var (pr, a) = await LoadPr(f.PrId, projects, auth);
            var ev = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>());
            var runIds = ev.Where(e => e.RunId is not null).Select(e => e.RunId!.Value).ToList();
            var lines = await execution.Logs.AsNoTracking().Where(l => runIds.Contains(l.RunId) && (l.Level == "error" || l.Level == "warn")).OrderBy(l => l.Id).Take(20).Select(l => $"[{l.Source}/{l.Level}] {l.Text}").ToListAsync();
            var sources = Json.Deserialize(f.SourcesJson, new List<SourceRef>());
            db.Messages.Add(new AgentMessage { Id = Guid.NewGuid(), OrgId = a.Repo.OrgId, ScopeType = "finding", ScopeId = id, UserId = user.UserId, Role = "user", Text = req.Text, RepoId = a.Repo.Id, CreatedAt = clock.UtcNow });
            var res = await agents.RunAsync(a.Repo.OrgId, a.Repo.Id, AgentRole.Explainer,
                "Explain the finding using only the report, code and logs provided. Cite sources. Separate conclusions from hypotheses. Return JSON {answer, kind: conclusion|hypothesis|request_change, sources:[{path,line}], requestChange}.",
                $"Finding {f.Code}: {f.Title}\n{f.Summary}\nCondition: {f.Condition}\nImpact: {f.Impact}\nLogs:\n{string.Join("\n", lines)}\nQuestion: {req.Text}",
                new ExplainContext(req.Text, f.Title, f.Summary, f.Condition, f.Impact, f.Verification, sources, lines, []), sources.Select(s => $"{s.Path}:{s.Line}"), default);
            var output = AgentRunner.ParseJson<ExplainOutput?>(res.Text, null) ?? new ExplainOutput(res.Text, "hypothesis", [], false);
            var msg = new AgentMessage { Id = Guid.NewGuid(), OrgId = a.Repo.OrgId, ScopeType = "finding", ScopeId = id, UserId = user.UserId, Role = "agent", Text = output.Answer, Kind = output.Kind, SourcesJson = Json.Serialize(output.Sources), RepoId = a.Repo.Id, CreatedAt = clock.UtcNow };
            db.Messages.Add(msg);
            await db.SaveChangesAsync();
            return Ok(new { msg.Id, msg.Text, msg.Kind, sources = output.Sources, requestChange = output.RequestChange });
        });

        // HUB-04 Hỏi đáp dự án: answers only from data the user can read (findings + project maps of readable repos).
        g.MapPost("/ask", async (AskRequest req, RepoAuthorizer auth, ReviewDbContext db, ProjectsDbContext projects, AgentRunner agents, ICurrentUser user, IClock clock) =>
        {
            var readable = await auth.ReadableAsync();
            var scope = readable.Where(a => req.RepoId is null || a.Repo.Id == req.RepoId).ToList();
            if (scope.Count == 0) throw AppException.NotFoundOrForbidden("dự án");
            var ids = scope.Select(a => a.Repo.Id).ToList();
            var knowledge = new List<(string, string, List<SourceRef>)>();
            foreach (var m in await projects.Maps.AsNoTracking().Where(m => ids.Contains(m.RepoId) && m.Status == "Ready").OrderByDescending(m => m.CompletedAt).ToListAsync())
            {
                var content = Json.Deserialize<MapContent?>(m.ContentJson, null);
                foreach (var s in content?.Sections ?? [])
                    foreach (var i in s.Items)
                        knowledge.Add(($"{s.Title} · {i.Title}", i.Description + " " + string.Join(" → ", i.Steps.Select(x => x.Label)), i.Sources.Select(x => new SourceRef(x.Path, x.Line, x.EndLine, m.CommitSha)).ToList()));
            }
            foreach (var f in await db.Findings.AsNoTracking().Where(f => ids.Contains(f.RepoId)).OrderByDescending(f => f.CreatedAt).Take(100).ToListAsync())
                knowledge.Add(($"Phát hiện {f.Code} · {f.Title}", f.Summary, Json.Deserialize(f.SourcesJson, new List<SourceRef>())));
            var orgId = scope[0].Repo.OrgId;
            db.Messages.Add(new AgentMessage { Id = Guid.NewGuid(), OrgId = orgId, ScopeType = "ask", UserId = user.UserId, Role = "user", Text = req.Text, RepoId = req.RepoId, CreatedAt = clock.UtcNow });
            var res = await agents.RunAsync(orgId, req.RepoId, AgentRole.Explainer,
                "Answer questions about the user's projects using only the provided knowledge. Cite sources; mark inferences as hypothesis. Return JSON {answer, kind, sources:[{path,line,sha}], requestChange:false}.",
                $"Knowledge:\n{string.Join("\n", knowledge.Take(80).Select(k => $"- {k.Item1}: {k.Item2} [{string.Join(", ", k.Item3.Select(s => $"{s.Path}:{s.Line}"))}]"))}\nQuestion: {req.Text}",
                new ExplainContext(req.Text, null, null, null, null, null, [], [], knowledge), ids.Select(i => $"repo:{i}"), default);
            var output = AgentRunner.ParseJson<ExplainOutput?>(res.Text, null) ?? new ExplainOutput(res.Text, "hypothesis", [], false);
            db.Messages.Add(new AgentMessage { Id = Guid.NewGuid(), OrgId = orgId, ScopeType = "ask", UserId = user.UserId, Role = "agent", Text = output.Answer, Kind = output.Kind, SourcesJson = Json.Serialize(output.Sources), RepoId = req.RepoId, CreatedAt = clock.UtcNow });
            await db.SaveChangesAsync();
            var repoLinks = scope.ToDictionary(a => a.Repo.Id, a => GitLinks.Base(a.Server, a.Ref));
            return Ok(new { answer = output.Answer, kind = output.Kind, sources = output.Sources, repoWebUrl = req.RepoId is { } rid ? repoLinks[rid] : null });
        });

        g.MapGet("/ask/history", async (ReviewDbContext db, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            return Ok(await db.Messages.AsNoTracking().Where(m => m.ScopeType == "ask" && m.UserId == user.UserId && m.OrgId == user.OrgId).OrderByDescending(m => m.CreatedAt).Take(40)
                .Select(m => new { m.Id, m.Role, m.Text, m.Kind, sources = m.SourcesJson, m.CreatedAt, m.RepoId }).ToListAsync());
        });

        // HUB-02: search only within repositories the user can read now.
        g.MapGet("/search", async (string q, RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length < 2) return Ok(new { pulls = Array.Empty<object>(), findings = Array.Empty<object>(), projects = Array.Empty<object>() });
            var readable = await auth.ReadableAsync();
            var ids = readable.Select(a => a.Repo.Id).ToList();
            var term = $"%{q.Trim().TrimStart('#')}%";
            var pulls = await projects.Pulls.AsNoTracking().Where(p => ids.Contains(p.RepoId) && (EF.Functions.ILike(p.Title, term) || EF.Functions.ILike(p.AuthorLogin, term) || EF.Functions.ILike(p.Number.ToString(), term))).Take(20).ToListAsync();
            var findings = await db.Findings.AsNoTracking().Where(f => ids.Contains(f.RepoId) && (EF.Functions.ILike(f.Title, term) || EF.Functions.ILike(f.Summary, term) || EF.Functions.ILike(f.FilePath ?? "", term))).OrderByDescending(f => f.CreatedAt).Take(20).ToListAsync();
            return Ok(new
            {
                pulls = pulls.Select(p => new { p.Id, p.Number, p.Title, repo = readable.First(a => a.Repo.Id == p.RepoId).Repo.FullName, p.AuthorLogin, p.UpdatedAt }),
                findings = findings.Select(f => new { f.Id, f.Code, f.Title, f.Severity, f.PrId, f.FilePath, f.Line }),
                projects = readable.Where(a => a.Repo.FullName.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase)).Select(a => new { a.Repo.Id, a.Repo.FullName }),
            });
        });

        g.MapGet("/notifications", async (RepoAuthorizer auth, ReviewDbContext db, ICurrentUser user) =>
        {
            var ids = (await auth.ReadableAsync()).Select(a => a.Repo.Id).ToList();
            var items = await db.Notifications.AsNoTracking().Where(n => n.OrgId == user.OrgId && ids.Contains(n.RepoId)).OrderByDescending(n => n.CreatedAt).Take(50).ToListAsync();
            var nids = items.Select(i => i.Id).ToList();
            var read = await db.Reads.AsNoTracking().Where(r => r.UserId == user.UserId && nids.Contains(r.NotificationId)).Select(r => r.NotificationId).ToListAsync();
            return Ok(new { unread = items.Count(i => !read.Contains(i.Id)), items = items.Select(i => new { i.Id, i.Kind, i.Title, i.Link, i.Severity, i.CreatedAt, read = read.Contains(i.Id) }) });
        });

        g.MapPost("/notifications/read", async (MarkReadRequest req, ReviewDbContext db, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            foreach (var id in req.Ids.Distinct())
                if (!await db.Reads.AnyAsync(r => r.UserId == user.UserId && r.NotificationId == id)) db.Reads.Add(new NotificationRead { UserId = user.UserId, NotificationId = id });
            await db.SaveChangesAsync();
            return Ok(new { ok = true });
        });

        g.MapGet("/overview", async (RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db, ExecutionDbContext execution) =>
        {
            var readable = await auth.ReadableAsync();
            var ids = readable.Select(a => a.Repo.Id).ToList();
            var openPulls = await projects.Pulls.AsNoTracking().Where(p => ids.Contains(p.RepoId) && p.State == "open").ToListAsync();
            var runs = await db.Runs.AsNoTracking().Where(r => ids.Contains(r.RepoId)).OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync();
            var activeStatuses = new[] { "Queued", "Reading", "Reviewing", "WaitingCi", "Verifying", "Publishing", "WaitingQuota" };
            var latestCompleted = runs.Where(r => r.Status == "Completed").GroupBy(r => r.PrId).Select(x => x.First().Id).ToList();
            var high = await db.Findings.AsNoTracking().Where(f => latestCompleted.Contains(f.ReviewRunId) && (f.Severity == "critical" || f.Severity == "high") && f.Status == "open").CountAsync();
            var recentRuns = await execution.Runs.AsNoTracking().Where(r => ids.Contains(r.RepoId)).OrderByDescending(r => r.CreatedAt).Take(5).ToListAsync();
            return Ok(new
            {
                projects = readable.Count, openPulls = openPulls.Count, activeReviews = runs.Count(r => activeStatuses.Contains(r.Status)), openHighFindings = high,
                waitingQuota = runs.Count(r => r.Status == "WaitingQuota"),
                recentPulls = openPulls.OrderByDescending(p => p.UpdatedAt).Take(5).Select(p => new { p.Id, p.Number, p.Title, p.UpdatedAt, repo = readable.First(a => a.Repo.Id == p.RepoId).Repo.FullName }),
                recentRuns = recentRuns.Select(r => ExecutionEndpoints.RunDto(r)),
            });
        });

        // Two-way linking: resolve a Git URL (PR, inline comment) back to the Portal route.
        g.MapGet("/git-link", async (string url, RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db) =>
        {
            var readable = await auth.ReadableAsync();
            foreach (var a in readable)
            {
                var basePath = GitLinks.Base(a.Server, a.Ref);
                if (!url.StartsWith(basePath + "/pull/")) continue;
                var m = Regex.Match(url[(basePath.Length + 6)..], @"^(\d+)(?:.*#(?:discussion_r|issuecomment-)(\d+))?");
                if (!m.Success) continue;
                var number = int.Parse(m.Groups[1].Value);
                var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.RepoId == a.Repo.Id && p.Number == number);
                if (pr is null) break;
                if (m.Groups[2].Success)
                {
                    var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.PrId == pr.Id && x.GitCommentId == m.Groups[2].Value);
                    if (f is not null) return Ok(new { route = $"/quality/{pr.Id}/findings/{f.Id}" });
                }
                return Ok(new { route = $"/quality/{pr.Id}" });
            }
            throw AppException.NotFoundOrForbidden("liên kết");
        });
    }

    public static object RunDto(ReviewRun r, PullRequest pr) => new
    {
        r.Id, r.Status, r.StatusDetail, r.HeadSha, r.DescVersion, r.Trigger, r.Actor, r.CreatedAt, r.StartedAt, r.CompletedAt, r.Summary, r.PublishedUrl, r.PublishFellBack,
        r.VerificationRunId, r.ReusedFromRunId, stale = r.Status == "Stale" || r.HeadSha != pr.HeadSha, currentHeadSha = pr.HeadSha, currentDescVersion = pr.DescVersion,
        agentRuns = Json.Deserialize(r.AgentRunsJson, new List<Guid>()),
    };

    public static string Lang(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".ts" or ".tsx" => "typescript", ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript", ".cs" => "csharp", ".css" => "css", ".html" => "html",
        ".json" => "json", ".md" => "markdown", ".yml" or ".yaml" => "yaml", ".sql" => "sql", ".py" => "python", _ => "text",
    };
}

public sealed record FindingStatusRequest(string Status, string? Reason);
public sealed record AskRequest(string Text, Guid? RepoId);
public sealed record MarkReadRequest(Guid[] Ids);

public static class ReviewRegistration
{
    public static IServiceCollection AddReview(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<ReviewDbContext>(config, "Review");
        s.AddScoped<IReviewScheduler, ReviewScheduler>();
        s.AddScoped<IPrChangeListener, ReviewPrListener>();
        s.AddScoped<IRunCompletionListener, ReviewRunListener>();
        s.AddScoped<IJobHandler, ReviewHandler>();
        s.AddScoped<IFixtureResponder, PrReaderFixture>();
        s.AddScoped<IFixtureResponder, ReviewerFixture>();
        s.AddScoped<IFixtureResponder, PlannerFixture>();
        s.AddScoped<IFixtureResponder, ExplainerFixture>();
        return s;
    }
}
