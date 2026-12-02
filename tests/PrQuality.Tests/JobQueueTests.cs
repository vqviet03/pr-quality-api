using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

public sealed class JobQueueTests(NoWorkerFactory f) : IClassFixture<NoWorkerFactory>
{
    [Fact]
    public async Task Late_result_from_a_replaced_worker_is_discarded()
    {
        using var scope = f.Services.CreateScope();
        var q = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        var key = "test:" + Guid.NewGuid();
        var (job, created) = await q.EnqueueAsync(DemoSeed.OrgId, "test.noop", new { }, key, runAfter: DateTimeOffset.UtcNow.AddYears(1));
        Assert.True(created);
        Assert.False((await q.EnqueueAsync(DemoSeed.OrgId, "test.noop", new { }, key)).Created);

        // Worker A holds an expired lease; worker B takes the job over.
        var tokenA = Guid.NewGuid();
        await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Running").SetProperty(j => j.LeaseToken, tokenA).SetProperty(j => j.LeaseUntil, DateTimeOffset.UtcNow.AddSeconds(-5)).SetProperty(j => j.RunAfter, DateTimeOffset.UtcNow));
        Job? claimedByB = null;
        for (var i = 0; i < 20 && claimedByB?.Id != job.Id; i++) claimedByB = await q.ClaimAsync("worker-b", TimeSpan.FromMinutes(1), default);
        Assert.Equal(job.Id, claimedByB!.Id);
        Assert.NotEqual(tokenA, claimedByB.LeaseToken);

        Assert.False(await q.CompleteAsync(job.Id, tokenA, new { from = "A" }, default));
        Assert.False(await q.CheckpointAsync(job.Id, tokenA, new { step = "A" }, default));
        await q.MarkCancelledAsync(job.Id, tokenA, default);
        Assert.Equal(JobStatus.Running, (await q.GetAsync(job.Id, default))!.Status);
        Assert.True(await q.CompleteAsync(job.Id, claimedByB.LeaseToken!.Value, new { from = "B" }, default));
        var final = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == job.Id);
        Assert.Equal("Succeeded", final.Status);
        Assert.Contains("B", final.ResultJson);
    }

    [Fact]
    public async Task A_worker_lane_claims_only_its_own_kinds()
    {
        using var scope = f.Services.CreateScope();
        var q = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var kind = "test.slow." + Guid.NewGuid().ToString("N")[..8];
        var (job, _) = await q.EnqueueAsync(DemoSeed.OrgId, kind, new { }, "test:" + Guid.NewGuid());
        // The general lane skips it however often it asks; the slow lane takes it.
        for (var i = 0; i < 5; i++) Assert.NotEqual(job.Id, (await q.ClaimAsync("fast", TimeSpan.FromMinutes(1), default, except: [kind]))?.Id);
        Job? claimed = null;
        for (var i = 0; i < 5 && claimed?.Id != job.Id; i++) claimed = await q.ClaimAsync("slow", TimeSpan.FromMinutes(1), default, only: [kind]);
        Assert.Equal(job.Id, claimed!.Id);
        Assert.Equal("slow", claimed.LeaseOwner);
    }

    [Fact]
    public async Task Two_scans_requested_within_the_same_second_are_both_queued()
    {
        using var scope = f.Services.CreateScope();
        var q = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var db = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        var repo = new PrQuality.Projects.Repository { Id = Guid.NewGuid(), OrgId = DemoSeed.OrgId };
        await PrQuality.Projects.RepoScan.QueueAsync(q, repo, "a", default);
        await PrQuality.Projects.RepoScan.QueueAsync(q, repo, "b", default);
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.Kind == PrQuality.Projects.RepoScan.JobKind && j.GroupKey == $"repo-scan:{repo.Id}"));
    }
}
