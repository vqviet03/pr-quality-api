using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>Small batches, so even the demo repository is read in several model calls.</summary>
public sealed class FullScanFactory : ApiFactory
{
    protected override Dictionary<string, string?> Overrides => new() { ["RepoScan:BatchChars"] = "1000", ["RepoScan:FileChars"] = "800" };
}

/// <summary>A full scan reads every source file of the repository, in batches; the next one reads only what changed.</summary>
public sealed class FullScanTests(FullScanFactory f) : IClassFixture<FullScanFactory>
{
    private const string Extra = "export function slugify(s) {\n  console.log('slugify', s);\n  return s.toLowerCase().replace(/\\s+/g, '-');\n}\n";

    private static async Task<JsonElement> ScanAsync(HttpClient owner, string url, int before)
    {
        await (await owner.Post($"{url}/scan", new { options = new { targets = new[] { "code" }, depth = "full" } })).Data();
        var done = await Http.Eventually(() => owner.GetData($"{url}/scan"), v => v.GetProperty("runs").GetArrayLength() > before
            && v.GetProperty("runs")[0].GetProperty("status").GetString() == "Completed", 120);
        return done;
    }

    [Fact]
    public async Task A_full_scan_reads_every_source_file_in_batches_and_the_next_one_only_what_changed()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        using var scope = f.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var review = scope.ServiceProvider.GetRequiredService<ReviewDbContext>();
        var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        await Http.Eventually(() => projects.CodeIndexes.AsNoTracking().FirstOrDefaultAsync(s => s.RepoId == Api.DemoSeed.RepoId), s => s?.Status == "Ready");
        await review.ScanFiles.Where(x => x.RepoId == Api.DemoSeed.RepoId).ExecuteDeleteAsync();   // no file counts as read yet
        var runsBefore = (await owner.GetData($"{url}/scan")).GetProperty("runs").GetArrayLength();

        var estimate = (await owner.GetData($"{url}/scan")).GetProperty("estimate");
        var total = estimate.GetProperty("files").GetInt32();
        Assert.True(total > 1);
        Assert.Equal(total, estimate.GetProperty("changedFiles").GetInt32());
        Assert.True(estimate.GetProperty("approxTokens").GetInt64() > 0);

        // First full scan: every source file read, in more than one model call.
        var first = await ScanAsync(owner, url, runsBefore);
        var run1 = first.GetProperty("runs")[0];
        Assert.Equal(total, run1.GetProperty("filesTotal").GetInt32());
        Assert.Equal(total, run1.GetProperty("filesRead").GetInt32());
        Assert.Equal(0, run1.GetProperty("filesUnchanged").GetInt32());
        Assert.Contains($"đã đọc {total}/{total} file", run1.GetProperty("summary").GetString());
        var run1Id = run1.GetProperty("id").GetGuid();
        var calls1 = await ReaderCalls(ai, review, run1Id);
        Assert.True(calls1 > 1, $"expected several batches, got {calls1}");
        var files = await review.ScanFiles.AsNoTracking().Where(x => x.RepoId == Api.DemoSeed.RepoId).ToListAsync();
        Assert.Equal(total, files.Count);
        Assert.All(files, x => Assert.Equal(run1Id, x.RunId));
        var codes1 = await review.Findings.AsNoTracking().Where(x => x.ReviewRunId == run1Id).Select(x => x.Code).OrderBy(x => x).ToListAsync();

        // Nothing changed: no model call, the findings stay with their codes.
        Assert.Equal(0, (await owner.GetData($"{url}/scan")).GetProperty("estimate").GetProperty("changedFiles").GetInt32());
        // An index can omit files when it reaches its limit. The commit tree still defines full-scan scope.
        var indexedPath = files.First().Path;
        await projects.CodeFiles.Where(x => x.RepoId == Api.DemoSeed.RepoId && x.Path == indexedPath).ExecuteDeleteAsync();
        var second = await ScanAsync(owner, url, runsBefore + 1);
        var run2 = second.GetProperty("runs")[0];
        Assert.Equal(total, run2.GetProperty("filesUnchanged").GetInt32());
        var run2Id = run2.GetProperty("id").GetGuid();
        Assert.Equal(0, await ReaderCalls(ai, review, run2Id));
        Assert.Equal(codes1, await review.Findings.AsNoTracking().Where(x => x.ReviewRunId == run2Id).Select(x => x.Code).OrderBy(x => x).ToListAsync());

        // A new file: only it is read; earlier codes stay, its problem gets the next code.
        var sha = (await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "develop", files = new Dictionary<string, string?> { ["lib/slug.js"] = Extra }, message = "slug" })).Data())
            .GetProperty("sha").GetString()!;
        await Http.Eventually(() => projects.CodeIndexes.AsNoTracking().FirstAsync(s => s.RepoId == Api.DemoSeed.RepoId), s => s.CommitSha == sha && s.Status == "Ready");
        Assert.Equal(1, (await owner.GetData($"{url}/scan")).GetProperty("estimate").GetProperty("changedFiles").GetInt32());
        var third = await ScanAsync(owner, url, runsBefore + 2);
        var run3 = third.GetProperty("runs")[0];
        Assert.Equal(total + 1, run3.GetProperty("filesTotal").GetInt32());
        Assert.Equal(total, run3.GetProperty("filesUnchanged").GetInt32());
        Assert.Equal(total + 1, run3.GetProperty("filesRead").GetInt32());
        var run3Id = run3.GetProperty("id").GetGuid();
        Assert.Equal(1, await ReaderCalls(ai, review, run3Id));
        var codes3 = await review.Findings.AsNoTracking().Where(x => x.ReviewRunId == run3Id).ToListAsync();
        Assert.All(codes1, c => Assert.Contains(codes3, x => x.Code == c));
        Assert.Contains(codes3, x => x.FilePath == "lib/slug.js" && !codes1.Contains(x.Code));
    }

    [Fact]
    public async Task The_cost_limit_of_a_scan_is_kept_within_bounds_and_saved_with_the_options()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        var res = await (await owner.Post($"{url}/scan", new { options = new { targets = new[] { "structure" }, depth = "full", maxCostUsd = 0.0001 }, saveAsDefault = true })).Data();
        Assert.Equal(0.05m, res.GetProperty("options").GetProperty("maxCostUsd").GetDecimal());
        Assert.Equal(0.05m, (await owner.GetData($"{url}/scan")).GetProperty("options").GetProperty("maxCostUsd").GetDecimal());
        await owner.Post($"{url}/scan", new { options = new { targets = new[] { "structure" }, depth = "full", maxCostUsd = 3 }, saveAsDefault = true });
        Assert.Equal(1.0m, (await owner.GetData($"{url}/scan")).GetProperty("defaultMaxCostUsd").GetDecimal());
    }

    private static List<Guid> Json(string s) => JsonSerializer.Deserialize<List<Guid>>(s) ?? [];

    /// <summary>Model calls that read code for the scan (the app check afterwards is a planner call).</summary>
    private static async Task<int> ReaderCalls(AiDbContext ai, ReviewDbContext review, Guid runId)
    {
        var ids = Json(await review.Runs.AsNoTracking().Where(r => r.Id == runId).Select(r => r.AgentRunsJson).FirstAsync());
        return await ai.AgentRuns.AsNoTracking().CountAsync(x => ids.Contains(x.Id) && x.Role == AgentRole.Reviewer.Name);
    }
}
