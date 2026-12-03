using Microsoft.EntityFrameworkCore;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;

namespace PrQuality.Api;

/// <summary>What agents did for a task (review run, scan, solution, finding chat, Runbox session, project map): runs and their steps.</summary>
public static class AgentTraceEndpoints
{
    private static readonly string[] Kinds = ["review_run", "solution", "finding", "ask", "runbox", "runbox_env", "map", "run"];

    /// <summary>Verification runs of a review (or of a solution) as trace entries: start, boot problems, each scenario and its result, errors.</summary>
    private static async Task<List<(Guid Id, DateTimeOffset At, object Data)>> RunnerTraceAsync(PrQuality.Execution.ExecutionDbContext db, RepoAuthorizer auth, ICurrentUser user, string kind, Guid id, List<Guid> related)
    {
        var query = db.Runs.AsNoTracking().Where(r => r.OrgId == user.OrgId);
        query = kind switch { "review_run" => query.Where(r => r.PrivateOwnerId == null && r.ReviewRunId == id), "solution" => query.Where(r => r.PrivateOwnerId == null && (r.SolutionId == id || related.Contains(r.Id))), "run" => query.Where(r => r.Id == id), _ => query.Where(_ => false) };
        var runs = await query.OrderByDescending(r => r.CreatedAt).Take(10).ToListAsync();
        var list = new List<(Guid, DateTimeOffset, object)>();
        foreach (var r in runs)
        {
            if (await auth.GetAsync(r.RepoId) is not { CanRead: true }) continue;
            // System lines and problems only: the whole output (every install line) stays on the run's own page.
            var logs = await db.Logs.AsNoTracking().Where(l => l.RunId == r.Id && (l.Source == "system" || l.Level == "error" || l.Level == "warn"))
                .OrderByDescending(l => l.Id).Take(30).ToListAsync();
            var steps = new List<object>();
            var seq = 0;
            steps.Add(new { Seq = ++seq, Kind = "start", Name = "runner", Detail = $"Chạy app trên runner · commit {r.HeadSha[..Math.Min(7, r.HeadSha.Length)]} · {r.VersionLabel}", DurationMs = 0L, At = r.StartedAt ?? r.CreatedAt });
            foreach (var l in logs.AsEnumerable().Reverse())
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
            if (r.Error is { Length: > 0 } err) steps.Add(new { Seq = ++seq, Kind = "error", Name = "runner", Detail = err, DurationMs = 0L, At = r.EndedAt ?? r.CreatedAt });
            var duration = r.StartedAt is { } st ? (long)((r.EndedAt ?? st) - st).TotalMilliseconds : 0L;
            list.Add((r.Id, r.CreatedAt, new
            {
                r.Id, Role = "runner", ProviderName = "runner", Model = r.RunnerId ?? "", r.Status, r.Error, DurationMs = duration, r.CreatedAt, CostUsd = 0m, FallbackFrom = (string?)null,
                tokens = new { input = 0, output = 0, cacheRead = 0, cacheWrite = 0 },
                progress = new { completed = results.Select(x => x.ScenarioId).Distinct().Count(), total = Json.Deserialize(r.ScenarioIdsJson, new List<Guid>()).Distinct().Count() }, steps,
            }));
        }
        return list;
    }

    public static void MapAgentTrace(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/agent-runs", async (string subject, AiDbContext ai, PrQuality.Execution.ExecutionDbContext execution,
            PrQuality.Review.ReviewDbContext review, PrQuality.Fixes.FixesDbContext fixes, RepoAuthorizer auth, ICurrentUser user) =>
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
            var runnerRuns = await RunnerTraceAsync(execution, auth, user, parts[0], subjectId, related);
            var subjects = runnerRuns.Select(r => $"run:{r.Id}").Append(subject).ToList();
            var runs = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.Subject != null && subjects.Contains(r.Subject))
                .OrderByDescending(r => r.CreatedAt).Take(30).ToListAsync();
            // Only runs of repositories the viewer can read right now.
            var visible = new List<AgentRun>();
            foreach (var r in runs)
                if (r.RepoId is { } repoId ? await auth.GetAsync(repoId) is { CanRead: true } : parts[0] == "ask") visible.Add(r);
            var ids = visible.Select(r => r.Id).ToList();
            var steps = await ai.AgentSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).OrderBy(s => s.Seq).ToListAsync();
            var agentRuns = visible.Select(r => (r.CreatedAt, (object)new
            {
                r.Id, r.Role, r.ProviderName, r.Model, r.Status, r.Error, r.DurationMs, r.CreatedAt, r.CostUsd, r.FallbackFrom,
                tokens = new { input = r.InputTokens, output = r.OutputTokens, cacheRead = r.CacheReadTokens, cacheWrite = r.CacheWriteTokens },
                steps = steps.Where(s => s.RunId == r.Id).Select(s => new { s.Seq, s.Kind, s.Name, Detail = s.Kind == "tool" ? "" : s.Detail, s.DurationMs, s.At }),
            }));
            // Runs of the app on the runner for the same task (verification, reproduction, screenshots), with their errors,
            // shown in the same trace; they are not AI calls, so they never count in AI usage or costs.
            return new { data = agentRuns.Concat(runnerRuns.Select(r => (r.At, r.Data))).OrderByDescending(x => x.Item1).Select(x => x.Item2) };
        });
    }
}
