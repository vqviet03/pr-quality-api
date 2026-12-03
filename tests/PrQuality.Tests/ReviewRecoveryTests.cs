using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PrQuality.Api;
using PrQuality.Review;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

public sealed class ReviewRecoveryTests(NoWorkerFactory f) : IClassFixture<NoWorkerFactory>
{
    [Fact]
    public async Task A_review_whose_job_gave_up_is_shown_as_failed_not_in_progress()
    {
        using var scope = f.Services.CreateScope();
        var q = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var jobsDb = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ReviewDbContext>();

        async Task<(ReviewRun Run, Job Job)> RunAsync(string jobStatus, string? error)
        {
            var (job, _) = await q.EnqueueAsync(DemoSeed.OrgId, "test.review", new { }, "test:" + Guid.NewGuid(), runAfter: DateTimeOffset.UtcNow.AddYears(1));
            await jobsDb.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, jobStatus).SetProperty(j => j.Error, error));
            var run = new ReviewRun { Id = Guid.NewGuid(), OrgId = DemoSeed.OrgId, RepoId = Guid.NewGuid(), PrId = Guid.NewGuid(), PrNumber = 44, HeadSha = "abc1234", Trigger = "manual", Actor = "t", Status = "Reviewing", JobId = job.Id, CreatedAt = DateTimeOffset.UtcNow };
            db.Runs.Add(run);
            await db.SaveChangesAsync();
            return (run, job);
        }
        var failed = await RunAsync(JobStatus.Failed, "An error occurred while saving the entity changes. → value too long");
        var running = await RunAsync(JobStatus.Running, null);

        var recovery = f.Services.GetServices<IHostedService>().OfType<ReviewRunRecovery>().Single();
        Assert.True(await recovery.RepairAsync(default) >= 1);

        var after = await db.Runs.AsNoTracking().FirstAsync(r => r.Id == failed.Run.Id);
        Assert.Equal("Failed", after.Status);
        Assert.Contains("value too long", after.StatusDetail);
        Assert.NotNull(after.CompletedAt);
        Assert.Equal("Reviewing", (await db.Runs.AsNoTracking().FirstAsync(r => r.Id == running.Run.Id)).Status);
    }

    [Fact]
    public void A_job_error_keeps_the_inner_cause()
    {
        var ex = new InvalidOperationException("An error occurred while saving the entity changes.", new Exception("22001: value too long for type character varying(2000)"));
        Assert.Equal("An error occurred while saving the entity changes. → 22001: value too long for type character varying(2000)", JobWorker.Describe(ex));
    }
}
