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

        var status = await Http.Eventually(() => owner.GetData($"/v1/repos/{Api.DemoSeed.RepoId}/scan"),
            v => v.GetProperty("runs").EnumerateArray().Any(r => r.GetProperty("status").GetString() == "Completed"), 120);
        var scanId = status.GetProperty("scanId").GetString();
        // Not a pull request: kept out of the PR list.
        Assert.DoesNotContain((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == scanId);
        Assert.Equal(0, (await owner.GetData($"/v1/pulls/{scanId}")).GetProperty("pr").GetProperty("number").GetInt32());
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
        // Not tracked only means no automatic reviews: it stays in the list, and the tracked filter leaves it out.
        Assert.Contains((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        Assert.DoesNotContain((await owner.GetData("/v1/pulls?tracking=tracked")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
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
        // Not tracked only means no automatic reviews: it stays in the list, and the tracked filter leaves it out.
        Assert.Contains((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        Assert.DoesNotContain((await owner.GetData("/v1/pulls?tracking=tracked")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
        // Syncing it again does not drop it from the list once a person has put it back.
        await (await owner.Post($"/v1/pulls/{prId}/review")).Data();
        await sync.UpsertAsync(repo, info, false, default);
        Assert.Contains((await owner.GetData("/v1/pulls")).GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetString() == prId);
    }

    [Fact]
    public async Task Repository_admins_schedule_scans_others_can_only_see_them()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var dev = await f.LoginAsync("linh-nguyen");
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        Assert.Equal("manual", (await owner.GetData($"{url}/scan")).GetProperty("settings").GetProperty("schedule").GetString());
        Assert.Equal("action_denied", await (await dev.Put($"{url}/scan-settings", new { schedule = "daily", hour = 2, weekday = 1 })).ErrorCode());
        Assert.Equal("invalid_schedule", await (await owner.Put($"{url}/scan-settings", new { schedule = "hourly", hour = 2, weekday = 1 })).ErrorCode());
        var next = (await (await owner.Put($"{url}/scan-settings", new { schedule = "weekly", hour = 3, weekday = 1, timeZone = "Asia/Ho_Chi_Minh" })).Data()).GetProperty("nextRunAt").GetDateTimeOffset();
        var local = next.ToOffset(TimeSpan.FromHours(7));
        Assert.Equal(DayOfWeek.Monday, local.DayOfWeek);
        Assert.Equal(3, local.Hour);
        var view = await dev.GetData($"{url}/scan");
        Assert.False(view.GetProperty("canScan").GetBoolean());
        Assert.Equal("weekly", view.GetProperty("settings").GetProperty("schedule").GetString());
        await (await owner.Put($"{url}/scan-settings", new { schedule = "manual", hour = 3, weekday = 1 })).Data();
        Assert.Equal(JsonValueKind.Null, (await owner.GetData($"{url}/scan")).GetProperty("nextRunAt").ValueKind);
    }

    [Fact]
    public void Next_scheduled_scan_is_computed_in_the_repository_time_zone()
    {
        var repo = new PrQuality.Projects.Repository { ScanSchedule = "daily", ScanHour = 2, ScanTimeZone = "Asia/Ho_Chi_Minh" };
        var now = new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero);  // 08:00 in Vietnam
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 19, 0, 0, TimeSpan.Zero), PrQuality.Projects.RepoScan.NextRun(repo, now)); // 02:00 next day local
        repo.ScanSchedule = "manual";
        Assert.Null(PrQuality.Projects.RepoScan.NextRun(repo, now));
    }
}
