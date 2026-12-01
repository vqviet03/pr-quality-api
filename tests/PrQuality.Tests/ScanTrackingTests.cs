using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Projects;

namespace PrQuality.Tests;

/// <summary>The full-repository scan, the PR tracked list and the Git state of pull requests.</summary>
public sealed class ScanTrackingTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Repository_scan_finds_issues_without_a_pull_request_and_proposes_ai_solutions_that_never_commit_to_the_default_branch()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");
        Assert.Equal("action_denied", await (await reader.Post($"/v1/repos/{Api.DemoSeed.RepoId}/scan")).ErrorCode());
        // A developer with write access codes and reviews, but scanning the project is for the repository's owner (Git admin).
        var dev = await f.LoginAsync("linh-nguyen");
        Assert.Equal("action_denied", await (await dev.Post($"/v1/repos/{Api.DemoSeed.RepoId}/scan")).ErrorCode());
        await (await owner.Post($"/v1/repos/{Api.DemoSeed.RepoId}/scan")).Data();

        var scan = await Http.Eventually(async () => (await owner.GetData("/v1/pulls?state=all")).GetProperty("items").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("kind").GetString() == "repo_scan" && p.GetProperty("review").ValueKind == JsonValueKind.Object && p.GetProperty("review").GetProperty("status").GetString() == "Completed"),
            p => p.ValueKind == JsonValueKind.Object, 120);
        Assert.Equal(0, scan.GetProperty("number").GetInt32());
        var scanId = scan.GetProperty("id").GetString();
        var findings = (await owner.GetData($"/v1/pulls/{scanId}/findings")).GetProperty("items").EnumerateArray().ToList();
        Assert.NotEmpty(findings);
        Assert.All(findings, x => Assert.StartsWith("S-", x.GetProperty("code").GetString()));

        // No diff for a scan: the flagged blocks are listed apart, with their explanation.
        var diff = await owner.GetData($"/v1/pulls/{scanId}/diff");
        Assert.Equal(0, diff.GetProperty("files").GetArrayLength());
        Assert.True(diff.GetProperty("elsewhere").GetArrayLength() > 0);

        // Solutions were proposed for the severe findings by the AI, with no author.
        var sols = await Http.Eventually(() => owner.GetData($"/v1/pulls/{scanId}/solutions"), l => l.GetArrayLength() > 0 && l.EnumerateArray().All(s => s.GetProperty("status").GetString() != "Proposing"), 90);
        Assert.All(sols.EnumerateArray(), s => Assert.Equal("ai", s.GetProperty("author").GetProperty("kind").GetString()));
        var sol = await owner.GetData($"/v1/solutions/{sols[0].GetProperty("id").GetString()}");
        var commit = sol.GetProperty("publishOptions").EnumerateArray().First(o => o.GetProperty("action").GetString() == "commit");
        Assert.False(commit.GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task A_pull_request_can_be_removed_from_the_tracked_list_and_added_back()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");
        Assert.Equal("action_denied", await (await reader.DeleteAsync($"/v1/pulls/{prId}/tracking")).ErrorCode());
        await (await owner.DeleteAsync($"/v1/pulls/{prId}/tracking")).Data();
        Assert.DoesNotContain((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        Assert.Contains((await owner.GetData("/v1/pulls?tracking=untracked")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        // Still readable by link, with its state on Git.
        var detail = await owner.GetData($"/v1/pulls/{prId}");
        Assert.False(detail.GetProperty("pr").GetProperty("tracked").GetBoolean());
        Assert.Equal("open", detail.GetProperty("pr").GetProperty("state").GetString());
        await (await owner.Post($"/v1/pulls/{prId}/tracking")).Data();
        Assert.Contains((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
    }

    [Fact]
    public async Task A_merged_pull_request_leaves_the_tracked_list_and_a_manual_run_brings_it_back()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        using var scope = f.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<Projects.ProjectsDbContext>();
        var sync = scope.ServiceProvider.GetRequiredService<Projects.PrSyncService>();
        var pr = await projects.Pulls.AsNoTracking().FirstAsync(p => p.Id == Guid.Parse(prId));
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == pr.RepoId);
        var info = new Projects.Git.GitPullInfo(pr.Number, pr.Title, pr.Body, pr.AuthorGitId, pr.AuthorLogin, pr.AuthorName, pr.HeadBranch, pr.BaseBranch, pr.HeadSha, pr.BaseSha,
            "merged", false, pr.CreatedAt, pr.UpdatedAt, pr.HtmlUrl, []);
        await sync.UpsertAsync(repo, info, false, default);
        Assert.DoesNotContain((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        // Syncing it again does not drop it from the list once a person has put it back.
        await (await owner.Post($"/v1/pulls/{prId}/review")).Data();
        await sync.UpsertAsync(repo, info, false, default);
        Assert.Contains((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
    }
}
