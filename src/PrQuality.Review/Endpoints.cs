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

    /// <summary>
    /// What the next full scan of the default branch would read: source files in scope, those changed since they were last read
    /// (only these go to the model), and a rough token count for them (about 10 tokens a line).
    /// </summary>
    private static async Task<object> EstimateAsync(Projects.Repository repo, ProjectsDbContext projects, ReviewDbContext db, ScanOptions options, bool costs)
    {
        var paths = options.Paths ?? [];
        var files = (await projects.CodeFiles.AsNoTracking().Where(f => f.RepoId == repo.Id).ToListAsync())
            .Where(f => !Projects.Code.CodeFiles.IsTest(f.Path) && (paths.Length == 0 || paths.Any(x => f.Path == x || f.Path.StartsWith(x.TrimEnd('/') + "/")))).ToList();
        var scope = $"{options.Branch ?? repo.DefaultBranch}|{string.Join(",", options.Focus!.Order())}";
        var read = await db.ScanFiles.AsNoTracking().Where(x => x.RepoId == repo.Id).ToDictionaryAsync(x => x.Path, x => (x.ContentHash, x.ScopeKey));
        var changed = files.Where(f => !(read.TryGetValue(f.Path, out var r) && r.ScopeKey == scope && r.ContentHash == f.BlobSha && f.BlobSha.Length > 0)).ToList();
        return new { files = files.Count, changedFiles = changed.Count, approxTokens = costs ? changed.Sum(f => (long)Math.Max(f.Lines, 1) * 10) : (long?)null };
    }
    private static readonly string[] SeverityOrder = ["critical", "high", "medium", "low", "info"];

    /// <summary>Saves the question and an empty reply marked "answering", then queues the agent.answer job.</summary>
    private static async Task<AgentMessage> StartAnswer(ReviewDbContext db, JobQueue jobs, IClock clock, ICurrentUser user, Guid orgId, Guid? repoId, string scope, Guid? scopeId,
        string question, AgentAnswerPayload payload)
    {
        db.Messages.Add(new AgentMessage { Id = Guid.NewGuid(), OrgId = orgId, ScopeType = scope, ScopeId = scopeId, UserId = user.UserId, Role = "user", Text = question, RepoId = repoId, CreatedAt = clock.UtcNow });
        var reply = new AgentMessage { Id = Guid.NewGuid(), OrgId = orgId, ScopeType = scope, ScopeId = scopeId, UserId = user.UserId, Role = "agent", Status = "answering", RepoId = repoId, CreatedAt = clock.UtcNow.AddMilliseconds(1) };
        db.Messages.Add(reply);
        await db.SaveChangesAsync();
        payload.MessageId = reply.Id; payload.Question = question;
        await jobs.EnqueueAsync(orgId, AgentAnswerHandler.JobKind, payload, $"agent-answer:{reply.Id}", $"answer:{user.UserId}", maxAttempts: 1);
        return reply;
    }

    public static async Task<(PullRequest Pr, RepoAccess Access)> LoadPr(Guid prId, ProjectsDbContext projects, RepoAuthorizer auth, RepoAction action = RepoAction.Read)
    {
        var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prId) ?? throw AppException.NotFoundOrForbidden("pull request");
        var a = await auth.RequireAsync(pr.RepoId, action);
        return (pr, a);
    }

    private static object Annotation(Finding x) => new
    {
        findingId = x.Id, x.Code, x.Title, x.Severity, x.Category, x.Verification, line = x.Line ?? 1, endLine = Math.Max(x.EndLine ?? x.Line ?? 1, x.Line ?? 1),
        message = string.Join("\n", new[] { x.Summary, x.Condition is null ? null : $"Điều kiện: {x.Condition}", x.Impact is null ? null : $"Tác động: {x.Impact}" }.Where(t => !string.IsNullOrWhiteSpace(t))),
    };

    private static async Task<ReviewRun?> LatestRun(ReviewDbContext db, Guid prId, Guid? runId = null) =>
        runId is { } id ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.PrId == prId)
            : await db.Runs.AsNoTracking().Where(r => r.PrId == prId).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync();

    /// <summary>Latest run whose results are shown (newest non-cancelled); stale flag tells the UI to label them.</summary>
    private static async Task<ReviewRun?> DisplayRun(ReviewDbContext db, Guid prId) =>
        await db.Runs.AsNoTracking().Where(r => r.PrId == prId && r.Status != "Cancelled" && (r.Status == "Completed" || r.Status == "Stale" || r.Status == "Verifying" || r.Status == "Publishing" || r.Status == "WaitingCi"))
            .OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync() ?? await LatestRun(db, prId);

    private static async Task<List<(EvidenceRef Ref, Execution.Run Run, GeneratedScenario Test)>> TestCaseSources(Finding f, ExecutionDbContext execution)
    {
        var refs = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>()).Where(e => e.Type == "run" && e.RunId is not null && e.ScenarioId is not null).ToList();
        var ids = refs.Select(r => r.RunId!.Value).Distinct().ToList();
        var runs = await execution.Runs.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync();
        var list = new List<(EvidenceRef, Execution.Run, GeneratedScenario)>();
        foreach (var e in refs)
            if (runs.FirstOrDefault(r => r.Id == e.RunId) is { } run && Json.Deserialize(run.GeneratedJson, new List<GeneratedScenario>()).FirstOrDefault(g => g.Id == e.ScenarioId) is { } test)
                list.Add((e, run, test));
        return list;
    }

    private static async Task<List<object>> TestCases(Finding f, ExecutionDbContext execution, ArtifactService artifacts, Guid userId)
    {
        var items = new List<object>();
        foreach (var (e, run, test) in await TestCaseSources(f, execution))
        {
            // The evidence of this test: screenshots, the marked page, the video, step frames and logs, with links that expire.
            var res0 = Json.Deserialize(run.ResultsJson, new List<ScenarioResult>()).FirstOrDefault(r => r.ScenarioId == test.Id);
            var fileIds = (res0?.EvidenceIds ?? e.ArtifactIds).Concat(res0?.Steps.Where(s => s.Frame is not null).Select(s => s.Frame!.Value) ?? []).ToList();
            var files = await execution.Artifacts.AsNoTracking().Where(a => fileIds.Contains(a.Id)).ToListAsync();
            var evidenceFiles = files.Select(a => new { a.Id, a.Kind, a.Name, expired = a.ExpiresAt < DateTimeOffset.UtcNow, url = a.ExpiresAt < DateTimeOffset.UtcNow ? null : artifacts.SignedUrl(a, userId) }).ToList();
            var cfg = Json.Deserialize(test.ConfigJson, new Dictionary<string, System.Text.Json.JsonElement>());
            string? Str(string key) => cfg.TryGetValue(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var result = Json.Deserialize(run.ResultsJson, new List<ScenarioResult>()).FirstOrDefault(r => r.ScenarioId == test.Id);
            var failing = result?.Steps.FirstOrDefault(s => s.Status is "failed" or "error" or "unverified");
            items.Add(new
            {
                scenarioId = test.Id, runId = run.Id, run.VersionLabel, run.HeadSha, runStatus = run.Status, name = test.Name.Replace("[AI] ", ""), test.Kind, test.Code,
                reason = Str("reason"), expected = Str("expected") ?? Str("expectOutput"), route = Str("route") ?? Str("path"), command = test.Command,
                viewport = cfg.TryGetValue("viewport", out var vp) && vp.ValueKind == System.Text.Json.JsonValueKind.Array ? vp.EnumerateArray().Select(x => x.GetInt32()).ToArray() : null,
                mocks = test.Mocks,
                steps = cfg.TryGetValue("steps", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.Array ? st : (System.Text.Json.JsonElement?)null,
                status = result?.Status ?? run.Status, actual = failing is null ? (result?.Status == "passed" ? "Đạt như mong đợi." : null) : $"{failing.Name}: {failing.Error ?? failing.Status}",
                results = result?.Steps, evidenceIds = result?.EvidenceIds ?? e.ArtifactIds, visual = result?.Visual,
                reproduced = result?.Reproduced, baseline = result?.Baseline, repairs = result?.Repairs, files = evidenceFiles,
            });
        }
        return items;
    }

    public static object FindingDto(Finding f, ReviewRun? run, PullRequest pr) => new
    {
        f.Id, f.Code, f.Title, f.Summary, f.Severity, f.Verification, f.Status, f.FilePath, f.Line, f.EndLine, f.CommitSha, f.Category, f.CreatedAt, f.RequirementId,
        f.GitCommentUrl, f.ResolvedSha, f.ResolvedBy, f.IgnoreReason, statusNote = f.StatusNote, f.StatusAt, gitThread = f.GitInline ? f.GitThreadState ?? "open" : null,
        stale = run is not null && (run.IsStale(pr)), reviewRunId = f.ReviewRunId, f.Origin, f.Condition, f.Impact,
        security = f.SecurityJson is null ? null : Json.Deserialize<SecurityDetail?>(f.SecurityJson, null),
    };

    /// <summary>A status a person may set; ignoring needs a reason ("dismissed" from older clients means ignored).</summary>
    private static (string Status, string? Reason, string? Note) ValidateStatus(FindingStatusRequest req)
    {
        var status = req.Status == "dismissed" ? FindingStatus.Ignored : req.Status;
        if (!FindingStatus.All.Contains(status)) throw AppException.BadRequest("invalid_status", "Trạng thái không hợp lệ.");
        var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
        if (note is { Length: > 2000 }) throw AppException.BadRequest("invalid_note", "Ghi chú tối đa 2000 ký tự.");
        if (status != FindingStatus.Ignored) return (status, null, note);
        var reason = req.Reason ?? (req.Status == "dismissed" ? "not_a_bug" : null);
        if (reason is null || !FindingStatus.IgnoreReasons.Contains(reason))
            throw AppException.BadRequest("ignore_reason_required", "Chọn lý do bỏ qua: không phải lỗi, chấp nhận rủi ro, không sửa hoặc trùng.");
        return (status, reason, note);
    }

    public static void MapReview(this IEndpointRouteBuilder app)
    {
        app.MapDiagrams();
        var g = app.MapGroup("/v1");

        g.MapGet("/pulls", async (Guid? repoId, string? q, string? state, string? author, string? severity, string? review, string? sort, string? dir, int? page, int? pageSize, string? tracking,
            RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db) =>
        {
            var readable = (await auth.ReadableAsync()).ToDictionary(a => a.Repo.Id);
            var ids = readable.Keys.Where(k => repoId is null || k == repoId).ToList();
            // Repository scans live on the project's Scan tab, not in the pull request list.
            var query = projects.Pulls.AsNoTracking().Where(p => ids.Contains(p.RepoId) && p.Kind == "pull");
            // Tracking only decides automatic reviews; every pull request stays listed unless a tracking filter is chosen.
            query = tracking switch { "untracked" => query.Where(p => !p.Tracked), "tracked" => query.Where(p => p.Tracked), _ => query };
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
            var counts = await db.Findings.AsNoTracking().Where(f => shownIds.Contains(f.ReviewRunId) && FindingStatus.Active.Contains(f.Status)).GroupBy(f => new { f.ReviewRunId, f.Severity }).Select(x => new { x.Key.ReviewRunId, x.Key.Severity, n = x.Count() }).ToListAsync();
            var rows = pulls.Select(p =>
            {
                var lr = latest.GetValueOrDefault(p.Id);
                var sid = shown.GetValueOrDefault(p.Id);
                var sev = SeverityOrder.ToDictionary(s => s, s => counts.Where(c => c.ReviewRunId == sid && c.Severity == s).Sum(c => c.n));
                var a = readable[p.RepoId];
                return new
                {
                    p.Id, p.Number, p.Title, repo = a.Repo.FullName, repoId = p.RepoId, author = new { login = p.AuthorLogin, name = p.AuthorName }, p.CreatedAt, p.UpdatedAt,
                    p.HeadBranch, p.BaseBranch, p.HeadSha, p.State, p.Draft, p.HtmlUrl, p.Kind, p.Tracked,
                    review = lr is null ? null : new { lr.Id, lr.Status, lr.HeadSha, stale = lr.IsStale(p), lr.CompletedAt },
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
            var size = Math.Clamp(pageSize ?? 10, 5, 100); var pg = Math.Max(1, page ?? 1);
            return Ok(new { total = rows.Count, page = pg, pageSize = size, items = rows.Skip((pg - 1) * size).Take(size), authors = pulls.Select(p => p.AuthorLogin).Distinct().Order() });
        });

        g.MapGet("/pulls/{id:guid}", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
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
                    pr.HeadSha, pr.BaseSha, pr.State, pr.Draft, pr.DescVersion, labels = Json.Deserialize(pr.LabelsJson, Array.Empty<string>()), pr.HtmlUrl, pr.Kind, pr.Tracked,
                },
                repo = ProjectsEndpoints.RepoDto(a),
                access = new { state = a.State, actions = a.Actions() },
                latestRun = latest is null ? null : RunDto(latest, pr, full),
                shownRun = shown is null ? null : RunDto(shown, pr, full),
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

        // Manual re-run: a pull request is reviewed again (and tracked again); the repository scan entry scans the repository again.
        g.MapPost("/pulls/{id:guid}/review", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, WebhookProcessor processor, PrSyncService sync, JobQueue jobs, ICurrentUser user, IAuditSink audit) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            if (!a.Actions().Contains("trigger")) throw AppException.Forbidden("action_denied", "Cần quyền ghi Git và quyền kích hoạt review.");
            if (pr.Kind == "repo_scan")
            {
                if (!a.Actions().Contains("configure")) throw AppException.Forbidden("action_denied", "Chỉ người có quyền admin trên repository mới quét dự án.");
                await RepoScan.QueueAsync(jobs, a.Repo, user.DisplayName, default);
                await audit.WriteAsync("repo.scan_requested", "repository", a.Repo.Id.ToString(), new { }, pr.RepoId);
                return Ok(new { outcome = "queued", Reason = "repo_scan", JobId = (Guid?)null });
            }
            var host = auth.HostFor(a.Server);
            var live = await host.GetPullAsync(a.Server, a.Ref, pr.Number, default)
                ?? throw new AppException(404, "pull_not_found", "Không tìm thấy PR trên Git.");
            pr = (await sync.UpsertAsync(a.Repo, live, false, default)).Pr;
            if (!pr.Tracked) await projects.Pulls.Where(p => p.Id == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Tracked, true));
            var files = (await host.GetPullFilesAsync(a.Server, a.Ref, pr.Number, default)).Select(f => f.Path).ToArray();
            var outcome = await processor.EvaluateAndQueueAsync(a.Repo, pr, "manual", user.DisplayName, files, null, null, default);
            await audit.WriteAsync("review.triggered", "pull_request", id.ToString(), new { pr.Number, outcome }, pr.RepoId);
            var run = await projects.TriggerRuns.AsNoTracking().Where(t => t.PrId == id).OrderByDescending(t => t.CreatedAt).FirstAsync();
            return Ok(new { outcome, run.Reason, JobId = (Guid?)run.JobId });
        });

        // Remove a pull request from the tracked list (no automatic reviews; data kept) or add it back.
        g.MapDelete("/pulls/{id:guid}/tracking", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, IAuditSink audit) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            if (!a.Actions().Contains("trigger")) throw AppException.Forbidden("action_denied", "Cần quyền ghi Git và quyền kích hoạt review.");
            await projects.Pulls.Where(p => p.Id == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Tracked, false));
            await audit.WriteAsync("pull_request.untracked", "pull_request", id.ToString(), new { pr.Number }, pr.RepoId);
            return Ok(new { tracked = false });
        });
        g.MapPost("/pulls/{id:guid}/tracking", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, IAuditSink audit) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            if (!a.Actions().Contains("trigger")) throw AppException.Forbidden("action_denied", "Cần quyền ghi Git và quyền kích hoạt review.");
            await projects.Pulls.Where(p => p.Id == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.Tracked, true));
            await audit.WriteAsync("pull_request.tracked", "pull_request", id.ToString(), new { pr.Number }, pr.RepoId);
            return Ok(new { tracked = true });
        });

        // Scan the whole repository again (also done once when the project is added).
        // Full repository scan: last run, findings, next scheduled run and the schedule (repository admins change it).
        g.MapGet("/repos/{id:guid}/scan", async (Guid id, RepoAuthorizer auth, ProjectsDbContext projects, ReviewDbContext db, IClock clock, IConfiguration config, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
            var costs = await policy.HasAsync(PrQuality.Access.Permissions.CostsView);
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var scan = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.RepoId == id && p.Kind == "repo_scan");
            var runs = scan is null ? [] : await db.Runs.AsNoTracking().Where(r => r.PrId == scan.Id).OrderByDescending(r => r.CreatedAt).Take(10).ToListAsync();
            var shown = runs.FirstOrDefault(r => r.Status == "Completed");
            var counts = shown is null ? [] : await db.Findings.AsNoTracking().Where(f => f.ReviewRunId == shown.Id && FindingStatus.Active.Contains(f.Status)).GroupBy(f => f.Severity).Select(g => new { g.Key, n = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.n);
            return Ok(new
            {
                scanId = scan?.Id, canScan = a.Actions().Contains(RepoActions.Configure),
                settings = new { schedule = a.Repo.ScanSchedule, hour = a.Repo.ScanHour, weekday = a.Repo.ScanWeekday, timeZone = a.Repo.ScanTimeZone },
                options = ScanOptions.For(a.Repo, null).ForViewer(costs), defaultBranch = a.Repo.DefaultBranch, focusAreas = ScanOptions.FocusAreas, depths = ScanOptions.Depths,
                nextRunAt = RepoScan.NextRun(a.Repo, clock.UtcNow),
                runs = runs.Select(r => new { r.Id, r.Status, StatusDetail = PublicDetail(r, full, costs), systemError = r.Status == "Failed", errorCode = r.Status == "Failed" ? SystemErrors.Code(r.Id) : null, r.HeadSha, r.Actor, r.Summary, r.CreatedAt, r.CompletedAt, r.FilesTotal, r.FilesRead, r.FilesUnchanged, VerificationDetail = PublicVerification(r, full), r.VerificationRunId, r.Verifying,
                    security = r.SecurityJson is null ? null : Json.Deserialize<SecurityReport?>(r.SecurityJson, null) }),
                estimate = await EstimateAsync(a.Repo, projects, db, ScanOptions.For(a.Repo, null), costs),
                defaultMaxCostUsd = costs ? config.GetValue("RepoScan:MaxCostUsd", 1.0m) : (decimal?)null,
                securityChecklist = SecurityChecklist.All.Select(c => new { c.Id, c.Name, c.Cwe }),
                findings = SeverityOrder.ToDictionary(x => x, x => counts.GetValueOrDefault(x)),
            });
        });

        g.MapPut("/repos/{id:guid}/scan-settings", async (Guid id, ScanSettingsRequest req, RepoAuthorizer auth, ProjectsDbContext projects, JobQueue jobs, IClock clock, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.Configure);
            if (!RepoScan.Schedules.Contains(req.Schedule)) throw AppException.BadRequest("invalid_schedule", "Lịch quét không hợp lệ.");
            if (req.Hour is < 0 or > 23 || req.Weekday is < 0 or > 6) throw AppException.BadRequest("invalid_time", "Giờ hoặc thứ không hợp lệ.");
            var zone = string.IsNullOrWhiteSpace(req.TimeZone) ? "Asia/Ho_Chi_Minh" : req.TimeZone.Trim();
            if (RepoScan.Zone(zone) == TimeZoneInfo.Utc && zone is not ("UTC" or "Etc/UTC")) throw AppException.BadRequest("invalid_time_zone", "Múi giờ không hợp lệ.");
            var repo = await projects.Repos.FirstAsync(r => r.Id == id);
            var before = new { repo.ScanSchedule, repo.ScanHour, repo.ScanWeekday, repo.ScanTimeZone };
            repo.ScanSchedule = req.Schedule; repo.ScanHour = req.Hour; repo.ScanWeekday = req.Weekday; repo.ScanTimeZone = zone;
            await projects.SaveChangesAsync();
            await RepoScan.ScheduleNextAsync(jobs, repo, clock.UtcNow, default);
            await audit.WriteAsync("repo.scan_schedule_changed", "repository", id.ToString(), new { before, after = req }, id);
            return Ok(new { nextRunAt = RepoScan.NextRun(repo, clock.UtcNow) });
        });

        g.MapPost("/repos/{id:guid}/scan", async (Guid id, ScanRequest? req, RepoAuthorizer auth, ProjectsDbContext projects, JobQueue jobs, ICurrentUser user, IAuditSink audit, PrQuality.Access.AccessPolicy policy) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            if (!a.Actions().Contains("configure")) throw AppException.Forbidden("action_denied", "Chỉ người có quyền admin trên repository mới quét dự án.");
            var costs = await policy.HasAsync(PrQuality.Access.Permissions.CostsView);
            var options = ScanOptions.For(a.Repo, req?.Options);
            // Only managers who see costs set the cost limit; anyone else scans with the one already saved (or the default).
            if (!costs) options = options with { MaxCostUsd = ScanOptions.For(a.Repo, null).MaxCostUsd };
            if (options.Branch is { } b && await auth.HostFor(a.Server).GetBranchHeadAsync(a.Server, a.Ref, b, default) is null)
                throw AppException.BadRequest("branch_not_found", $"Không có nhánh {b} trên Git.");
            if (req?.SaveAsDefault == true)
                await projects.Repos.Where(r => r.Id == id).ExecuteUpdateAsync(u => u.SetProperty(r => r.ScanOptionsJson, Json.Serialize(options)));
            await RepoScan.QueueAsync(jobs, a.Repo, user.DisplayName, default, options);
            await audit.WriteAsync("repo.scan_requested", "repository", id.ToString(), new { options }, id);
            return Results.Json(new { data = new { queued = true, options = options.ForViewer(costs) } }, statusCode: StatusCodes.Status202Accepted);
        });

        g.MapGet("/pulls/{id:guid}/requirements", async (Guid id, Guid? runId, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
            var (pr, _) = await LoadPr(id, projects, auth);
            var run = runId is null ? await DisplayRun(db, id) : await LatestRun(db, id, runId);
            if (run is null) return Ok(new { run = (object?)null, items = Array.Empty<object>() });
            var stale = run.IsStale(pr);
            var reqs = await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == run.Id).OrderBy(r => r.Order).ToListAsync();
            return Ok(new
            {
                run = RunDto(run, pr, full), summary = run.Summary, testGuide = run.TestGuide, descriptionVersion = run.DescVersion,
                plan = Json.Deserialize(run.PlanJson, new List<PlanItem>()),
                items = reqs.Select(r => new
                {
                    r.Id, r.Code, r.Text, r.Kind, r.Source, status = stale && r.Kind == "requirement" ? CriterionStatus.Stale : r.Status, originalStatus = r.Status, r.Rationale, r.Reused,
                    evidence = Json.Deserialize(r.EvidenceJson, new List<EvidenceRef>()), sources = Json.Deserialize(r.SourcesJson, new List<SourceRef>()),
                }),
            });
        });

        g.MapGet("/pulls/{id:guid}/findings", async (Guid id, Guid? runId, string? severity, string? status, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
            var (pr, _) = await LoadPr(id, projects, auth);
            var run = runId is null ? await DisplayRun(db, id) : await LatestRun(db, id, runId);
            if (run is null) return Ok(new { run = (object?)null, items = Array.Empty<object>() });
            var q = db.Findings.AsNoTracking().Where(f => f.ReviewRunId == run.Id);
            if (!string.IsNullOrEmpty(severity)) q = q.Where(f => f.Severity == severity);
            var all = await q.ToListAsync();
            // status: unresolved (every active status), all, or one status. Counts are per status of the same list.
            var list = status switch
            {
                null or "" or "all" => all,
                "unresolved" => all.Where(f => FindingStatus.IsActive(f.Status)).ToList(),
                "dismissed" => all.Where(f => f.Status == FindingStatus.Ignored).ToList(),
                _ => all.Where(f => f.Status == status).ToList(),
            };
            var counts = FindingStatus.All.ToDictionary(s => s, s => all.Count(f => f.Status == s));
            return Ok(new
            {
                run = RunDto(run, pr, full), items = list.OrderBy(f => Array.IndexOf(SeverityOrder, f.Severity)).ThenBy(f => f.Code).Select(f => FindingDto(f, run, pr)),
                counts = new { unresolved = all.Count(f => FindingStatus.IsActive(f.Status)), all = all.Count, byStatus = counts },
            });
        });

        // The tests that reproduce a finding, as test cases a person can read and run again: why the test exists, its steps, what
        // should happen, what happened, how sure the result is (repeated, compared with the base commit, repaired) and the evidence.
        g.MapGet("/findings/{id:guid}/testcases", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, ExecutionDbContext execution, ArtifactService artifacts, ICurrentUser user) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            await LoadPr(f.PrId, projects, auth);
            return Ok(new { items = await TestCases(f, execution, artifacts, user.UserId) });
        });

        g.MapPost("/findings/{id:guid}/testcases/{scenarioId:guid}/rerun", async (Guid id, Guid scenarioId, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth,
            ExecutionDbContext execution, RunService runs, ICurrentUser user, IAuditSink audit) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            var (pr, a) = await LoadPr(f.PrId, projects, auth);
            await auth.RequireAsync(a.Repo.Id, RepoAction.Trigger);
            var test = (await TestCaseSources(f, execution)).Select(x => x.Test).FirstOrDefault(t => t.Id == scenarioId)
                ?? throw AppException.NotFoundOrForbidden("test case");
            // The same test on the pull request's current commit (a new id, so its result is its own).
            var again = test with { Id = Guid.NewGuid() };
            var run = await runs.CreateAsync(a.Repo, pr, pr.HeadSha, pr.HeadSha[..7], [], "testcase", null, null, null, default, generated: [again]);
            await audit.WriteAsync("finding.testcase_rerun", "finding", id.ToString(), new { scenarioId, runId = run.Id }, a.Repo.Id);
            var ev = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>());
            var tracked = await db.Findings.FirstAsync(x => x.Id == id);
            ev.Add(new EvidenceRef("run", run.Id, again.Id, $"Chạy lại test case: {test.Name.Replace("[AI] ", "")}", "Queued", [], run.VersionLabel));
            tracked.EvidenceJson = Json.Serialize(ev);
            await db.SaveChangesAsync();
            return Results.Json(new { data = new { runId = run.Id, scenarioId = again.Id } }, statusCode: StatusCodes.Status202Accepted);
        });

        g.MapGet("/findings/{id:guid}", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, ExecutionDbContext execution, ArtifactService artifacts, ICurrentUser user, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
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
                pr = new { pr.Id, pr.Number, pr.Title, pr.HeadSha, pr.HtmlUrl }, run = RunDto(run, pr, full), access = new { state = a.State, actions = a.Actions() },
                code, evidence,
                artifacts = arts.Select(x => ExecutionEndpoints.ArtifactDto(x, artifacts, user.UserId)),
                runs = runs.Select(r => ExecutionEndpoints.RunDto(r)),
                logs = logs.Select(l => new { l.Id, l.RunId, l.Source, l.Level, l.Scenario, l.Text, l.CreatedAt }),
            });
        });

        g.MapGet("/pulls/{id:guid}/evidence", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, ExecutionDbContext execution, ArtifactService artifacts, ICurrentUser user) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            var runs = await execution.Runs.AsNoTracking().Where(r => r.PrId == id && r.PrivateOwnerId == null).OrderByDescending(r => r.CreatedAt).Take(20).ToListAsync();
            var runIds = runs.Select(r => r.Id).ToList();
            var arts = await execution.Artifacts.AsNoTracking().Where(x => x.RunId != null && runIds.Contains(x.RunId.Value)).ToListAsync();
            var checks = await auth.HostFor(a.Server).GetCheckRunsAsync(a.Server, a.Ref, pr.HeadSha, default);
            var shown = await DisplayRun(db, id);
            var reqs = shown is null ? [] : await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == shown.Id && r.Kind == "requirement").OrderBy(r => r.Order).ToListAsync();
            var screens = shown is null ? [] : Json.Deserialize(shown.ScreensJson, new List<ReviewScreen>());
            // Retries are separate executions. Attribute their verified screenshots to the displayed review and commit.
            var screenshots = arts.Where(x => x.Kind == "screenshot" && x.DeletedAt == null).Select(x => x.Id).ToHashSet();
            if (shown is not null && shown.HeadSha == pr.HeadSha)
            {
                var retryScreens = runs.Where(r => r.ReviewRunId == shown.Id && r.HeadSha == shown.HeadSha && r.SolutionId == null && r.Id != shown.VerificationRunId)
                    .SelectMany(r => Json.Deserialize(r.ResultsJson, new List<ScenarioResult>()))
                    .Where(r => r.Visual?.Candidate is not null && r.EvidenceIds.Any(screenshots.Contains))
                    .DistinctBy(r => r.ScenarioId);
                foreach (var result in retryScreens)
                {
                    var name = result.Name.Replace("[AI] ", "");
                    screens.RemoveAll(sc => sc.Name == name && sc.Visual?.Viewport.SequenceEqual(result.Visual!.Viewport) == true);
                    screens.Add(new ReviewScreen(name, result.Status, result.EvidenceIds, result.Visual, result.Steps, result.ChecksStatus));
                }
            }
            return Ok(new
            {
                headSha = pr.HeadSha, ci = checks,
                screens = screens.Select(sc => new { sc.Name, sc.Status, sc.Visual, sc.Steps, sc.ChecksStatus, images = arts.Where(x => sc.EvidenceIds.Contains(x.Id) && screenshots.Contains(x.Id)).Select(x => ExecutionEndpoints.ArtifactDto(x, artifacts, user.UserId)) }),
                criteria = reqs.Select(r => new { r.Code, r.Text, r.Status, evidence = Json.Deserialize(r.EvidenceJson, new List<EvidenceRef>()), missing = r.Status is "unverified" or "needs_clarification" ? r.Rationale : null }),
                runs = runs.Select(r => new { run = ExecutionEndpoints.RunDto(r), stale = r.HeadSha != pr.HeadSha, artifacts = arts.Where(x => x.RunId == r.Id).Select(x => ExecutionEndpoints.ArtifactDto(x, artifacts, user.UserId)) }),
            });
        });

        g.MapGet("/pulls/{id:guid}/history", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db, PrQuality.Access.AccessPolicy policy) =>
        {
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
            var (pr, _) = await LoadPr(id, projects, auth);
            var runs = await db.Runs.AsNoTracking().Where(r => r.PrId == id).OrderByDescending(r => r.CreatedAt).ToListAsync();
            var revisions = await projects.Revisions.AsNoTracking().Where(r => r.PrId == id).OrderByDescending(r => r.CreatedAt).Select(r => new { r.Id, r.Kind, r.HeadSha, r.DescVersion, r.CreatedAt }).ToListAsync();
            var triggers = await projects.TriggerRuns.AsNoTracking().Where(t => t.PrId == id).OrderByDescending(t => t.CreatedAt).Take(50).ToListAsync();
            return Ok(new { runs = runs.Select(r => RunDto(r, pr, full)), revisions, triggers });
        });

        // The diff with the code blocks the AI flagged: each annotation spans lines of the new file and explains the problem.
        g.MapGet("/pulls/{id:guid}/diff", async (Guid id, ProjectsDbContext projects, RepoAuthorizer auth, ReviewDbContext db) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth);
            // The repository scan has no diff: every flagged block is listed apart.
            var files = pr.Kind == "repo_scan" ? [] : await auth.HostFor(a.Server).GetPullFilesAsync(a.Server, a.Ref, pr.Number, default);
            var run = await DisplayRun(db, id);
            var findings = run is null ? [] : await db.Findings.AsNoTracking().Where(f => f.ReviewRunId == run.Id && f.FilePath != null).ToListAsync();
            return Ok(new
            {
                pr.HeadSha, pr.BaseSha, annotatedSha = run?.HeadSha,
                files = files.Select(f => new
                {
                    f.Path, f.Status, f.Additions, f.Deletions, f.Patch, language = Lang(f.Path), webUrl = GitLinks.File(a.Server, a.Ref, pr.HeadSha, f.Path),
                    annotations = findings.Where(x => x.FilePath == f.Path).OrderBy(x => x.Line).Select(Annotation),
                }),
                // Findings on files outside the diff (callers, duplicates) are listed apart.
                elsewhere = findings.Where(x => files.All(f => f.Path != x.FilePath)).Select(x => new { path = x.FilePath, annotation = Annotation(x) }),
            });
        });

        g.MapPatch("/findings/{id:guid}", async (Guid id, FindingStatusRequest req, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, IAuditSink audit, ReviewThreadSync threads, ICurrentUser user, IClock clock) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            var (pr, a) = await LoadPr(f.PrId, projects, auth, RepoAction.Findings);
            var (status, reason, note) = ValidateStatus(req);
            // The finding is the same on every review of the pull request; its Git thread follows (resolved or reopened).
            var copies = await threads.SetStatusAsync(f.PrId, f.Code, status, "user", null, default, reason, note, user.UserId, user.DisplayName, clock.UtcNow);
            await threads.SyncAsync(a.Server, auth.HostFor(a.Server), a.Ref, pr.Number, copies, default);
            await audit.WriteAsync("finding.status_changed", "finding", id.ToString(), new { status, reason, note }, f.RepoId);
            return Ok(new { ok = true, status });
        });

        // Several findings of one pull request (or scan) at once: ignore, acknowledge, reopen…
        g.MapPost("/pulls/{id:guid}/findings/status", async (Guid id, FindingBulkStatusRequest req, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, IAuditSink audit, ReviewThreadSync threads, ICurrentUser user, IClock clock) =>
        {
            var (pr, a) = await LoadPr(id, projects, auth, RepoAction.Findings);
            if (req.Codes is not { Count: > 0 and <= 200 }) throw AppException.BadRequest("invalid_codes", "Chọn từ 1 đến 200 phát hiện.");
            var (status, reason, note) = ValidateStatus(new FindingStatusRequest(req.Status, req.Reason, req.Note));
            var known = await db.Findings.AsNoTracking().Where(f => f.PrId == id && req.Codes.Contains(f.Code)).Select(f => f.Code).Distinct().ToListAsync();
            var changed = new List<Finding>();
            foreach (var code in known) changed.AddRange(await threads.SetStatusAsync(id, code, status, "user", null, default, reason, note, user.UserId, user.DisplayName, clock.UtcNow));
            await threads.SyncAsync(a.Server, auth.HostFor(a.Server), a.Ref, pr.Number, changed, default);
            await audit.WriteAsync("finding.status_changed", "pull", id.ToString(), new { status, reason, note, codes = known }, a.Repo.Id);
            return Ok(new { ok = true, status, codes = known });
        });

        g.MapGet("/findings/{id:guid}/history", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            await LoadPr(f.PrId, projects, auth);
            return Ok(await db.StatusChanges.AsNoTracking().Where(c => c.PrId == f.PrId && c.Code == f.Code).OrderByDescending(c => c.At)
                .Select(c => new { c.From, c.To, c.Reason, c.Note, c.ByKind, c.ByName, c.At }).ToListAsync());
        });

        g.MapGet("/findings/{id:guid}/agent", async (Guid id, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth) =>
        {
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            await LoadPr(f.PrId, projects, auth);
            return Ok((await db.Messages.AsNoTracking().Where(m => m.ScopeType == "finding" && m.ScopeId == id).OrderBy(m => m.CreatedAt).ToListAsync())
                .Select(m => new { m.Id, m.Role, Text = m.Role == "agent" ? AiText.Readable(m.Text) : m.Text, m.Kind, m.Status, m.RequestChange, sources = m.SourcesJson, m.CreatedAt }));
        });

        // Returns at once; the reply streams to the asker and is saved by the agent.answer job.
        g.MapPost("/findings/{id:guid}/agent", async (Guid id, AskRequest req, ReviewDbContext db, ProjectsDbContext projects, RepoAuthorizer auth, JobQueue jobs, ICurrentUser user, IClock clock) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text) || req.Text.Length > 4000) throw AppException.BadRequest("invalid_message", "Câu hỏi trống hoặc quá dài.");
            var f = await db.Findings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phát hiện");
            var (_, a) = await LoadPr(f.PrId, projects, auth, RepoAction.AiChat);
            var reply = await StartAnswer(db, jobs, clock, user, a.Repo.OrgId, a.Repo.Id, "finding", id, req.Text, new AgentAnswerPayload { FindingId = id });
            return Results.Json(new { data = new { messageId = reply.Id, status = reply.Status } }, statusCode: StatusCodes.Status202Accepted);
        });

        // HUB-04 Hỏi đáp dự án: answers only from data the user can read (findings + project maps of readable repos).
        g.MapPost("/ask", async (AskRequest req, RepoAuthorizer auth, ReviewDbContext db, JobQueue jobs, ICurrentUser user, IClock clock) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text) || req.Text.Length > 4000) throw AppException.BadRequest("invalid_message", "Câu hỏi trống hoặc quá dài.");
            var readable = await auth.ReadableAsync();
            // Only repositories where the asker may ask the AI.
            var scope = readable.Where(a => (req.RepoId is null || a.Repo.Id == req.RepoId) && a.Actions().Contains(RepoActions.AiChat)).ToList();
            if (scope.Count == 0) throw AppException.NotFoundOrForbidden("dự án");
            var reply = await StartAnswer(db, jobs, clock, user, scope[0].Repo.OrgId, req.RepoId, "ask", null, req.Text,
                new AgentAnswerPayload { RepoIds = scope.Select(a => a.Repo.Id).ToList() });
            return Results.Json(new { data = new { messageId = reply.Id, status = reply.Status } }, statusCode: StatusCodes.Status202Accepted);
        });

        g.MapGet("/ask/history", async (ReviewDbContext db, ICurrentUser user, RepoAuthorizer auth) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var items = await db.Messages.AsNoTracking().Where(m => m.ScopeType == "ask" && m.UserId == user.UserId && m.OrgId == user.OrgId).OrderByDescending(m => m.CreatedAt).Take(40).ToListAsync();
            var links = items.Any(m => m.RepoId is not null) ? (await auth.ReadableAsync()).ToDictionary(a => a.Repo.Id, a => GitLinks.Base(a.Server, a.Ref)) : [];
            return Ok(items.Select(m => new { m.Id, m.Role, Text = m.Role == "agent" ? AiText.Readable(m.Text) : m.Text, m.Kind, m.Status, sources = m.SourcesJson, m.CreatedAt, m.RepoId,
                repoWebUrl = m.RepoId is { } rid && links.TryGetValue(rid, out var url) ? url : null }));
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
            var high = await db.Findings.AsNoTracking().Where(f => latestCompleted.Contains(f.ReviewRunId) && (f.Severity == "critical" || f.Severity == "high") && FindingStatus.Active.Contains(f.Status)).CountAsync();
            var recentRuns = await execution.Runs.AsNoTracking().Where(r => ids.Contains(r.RepoId) && r.PrivateOwnerId == null).OrderByDescending(r => r.CreatedAt).Take(5).ToListAsync();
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

    /// <summary>A review that stopped on an error is the system's fault, never the repository's: users see a code, managers the detail.</summary>
    public static string? PublicDetail(ReviewRun r, bool full, bool costs = false)
    {
        var detail = full || r.StatusDetail is null ? r.StatusDetail
            : r.Status == "Failed" ? null
            : r.StatusDetail.StartsWith("AI tạm lỗi", StringComparison.Ordinal) ? "Hệ thống AI tạm lỗi, đang tự thử lại." : r.StatusDetail;
        return costs || detail is null ? detail : WithoutCosts(detail);
    }

    /// <summary>Takes the amounts out of a message for people who do not see costs: the limit was reached, not how much.</summary>
    public static string WithoutCosts(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"giới hạn chi phí [\d.,]+ USD của lần quét \(đã dùng [\d.,]+ USD\)", "giới hạn cho phép của lần quét (liên hệ quản lý nếu cần đọc thêm)");

    /// <summary>A verification the runner could not finish is a system problem: others than managers see that and the run's code, not the runner's error.</summary>
    public static string? PublicVerification(ReviewRun r, bool full) =>
        full || r.VerificationDetail is null || !r.VerificationDetail.StartsWith("Kiểm thử chưa hoàn tất", StringComparison.Ordinal) ? r.VerificationDetail
        : $"Kiểm thử chưa hoàn tất do lỗi hệ thống · mã {SystemErrors.Code(r.VerificationRunId ?? r.Id)}";

    public static object RunDto(ReviewRun r, PullRequest pr, bool full = false) => new
    {
        r.Id, r.Status, StatusDetail = PublicDetail(r, full, full), systemError = r.Status == "Failed", errorCode = r.Status == "Failed" ? SystemErrors.Code(r.Id) : null, r.HeadSha, r.DescVersion, r.Trigger, r.Actor, r.CreatedAt, r.StartedAt, r.CompletedAt, r.Summary, r.PublishedUrl, r.PublishFellBack,
        r.VerificationRunId, VerificationDetail = PublicVerification(r, full), r.ReusedFromRunId, r.DiffFilesTotal, r.DiffFilesLoaded, stale = r.IsStale(pr), currentHeadSha = pr.HeadSha, currentDescVersion = pr.DescVersion,
        agentRuns = Json.Deserialize(r.AgentRunsJson, new List<Guid>()),
        security = r.SecurityJson is null ? null : Json.Deserialize<SecurityReport?>(r.SecurityJson, null),
        securityChecklist = SecurityChecklist.All.Select(c => new { c.Id, c.Name, c.Cwe }),
    };

    public static string Lang(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".ts" or ".tsx" => "typescript", ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript", ".cs" => "csharp", ".css" => "css", ".html" => "html",
        ".json" => "json", ".md" => "markdown", ".yml" or ".yaml" => "yaml", ".sql" => "sql", ".py" => "python", _ => "text",
    };
}

