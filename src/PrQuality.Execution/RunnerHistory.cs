using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Projects;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Execution;

/// <summary>
/// Every use of the runner, whoever started it: Runbox sessions and project trials (people), verification runs started by a
/// person, by the review agent, by finding verification or by solution checks, and environment setups. Newest first.
/// </summary>
public static class RunnerHistory
{
    public const int PageSize = 20;
    public static readonly string[] Types = ["runbox", "trial", "run", "review", "scan", "check", "setup"];
    public static readonly string[] Outcomes = ["running", "passed", "failed", "cancelled", "ended"];

    private static readonly string[] RunRunning = ["Queued", "Preparing", "Running", "WaitingInput", "WaitingDecision", "Interrupted"];
    private static readonly string[] RunFailed = ["Failed", "Error"];

    public sealed record Entry(string Type, Guid Id, Guid RepoId, string Repo, int? PrNumber, string? Commit, string? Version,
        string StartedBy, bool ByAgent, string? Machine, string Status, string Outcome, string? Detail,
        DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, string? Link);

    /// <summary>Which agent (or person) started a verification run: the review agent, finding verification, a solution check, or a person.</summary>
    public static string RunType(Run r) =>
        r.TriggeredBy == "review" ? "review" :
        r.TriggeredBy == "scan" ? "scan" :
        r.SolutionId is not null || r.TriggeredBy.StartsWith("kiểm tra ", StringComparison.Ordinal) || r.TriggeredBy.StartsWith("trước sửa", StringComparison.Ordinal) ? "check" :
        "run";

    public static string RunOutcome(string status) =>
        RunRunning.Contains(status) ? "running" : status == "Passed" ? "passed" : RunFailed.Contains(status) ? "failed" : status == "Cancelled" ? "cancelled" : "ended";

    public static string SessionOutcome(RunboxSession s) =>
        s.Status == "Failed" ? "failed" : s.Status != "Ended" ? "running" : s.EndReason == "runner_restarted" ? "cancelled" : "ended";

    public static string SetupOutcome(Job j) =>
        j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Waiting ? "running" :
        j.Status == JobStatus.Cancelled ? "cancelled" :
        j.Status == JobStatus.Failed ? "failed" :
        j.ResultJson is { } r && r.Contains("\"ready\"") ? "passed" : "failed";

    private static object Ok(object? data) => new { data };

