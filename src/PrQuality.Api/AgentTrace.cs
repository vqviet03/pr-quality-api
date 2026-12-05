using Microsoft.EntityFrameworkCore;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;

namespace PrQuality.Api;

/// <summary>What agents did for a task (review run, scan, solution, finding chat, Runbox session, project map): runs and their steps.</summary>
/// <summary>What a user may see of an agent's work: one clean pass, not the attempts the app sent back, and no system error detail.</summary>
public static class TraceView
{
    /// <summary>The app rejected this answer and asked the AI again: a later attempt carries the work.</summary>
    public static bool Retried(AgentStep s) => s.Name == "invalid_output" && s.Detail.StartsWith("Kết quả không đúng mẫu, đã yêu cầu", StringComparison.Ordinal);

    /// <summary>The call ended on the system's side: the provider failed, it was cut off, or every attempt broke the contract.</summary>
    public static bool SystemFailure(AgentRun r, IEnumerable<AgentStep> steps) =>
        r.Status is "Failed" or "Interrupted" || steps.Any(s => s.Name == "invalid_output" && s.Detail.StartsWith("Kết quả không đúng mẫu, hết lượt", StringComparison.Ordinal));
}

public static partial class AiQuality
{
    /// <summary>
    /// The reasons listed in a rejected-answer step, folded so the same mistake counts once: indexes, numbers and quoted values
    /// become placeholders ("findings[3].line 120 …" and "findings[0].line 7 …" are one reason).
    /// </summary>
    public static IEnumerable<string> Reasons(string detail) => detail.Split('\n').Skip(1)
        .Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(l => Fold(l[2..]));

    public static string Fold(string reason)
    {
        var r = Quoted().Replace(reason, "\"…\"");
        r = Index().Replace(r, "[n]");
        r = Number().Replace(r, "N");
        r = Trailing().Replace(r, "");   // the list of valid values that ends a reason
        return r.Length > 160 ? r[..160] + "…" : r;
    }

    [System.Text.RegularExpressions.GeneratedRegex("\"[^\"]*\"")] private static partial System.Text.RegularExpressions.Regex Quoted();
    [System.Text.RegularExpressions.GeneratedRegex(@"\[\d+\]")] private static partial System.Text.RegularExpressions.Regex Index();
    [System.Text.RegularExpressions.GeneratedRegex(@"\b\d+\b")] private static partial System.Text.RegularExpressions.Regex Number();
    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\([^()]*\)\.?$")] private static partial System.Text.RegularExpressions.Regex Trailing();
}

public static class AgentTraceEndpoints
{
    private static readonly string[] Kinds = ["review_run", "solution", "finding", "ask", "runbox", "runbox_env", "map", "run"];

