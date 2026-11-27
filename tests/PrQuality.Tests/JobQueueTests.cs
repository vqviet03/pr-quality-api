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
        Assert.True(await q.CompleteAsync(job.Id, claimedByB.LeaseToken!.Value, new { from = "B" }, default));
        var final = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == job.Id);
        Assert.Equal("Succeeded", final.Status);
        Assert.Contains("B", final.ResultJson);
    }
}
