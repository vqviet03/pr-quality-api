using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Projects.Git;

namespace PrQuality.Tests;

/// <summary>What a scan covers is chosen before it runs; old closed pull requests are not imported.</summary>
public sealed class ScanOptionsTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_scan_covers_only_the_chosen_folders_focus_and_depth_and_can_save_them_as_default()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        var before = await owner.GetData($"{url}/scan");
        Assert.Contains("debug_leftovers", before.GetProperty("focusAreas").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("standard", before.GetProperty("options").GetProperty("depth").GetString());

        Assert.Equal("branch_not_found", await (await owner.Post($"{url}/scan", new { options = new { branch = "khong-co" } })).ErrorCode());
        Assert.Equal("invalid_branch", await (await owner.Post($"{url}/scan", new { options = new { branch = "../x" } })).ErrorCode());
        var queued = await (await owner.Post($"{url}/scan", new
        {
            options = new { paths = new[] { "lib/", "../etc" }, focus = new[] { "debug_leftovers", "nonsense" }, depth = "quick" }, saveAsDefault = true,
        })).Data();
        Assert.Equal(["lib/"], queued.GetProperty("options").GetProperty("paths").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["debug_leftovers"], queued.GetProperty("options").GetProperty("focus").EnumerateArray().Select(x => x.GetString()!));

        var done = await Http.Eventually(() => owner.GetData($"{url}/scan"), v => v.GetProperty("runs").EnumerateArray().Any(r => r.GetProperty("status").GetString() == "Completed"), 120);
        var run = done.GetProperty("runs").EnumerateArray().First(r => r.GetProperty("status").GetString() == "Completed");
        Assert.Contains("lib/", run.GetProperty("summary").GetString());
        Assert.Contains("quick", run.GetProperty("summary").GetString());
        var findings = (await owner.GetData($"/v1/pulls/{done.GetProperty("scanId").GetString()}/findings")).GetProperty("items").EnumerateArray();
        Assert.All(findings, x => Assert.StartsWith("lib/", x.GetProperty("filePath").GetString() ?? "lib/"));
        // Saved as the default for the next scans (and the schedule).
        Assert.Equal("quick", done.GetProperty("options").GetProperty("depth").GetString());
    }

    [Fact]
    public async Task A_pull_request_closed_before_the_app_knew_it_is_not_imported()
    {
        var (owner, _) = await Flows.Reviewed(f);
        using (var scope = f.Services.CreateScope())
        {
            var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
            var repo = git.Repos.First(r => r.FullName == Flows.Repo);
            var open = git.Pulls.First(p => p.RepoId == repo.Id);
            git.Pulls.Add(new FakePull
            {
                RepoId = repo.Id, Number = 7, Title = "Old merged change", AuthorLogin = open.AuthorLogin, HeadBranch = open.HeadBranch, BaseBranch = open.BaseBranch,
                State = "closed", CreatedAt = DateTimeOffset.UtcNow.AddYears(-1), UpdatedAt = DateTimeOffset.UtcNow.AddYears(-1),
            });
            await git.SaveChangesAsync();
        }
        await owner.Post("/v1/dev/fake-git/pr-event", new { serverId = Flows.Server, repo = Flows.Repo, number = 7, action = "closed" });
        Assert.DoesNotContain((await owner.GetData("/v1/pulls?state=all")).GetProperty("items").EnumerateArray(), p => p.GetProperty("number").GetInt32() == 7);
    }

    [Fact]
    public async Task A_scan_reads_the_project_requirements_from_its_documents_and_maps_its_structure()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var doc = "# Yêu cầu sản phẩm\n\n## Yêu cầu\n- Trang tạo bài tập có nút \"Thêm câu hỏi\"\n- API POST /api/groups tạo nhóm mới\n- Giáo viên xuất bài tập ra PDF\n";
        await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "develop", files = new Dictionary<string, string?> { ["docs/yeu-cau.md"] = doc }, message = "docs" });
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        await (await owner.Post($"{url}/scan", new { options = new { targets = new[] { "requirements", "structure" } } })).Data();
        var done = await Http.Eventually(() => owner.GetData($"{url}/scan"), v => v.GetProperty("runs").EnumerateArray().Any(r => r.GetProperty("status").GetString() == "Completed"
            && (r.GetProperty("summary").GetString() ?? "").Contains("requirements")), 120);
        var scanId = done.GetProperty("scanId").GetString();
        // Requirements from the document, each with a verdict against the code (as a PR's criteria).
        var reqs = (await owner.GetData($"/v1/pulls/{scanId}/requirements")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, reqs.Count);
        Assert.All(reqs, r => Assert.StartsWith("Y-", r.GetProperty("code").GetString()));
        Assert.Contains(reqs, r => r.GetProperty("text").GetString()!.Contains("Thêm câu hỏi"));
        Assert.All(reqs, r => Assert.False(string.IsNullOrEmpty(r.GetProperty("rationale").GetString())));
        // Structure: a project map was requested for the scanned commit.
        var map = await Http.Eventually(() => owner.GetData($"/v1/projects/{Api.DemoSeed.RepoId}/map"), m => m.ValueKind == JsonValueKind.Object, 60);
        Assert.Equal(JsonValueKind.Object, map.ValueKind);
    }
}