    public static void MapRunnerHistory(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/runner-history", async (string? type, Guid? repoId, string? status, int? page, RepoAuthorizer auth, ExecutionDbContext db,
            JobsDbContext jobs, AccessDbContext people, ICurrentUser user, CancellationToken ct) =>
        {
            if (type is { Length: > 0 } && !Types.Contains(type)) throw AppException.BadRequest("invalid_type", "Loại lượt chạy không hợp lệ.");
            if (status is { Length: > 0 } && !Outcomes.Contains(status)) throw AppException.BadRequest("invalid_status", "Trạng thái không hợp lệ.");
            var readable = (await auth.ReadableAsync()).ToDictionary(a => a.Repo.Id, a => a.Repo);
            var ids = readable.Keys.Where(k => repoId is null || k == repoId).ToList();
            var p = Math.Max(1, page ?? 1);
            var take = p * PageSize;
            var want = (string t) => type is null or "" || type == t;
            var entries = new List<Entry>();
            var total = 0;

            // Verification runs: a person's own runs, the review agent's, finding verification's and solution checks'.
            var runTypes = new[] { "run", "review", "scan", "check" }.Where(want).ToList();
            if (runTypes.Count > 0)
            {
                var q = db.Runs.AsNoTracking().Where(r => ids.Contains(r.RepoId) && (r.PrivateOwnerId == null || r.PrivateOwnerId == user.UserId));
                if (runTypes.Count == 1)
                    q = runTypes[0] switch
                    {
                        "review" => q.Where(r => r.TriggeredBy == "review"),
                        "scan" => q.Where(r => r.TriggeredBy == "scan"),
                        "check" => q.Where(r => r.TriggeredBy != "review" && r.TriggeredBy != "scan" && (r.SolutionId != null || r.TriggeredBy.StartsWith("kiểm tra ") || r.TriggeredBy.StartsWith("trước sửa"))),
                        _ => q.Where(r => r.TriggeredBy != "review" && r.TriggeredBy != "scan" && r.SolutionId == null && !r.TriggeredBy.StartsWith("kiểm tra ") && !r.TriggeredBy.StartsWith("trước sửa")),
                    };
                q = status switch
                {
                    "running" => q.Where(r => RunRunning.Contains(r.Status)),
                    "passed" => q.Where(r => r.Status == "Passed"),
                    "failed" => q.Where(r => RunFailed.Contains(r.Status)),
                    "cancelled" => q.Where(r => r.Status == "Cancelled"),
                    "ended" => q.Where(r => false),
                    _ => q,
                };
                total += await q.CountAsync(ct);
                foreach (var r in await q.OrderByDescending(r => r.CreatedAt).Take(take).ToListAsync(ct))
                {
                    var kind = RunType(r);
                    entries.Add(new(kind, r.Id, r.RepoId, readable[r.RepoId].FullName, r.PrNumber, r.HeadSha, r.VersionLabel,
                        kind switch { "review" => "Agent review", "scan" => "Agent kiểm chứng phát hiện", "check" => "Agent kiểm tra giải pháp", _ => r.TriggeredBy },
                        kind != "run", r.RunnerId, r.Status, RunOutcome(r.Status), r.Error, r.CreatedAt, r.StartedAt, r.EndedAt, $"/runs/{r.Id}"));
                }
            }

            // Runbox sessions (on a PR) and project trials (a repository's branch). Others' sessions show without a link,
            // and sessions with personal configuration stay private to their owner.
            var sessionTypes = new[] { "runbox", "trial" }.Where(want).ToList();
            if (sessionTypes.Count > 0)
            {
                var q = db.Sessions.AsNoTracking().Where(s => ids.Contains(s.RepoId) && (s.DataMode != "configured" || s.OwnerUserId == user.UserId));
                if (sessionTypes.Count == 1) q = sessionTypes[0] == "runbox" ? q.Where(s => s.PrId != null) : q.Where(s => s.PrId == null);
                q = status switch
                {
                    "running" => q.Where(s => s.Status != "Ended" && s.Status != "Failed"),
                    "failed" => q.Where(s => s.Status == "Failed"),
                    "cancelled" => q.Where(s => s.Status == "Ended" && s.EndReason == "runner_restarted"),
                    "ended" => q.Where(s => s.Status == "Ended" && s.EndReason != "runner_restarted"),
                    "passed" => q.Where(s => false),
                    _ => q,
                };
                total += await q.CountAsync(ct);
                var sessions = await q.OrderByDescending(s => s.CreatedAt).Take(take).ToListAsync(ct);
                var owners = sessions.Select(s => s.OwnerUserId).Distinct().ToList();
                var names = await people.Users.AsNoTracking().Where(u => owners.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
                foreach (var s in sessions)
                    entries.Add(new(s.PrId is null ? "trial" : "runbox", s.Id, s.RepoId, readable[s.RepoId].FullName, s.PrId is null ? null : s.PrNumber,
                        s.CommitSha, s.SolutionLabel is { } l ? $"{l}·v{s.DraftVersion}" : null, names.GetValueOrDefault(s.OwnerUserId, "—"), false,
                        s.RunnerId, s.Status, SessionOutcome(s), s.EndReason, s.CreatedAt, s.CreatedAt, s.EndedAt,
                        s.OwnerUserId == user.UserId ? $"/runs/{s.Id}/preview?tab=test" : null));
            }

            // Environment setups the Runbox Environment agent ran on the runner.
            if (want("setup"))
            {
                var q = jobs.Jobs.AsNoTracking().Where(j => j.Kind == RunboxSetupHandler.JobKind);
                var setups = (await q.OrderByDescending(j => j.CreatedAt).Take(take * 4).ToListAsync(ct))
                    .Select(j => (Job: j, Payload: Json.Deserialize<RunboxSetupPayload?>(j.PayloadJson, null)))
                    .Where(x => x.Payload is not null && ids.Contains(x.Payload.RepoId))
                    .Where(x => status is null or "" || SetupOutcome(x.Job) == status)
                    .ToList();
                total += setups.Count;
                var requesters = setups.Select(x => x.Payload!.RequestedBy).OfType<Guid>().Distinct().ToList();
                var names = await people.Users.AsNoTracking().Where(u => requesters.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
                foreach (var (j, pl) in setups.Take(take))
                    entries.Add(new("setup", j.Id, pl!.RepoId, readable[pl.RepoId].FullName, null, pl.Sha, null,
                        pl.RequestedBy is { } by ? $"Agent môi trường (yêu cầu bởi {names.GetValueOrDefault(by, "—")})" : "Agent môi trường",
                        true, null, j.Status, SetupOutcome(j), j.Error, j.CreatedAt, j.CreatedAt, j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Waiting ? null : j.UpdatedAt,
                        $"/projects/{pl.RepoId}?tab=runbox"));
            }

            var items = entries.OrderByDescending(e => e.CreatedAt).Skip((p - 1) * PageSize).Take(PageSize).ToList();
            return Ok(new { total, page = p, pageSize = PageSize, items, types = Types, outcomes = Outcomes });
        });
    }
}