    /// <summary>Verification runs of a review (or of a solution) as trace entries: start, boot problems, each scenario and its result, errors.</summary>
    private static async Task<List<(Guid Id, DateTimeOffset At, object Data)>> RunnerTraceAsync(PrQuality.Execution.ExecutionDbContext db, RepoAuthorizer auth, ICurrentUser user, string kind, Guid id, List<Guid> related, bool full, bool costs)
    {
        var query = db.Runs.AsNoTracking().Where(r => r.OrgId == user.OrgId);
        query = kind switch { "review_run" => query.Where(r => r.PrivateOwnerId == null && r.ReviewRunId == id), "solution" => query.Where(r => r.PrivateOwnerId == null && (r.SolutionId == id || related.Contains(r.Id))), "run" => query.Where(r => r.Id == id), _ => query.Where(_ => false) };
        var runs = await query.OrderByDescending(r => r.CreatedAt).Take(10).ToListAsync();
        var list = new List<(Guid, DateTimeOffset, object)>();
        foreach (var r in runs)
        {
            if (await auth.GetAsync(r.RepoId) is not { CanRead: true }) continue;
            // System lines and problems only: the whole output (every install line) stays on the run's own page.
            // A run stopped by the runner itself (Error, Interrupted) is a system failure: people other than managers see one line and
            // the code, not the runner's log. A scenario that failed (Failed) is about the app, so it stays readable for everyone.
            var system = !full && r.Status is "Error" or "Interrupted";
            var logs = await db.Logs.AsNoTracking().Where(l => l.RunId == r.Id && l.Scenario != "agent" && (l.Source == "system" || l.Level == "error" || l.Level == "warn"))
                .OrderByDescending(l => l.Id).Take(30).ToListAsync();
            var steps = new List<object>();
            var seq = 0;
            steps.Add(new { Seq = ++seq, Kind = "start", Name = "runner", Detail = $"Chạy app trên runner · commit {r.HeadSha[..Math.Min(7, r.HeadSha.Length)]} · {r.VersionLabel}", DurationMs = 0L, At = r.StartedAt ?? r.CreatedAt });
            foreach (var l in logs.AsEnumerable().Reverse())
                if (!system || (l.Level != "error" && l.Source != "system"))
                steps.Add(new { Seq = ++seq, Kind = l.Level == "error" ? "error" : "tool", Name = l.Scenario.Length > 0 ? l.Scenario : l.Source, Detail = l.Text.Length > 2000 ? l.Text[..2000] : l.Text, DurationMs = 0L, At = l.CreatedAt });
            var results = Json.Deserialize(r.ResultsJson, new List<PrQuality.Execution.ScenarioResult>());
            foreach (var res in results)
            {
                var failed = res.Steps.FirstOrDefault(x => x.Status != "passed");
                steps.Add(new
                {
                    Seq = ++seq, Kind = res.Status == "passed" ? "done" : "error", Name = res.Name,
                    Detail = $"{res.Status}{(failed?.Error is { } e ? $": {e}" : "")} · {res.EvidenceIds.Count} bằng chứng (ảnh chụp, trace, log)",
                    DurationMs = res.DurationMs, At = r.EndedAt ?? r.CreatedAt,
                });
            }
            if (system) steps.Add(new { Seq = ++seq, Kind = "error", Name = "runner", Detail = $"Lỗi hệ thống · mã {SystemErrors.Code(r.Id)}", DurationMs = 0L, At = r.EndedAt ?? r.CreatedAt });
            else if (r.Error is { Length: > 0 } err) steps.Add(new { Seq = ++seq, Kind = "error", Name = "runner", Detail = err, DurationMs = 0L, At = r.EndedAt ?? r.CreatedAt });
            var duration = r.StartedAt is { } st ? (long)((r.EndedAt ?? st) - st).TotalMilliseconds : 0L;
            list.Add((r.Id, r.CreatedAt, new
            {
                r.Id, Role = "runner", ProviderName = "runner", Model = r.RunnerId ?? "", Status = system ? "SystemError" : r.Status, Error = system ? null : r.Error,
                errorCode = r.Status is "Error" or "Interrupted" ? SystemErrors.Code(r.Id) : null, DurationMs = duration, r.CreatedAt, CostUsd = costs ? 0m : (decimal?)null, FallbackFrom = (string?)null,
                tokens = costs ? new { input = 0, output = 0, cacheRead = 0, cacheWrite = 0 } : null,
                progress = new { completed = results.Select(x => x.ScenarioId).Distinct().Count(), total = Json.Deserialize(r.ScenarioIdsJson, new List<Guid>()).Distinct().Count() }, steps,
            }));
        }
        return list;
    }

