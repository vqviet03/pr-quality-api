using Microsoft.EntityFrameworkCore;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;

namespace PrQuality.Api;

/// <summary>What agents did for a task (review run, scan, solution, finding chat, Runbox session, project map): runs and their steps.</summary>
public static class AgentTraceEndpoints
{
    private static readonly string[] Kinds = ["review_run", "solution", "finding", "ask", "runbox", "runbox_env", "map"];

    public static void MapAgentTrace(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/agent-runs", async (string subject, AiDbContext ai, RepoAuthorizer auth, ICurrentUser user) =>
        {
            var parts = subject.Split(':', 2);
            if (parts.Length != 2 || !Kinds.Contains(parts[0]) || !Guid.TryParse(parts[1], out _)) throw AppException.BadRequest("invalid_subject", "Tác vụ không hợp lệ.");
            var runs = await ai.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.Subject == subject).OrderByDescending(r => r.CreatedAt).Take(30).ToListAsync();
            // Only runs of repositories the viewer can read right now.
            var visible = new List<AgentRun>();
            foreach (var r in runs)
                if (r.RepoId is { } repoId && await auth.GetAsync(repoId) is { CanRead: true }) visible.Add(r);
            var ids = visible.Select(r => r.Id).ToList();
            var steps = await ai.AgentSteps.AsNoTracking().Where(s => ids.Contains(s.RunId)).OrderBy(s => s.Seq).ToListAsync();
            return new
            {
                data = visible.Select(r => new
                {
                    r.Id, r.Role, r.ProviderName, r.Model, r.Status, r.Error, r.DurationMs, r.CreatedAt, r.CostUsd, r.FallbackFrom,
                    tokens = new { input = r.InputTokens, output = r.OutputTokens, cacheRead = r.CacheReadTokens, cacheWrite = r.CacheWriteTokens },
                    steps = steps.Where(s => s.RunId == r.Id).Select(s => new { s.Seq, s.Kind, s.Name, s.Detail, s.DurationMs, s.At }),
                }),
            };
        });
    }
}
