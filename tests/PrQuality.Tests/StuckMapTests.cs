using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Projects;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

/// <summary>A project map never stays "waiting" forever: an orphaned one shows as failed, and asking again runs a new job.</summary>
public sealed class StuckMapTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_map_whose_job_ended_shows_as_failed_and_a_new_request_runs_again()
    {
        var c = await f.LoginAsync("minh-tran");
        var repo = DemoSeed.RepoId;
        await c.Post($"/v1/projects/{repo}/map/refresh", new { branch = "develop" });
        var ready = await Http.Eventually(() => c.GetData($"/v1/projects/{repo}/map"), m => m.GetProperty("current").ValueKind == JsonValueKind.Object);
        var sha = ready.GetProperty("current").GetProperty("commitSha").GetString()!;

        // As in production: the map says "waiting" but its job already failed (an earlier request reused that job).
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var jobs = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
            var map = await db.Maps.Where(m => m.RepoId == repo && m.CommitSha == sha).OrderByDescending(m => m.CreatedAt).FirstAsync();
            map.Status = "Queued"; map.CompletedAt = null;
            await db.SaveChangesAsync();
            await jobs.Jobs.Where(j => j.Id == map.JobId).ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Failed));
        }
        var shown = await c.GetData($"/v1/projects/{repo}/map");
        Assert.Equal("Failed", shown.GetProperty("pending").GetProperty("status").GetString());

        var again = await (await c.Post($"/v1/projects/{repo}/map/refresh", new { branch = "develop" })).Data();
        var id = again.GetProperty("id").GetString();
        await Http.Eventually(() => c.GetData($"/v1/projects/{repo}/map"), m => m.GetProperty("current").ValueKind == JsonValueKind.Object && m.GetProperty("current").GetProperty("id").GetString() == id, 60);
    }
}
