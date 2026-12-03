using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

public sealed class RunnerHistoryTests(NoWorkerFactory f) : IClassFixture<NoWorkerFactory>
{
    [Fact]
    public async Task Lists_every_runner_use_with_who_started_it_and_filters_by_type_and_outcome()
    {
        using var scope = f.Services.CreateScope();
        var repo = await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().SingleAsync(r => r.Name == "question-bank");
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var jobsDb = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        var owner = await f.LoginAsync("minh-tran");
        var me = (await owner.GetData("/v1/me")).GetProperty("id").GetGuid();
        var now = DateTimeOffset.UtcNow.AddYears(5);   // newest in the list, whatever other tests left
        Run NewRun(string by, string status, int minutes) => new()
        {
            Id = Guid.NewGuid(), OrgId = repo.OrgId, RepoId = repo.Id, PrNumber = 7, HeadSha = "abcdef1234", VersionLabel = "abcdef1", TriggeredBy = by,
            Status = status, RunnerId = "managed-vm", CreatedAt = now.AddMinutes(minutes), EndedAt = status == "Running" ? null : now.AddMinutes(minutes + 1),
        };
        var review = NewRun("review", "Passed", 1);
        var scan = NewRun("scan", "Error", 2);
        var manual = NewRun("Minh Trần", "Running", 3);
        db.Runs.AddRange(review, scan, manual);
        var session = new RunboxSession
        {
            Id = Guid.NewGuid(), Code = "RB-" + Guid.NewGuid().ToString("N")[..6], OrgId = repo.OrgId, OwnerUserId = me, RepoId = repo.Id, CommitSha = "abcdef1234",
            Status = "Ended", EndReason = "stopped_by_owner", DataMode = "mock", RunnerId = "managed-vm",
            CreatedAt = now.AddMinutes(4), ExpiresAt = now.AddMinutes(30), LastHeartbeat = now, EndedAt = now.AddMinutes(5),
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        jobsDb.Jobs.Add(new Job
        {
            Id = Guid.NewGuid(), OrgId = repo.OrgId, Kind = RunboxSetupHandler.JobKind, IdempotencyKey = Guid.NewGuid().ToString(),
            PayloadJson = PrQuality.Shared.Json.Serialize(new RunboxSetupPayload { RepoId = repo.Id, RequestedBy = me, Sha = "abcdef1234" }),
            Status = JobStatus.Succeeded, ResultJson = "{\"status\":\"ready\"}", CreatedAt = now.AddMinutes(5), UpdatedAt = now.AddMinutes(6), RunAfter = now,
        });
        await jobsDb.SaveChangesAsync();

        var all = await owner.GetData($"/v1/runner-history?repoId={repo.Id}");
        var top = all.GetProperty("items").EnumerateArray().Take(5).ToList();
        Assert.Equal(["setup", "trial", "run", "scan", "review"], top.Select(i => i.GetProperty("type").GetString()));
        Assert.Equal("passed", top[0].GetProperty("outcome").GetString());
        Assert.True(top[0].GetProperty("byAgent").GetBoolean());
        Assert.Equal("ended", top[1].GetProperty("outcome").GetString());
        Assert.Equal($"/runs/{session.Id}/preview?tab=test", top[1].GetProperty("link").GetString());
        Assert.Equal("Agent review", top[4].GetProperty("startedBy").GetString());
        Assert.Equal("managed-vm", top[4].GetProperty("machine").GetString());

        var failed = await owner.GetData($"/v1/runner-history?repoId={repo.Id}&status=failed&type=scan");
        Assert.Contains(failed.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == scan.Id);
        Assert.DoesNotContain(failed.GetProperty("items").EnumerateArray(), i => i.GetProperty("type").GetString() != "scan");

        var running = await owner.GetData($"/v1/runner-history?repoId={repo.Id}&status=running&type=run");
        Assert.Contains(running.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == manual.Id);
    }
}