    public static void MapAgentTrace(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/agent-runs", async (string subject, AiDbContext ai, PrQuality.Execution.ExecutionDbContext execution,
            PrQuality.Review.ReviewDbContext review, PrQuality.Fixes.FixesDbContext fixes, RepoAuthorizer auth, ICurrentUser user, PrQuality.Access.AccessPolicy policy) =>
        {
            var parts = subject.Split(':', 2);
            if (parts.Length != 2 || !Kinds.Contains(parts[0]) || !Guid.TryParse(parts[1], out var subjectId)) throw AppException.BadRequest("invalid_subject", "Tác vụ không hợp lệ.");
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            if (parts[0] == "ask" && !await review.Messages.AsNoTracking().AnyAsync(m =>
                m.Id == subjectId && m.OrgId == user.OrgId && m.UserId == user.UserId && m.ScopeType == "ask" && m.Role == "agent"))
                return new { data = Enumerable.Empty<object>() };
            if (parts[0] == "runbox")
                await PrQuality.Execution.RunboxAccess.SessionAsync(execution, user, auth, subjectId, allowEnded: true);
            if (parts[0] == "run")
            {
                var run = await execution.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == subjectId) ?? throw AppException.NotFoundOrForbidden("lượt chạy");
                PrQuality.Execution.ExecutionEndpoints.RequireRunOwner(run, user);
                await auth.RequireAsync(run.RepoId, RepoAction.Read);
            }
            var related = new List<Guid>();
            if (parts[0] == "solution")
            {
                related = await fixes.Checks.AsNoTracking().Where(c => c.OrgId == user.OrgId && c.SolutionId == subjectId && c.BeforeRunId.HasValue)
                    .OrderByDescending(c => c.CreatedAt).Take(5).Select(c => c.BeforeRunId!.Value).ToListAsync();
            }
            var full = await policy.HasAsync(PrQuality.Access.Permissions.OpsHealth);
            // Money and token counts are for managers who see costs only.
            var costs = await policy.HasAsync(PrQuality.Access.Permissions.CostsView);
            var runnerRuns = await RunnerTraceAsync(execution, auth, user, parts[0], subjectId, related, full, costs);
            var subjects = runnerRuns.Select(r => $"run:{r.Id}").Append(subject).ToList();
            var runs = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.Subject != null && subjects.Contains(r.Subject))
                .OrderByDescending(r => r.CreatedAt).Take(30).ToListAsync();
            // Only runs of repositories the viewer can read right now.
            var visible = new List<AgentRun>();
            foreach (var r in runs)
                if (r.RepoId is { } repoId ? await auth.GetAsync(repoId) is { CanRead: true } : parts[0] == "ask") visible.Add(r);
            var ids = visible.Select(r => r.Id).ToList();
            var steps = await ai.AgentSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).OrderBy(s => s.Seq).ToListAsync();
            // Managers who see operations get every attempt with its errors. Everyone else sees one clean pass of each agent: an
            // answer the app sent back and the AI then corrected is left out, and the system's own errors show only as a code.
            if (!full) visible = visible.Where(r => !steps.Any(s => s.RunId == r.Id && TraceView.Retried(s))).ToList();
            var agentRuns = visible.Select(r =>
            {
                var own = steps.Where(s => s.RunId == r.Id).ToList();
                var failed = TraceView.SystemFailure(r, own);
                return (r.CreatedAt, (object)new
                {
                    r.Id, r.Role, r.ProviderName, r.Model, Status = !full && failed ? "SystemError" : r.Status, Error = full ? r.Error : null,
                    errorCode = failed ? SystemErrors.Code(r.Id) : null, r.DurationMs, r.CreatedAt, CostUsd = costs ? r.CostUsd : (decimal?)null, FallbackFrom = full ? r.FallbackFrom : null,
                    tokens = costs ? new { input = r.InputTokens, output = r.OutputTokens, cacheRead = r.CacheReadTokens, cacheWrite = r.CacheWriteTokens } : null,
                    steps = own.Where(s => full || s.Name != "invalid_output").Select(s => new
                    {
                        s.Seq, s.Kind, s.Name,
                        Detail = s.Kind == "tool" ? "" : !full && s.Kind == "error" ? $"Lỗi hệ thống · mã {SystemErrors.Code(r.Id)}" : s.Detail,
                        s.DurationMs, s.At,
                    }),
                });
            });
            // Runs of the app on the runner for the same task (verification, reproduction, screenshots), with their errors,
            // shown in the same trace; they are not AI calls, so they never count in AI usage or costs.
            return new { data = agentRuns.Concat(runnerRuns.Select(r => (r.At, r.Data))).OrderByDescending(x => x.Item1).Select(x => x.Item2) };
        });

        // How well each agent follows its contract: how often its answers were sent back, given up on or used without their bad
        // items, and the most frequent reasons (numbers and quoted values folded together), so prompts and schemas can be fixed
        // where it matters. Managers only.
        app.MapGet("/v1/admin/ai-quality", async (int? days, AiDbContext ai, PrQuality.Access.AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(PrQuality.Access.Permissions.OpsHealth);
            var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 90));
            var runs = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= since)
                .Select(r => new { r.Id, r.Role, r.Status }).ToListAsync();
            var ids = runs.Select(r => r.Id).ToList();
            var steps = await ai.AgentSteps.AsNoTracking().Where(s => s.Name == "invalid_output" && ids.Contains(s.RunId)).Select(s => new { s.RunId, s.Detail }).ToListAsync();
            var byRun = steps.GroupBy(s => s.RunId).ToDictionary(g => g.Key, g => g.Select(x => x.Detail).ToList());
            static string Kind(string d) => d.StartsWith("Kết quả không đúng mẫu, đã yêu cầu", StringComparison.Ordinal) ? "retried"
                : d.StartsWith("Kết quả không đúng mẫu, hết lượt", StringComparison.Ordinal) ? "gave_up" : d.StartsWith("Đã dùng kết quả", StringComparison.Ordinal) ? "salvaged" : "other";
            var roles = runs.GroupBy(r => r.Role).Select(g =>
            {
                var kinds = g.Select(r => byRun.TryGetValue(r.Id, out var d) ? d.Select(Kind).ToList() : []).ToList();
                var calls = g.Count();
                var retried = kinds.Count(k => k.Contains("retried"));
                var errors = g.SelectMany(r => byRun.GetValueOrDefault(r.Id) ?? []).SelectMany(AiQuality.Reasons).ToList();
                return new
                {
                    role = g.Key, calls, retried, gaveUp = kinds.Count(k => k.Contains("gave_up")), salvaged = kinds.Count(k => k.Contains("salvaged")),
                    providerFailed = g.Count(r => r.Status is "Failed" or "Interrupted"),
                    retryRate = calls == 0 ? 0 : Math.Round((double)retried / calls, 3),
                    topErrors = errors.GroupBy(e => e).OrderByDescending(e => e.Count()).Take(6).Select(e => new { reason = e.Key, count = e.Count() }),
                };
            }).OrderByDescending(x => x.retryRate).ThenByDescending(x => x.calls).ToList();
            return new
            {
                data = new
                {
                    days = Math.Clamp(days ?? 7, 1, 90), calls = runs.Count, retried = roles.Sum(r => r.retried), gaveUp = roles.Sum(r => r.gaveUp), salvaged = roles.Sum(r => r.salvaged),
                    roles,
                    topErrors = steps.SelectMany(s => AiQuality.Reasons(s.Detail)).GroupBy(e => e).OrderByDescending(e => e.Count()).Take(10).Select(e => new { reason = e.Key, count = e.Count() }),
                },
            };
        });

        // Managers look up the code a user quotes: every review, scan, job, app run or agent call it may stand for, with the full
        // detail, the attempts the app sent back and the steps of each.
        app.MapGet("/v1/admin/errors/{code}", async (string code, AiDbContext ai, PrQuality.Execution.ExecutionDbContext execution, PrQuality.Review.ReviewDbContext review,
            PrQuality.Shared.Jobs.JobsDbContext jobs, PrQuality.Access.AccessPolicy policy, ICurrentUser user) =>
        {
            await policy.RequireAsync(PrQuality.Access.Permissions.OpsHealth);
            var prefix = SystemErrors.Prefix(code) ?? throw AppException.BadRequest("invalid_code", "Mã lỗi có dạng ERR-1A2B3C4D.");
            var like = prefix + "%";
            var reviews = await review.Runs.AsNoTracking().Where(r => r.OrgId == user.OrgId && EF.Functions.Like(r.Id.ToString(), like)).Take(5).ToListAsync();
            var jobIds = reviews.Where(r => r.JobId != null).Select(r => r.JobId!.Value).ToList();
            var jobList = await jobs.Jobs.AsNoTracking().Where(j => j.OrgId == user.OrgId && (EF.Functions.Like(j.Id.ToString(), like) || jobIds.Contains(j.Id))).Take(10).ToListAsync();
            var runs = await execution.Runs.AsNoTracking().Where(r => r.OrgId == user.OrgId && EF.Functions.Like(r.Id.ToString(), like)).Take(5).ToListAsync();
            var subjects = reviews.Select(r => $"review_run:{r.Id}").ToList();
            var agentRuns = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && (EF.Functions.Like(r.Id.ToString(), like) || (r.Subject != null && subjects.Contains(r.Subject))))
                .OrderBy(r => r.CreatedAt).Take(60).ToListAsync();
            var ids = agentRuns.Select(r => r.Id).ToList();
            var steps = await ai.AgentSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).OrderBy(s => s.Seq).ToListAsync();
            return new
            {
                data = new
                {
                    code = "ERR-" + prefix.ToUpperInvariant(),
                    reviews = reviews.Select(r => new { r.Id, r.RepoId, r.PrId, r.PrNumber, r.Status, r.StatusDetail, r.JobId, r.CreatedAt, r.CompletedAt, subject = $"review_run:{r.Id}" }),
                    jobs = jobList.Select(j => new { j.Id, j.Kind, j.Status, j.Attempt, j.MaxAttempts, j.Error, j.WaitReason, j.CreatedAt, j.UpdatedAt }),
                    runs = runs.Select(r => new { r.Id, r.RepoId, r.Kind, r.Status, r.Error, r.CreatedAt }),
                    agentRuns = agentRuns.Select(r => new
                    {
                        r.Id, r.Role, r.ProviderName, r.Model, r.Status, r.Error, r.FallbackFrom, r.Subject, r.DurationMs, r.CostUsd, r.CreatedAt,
                        steps = steps.Where(s => s.RunId == r.Id).Select(s => new { s.Seq, s.Kind, s.Name, s.Detail, s.DurationMs, s.At }),
                    }),
                },
            };
        });
    }
}