public sealed record FindingStatusRequest(string Status, string? Reason, string? Note = null);
public sealed record FindingBulkStatusRequest(List<string> Codes, string Status, string? Reason, string? Note);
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
        s.AddScoped<IRunAttentionListener, RunDecisionNotifier>();
        s.AddScoped<PrQuality.Execution.IPullContextSource, ReviewPullContext>();
        s.AddScoped<PrQuality.Execution.IFindingSource, ReviewFindingSource>();
        s.AddScoped<ReviewThreadSync>();
        s.AddScoped<FindingVerification>();
        s.AddScoped<IJobHandler, VerifyFindingsHandler>();
        s.AddScoped<IReviewThreadListener, ReviewThreadListener>();
        s.AddScoped<IJobHandler, ReviewHandler>();
        s.AddHostedService<ReviewRunRecovery>();
        s.AddScoped<IJobHandler, RepoScanHandler>();
        s.AddScoped<DuplicateFinder>();
        s.AddScoped<ReviewContextBuilder>();
        s.AddScoped<IJobHandler, AgentAnswerHandler>();
        s.AddScoped<IJobHandler, DiagramHandler>();
        s.AddScoped<ExplanationService>();
        s.AddScoped<IFixtureResponder, PrReaderFixture>();
        s.AddScoped<IFixtureResponder, ReviewerFixture>();
        s.AddScoped<IFixtureResponder, PlannerFixture>();
        s.AddScoped<IFixtureResponder, ExplainerFixture>();
        s.AddScoped<IFixtureResponder, SecurityReviewerFixture>();
        s.AddScoped<IFixtureResponder, SecurityRefuterFixture>();
        s.AddScoped<SecurityReview>();
        s.AddScoped<FindingRefuter>();
        s.AddScoped<IFixtureResponder, FindingRefuterFixture>();
        return s;
    }
}

public sealed record ScanSettingsRequest(string Schedule, int Hour, int Weekday, string? TimeZone);
public sealed record ScanRequest(ScanOptions? Options, bool SaveAsDefault = false);
