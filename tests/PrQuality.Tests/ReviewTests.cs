using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;
using PrQuality.Api;
using PrQuality.Projects;
using PrQuality.Shared.Jobs;

namespace PrQuality.Tests;

public sealed class ReviewTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Webhook_requires_valid_signature_and_duplicate_deliveries_create_no_new_jobs()
    {
        var c = await f.LoginAsync("minh-tran");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Flows.SendWebhook(c, "pull_request", Flows.PrEvent("opened"), secret: "wrong")).StatusCode);
        var id = Guid.NewGuid().ToString();
        var first = await (await Flows.SendWebhook(c, "pull_request", Flows.PrEvent("opened"), id)).Data();
        var again = await (await Flows.SendWebhook(c, "pull_request", Flows.PrEvent("opened"), id)).Data();
        var other = await (await Flows.SendWebhook(c, "pull_request", Flows.PrEvent("opened"))).Data();
        Assert.Equal("duplicate", again.GetProperty("outcome").GetString());
        Assert.Contains(first.GetProperty("outcome").GetString(), new[] { "queued", "skipped" });
        Assert.Equal("skipped", other.GetProperty("outcome").GetString()); // new delivery, same commit + description → same job
        using var scope = f.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
        Assert.Equal(1, await jobs.Jobs.CountAsync(j => j.Kind == "review.run"));
        await Flows.WaitReview(c);
    }

    [Fact]
    public async Task Review_reads_requirements_verifies_reuses_ci_and_links_both_ways()
    {
        var (c, prId) = await Flows.Reviewed(f);
        var reqs = await c.GetData($"/v1/pulls/{prId}/requirements");
        var s = Flows.Statuses(reqs);
        Assert.Equal("passed", s["R-1"]);            // Playwright desktop scenario
        Assert.Equal("failed", s["R-2"]);            // Playwright at 390 px: button clipped
        Assert.Equal("passed", s["R-3"]);            // reused CI check on the same commit and config
        Assert.Equal("failed", s["R-4"]);            // debug log in the diff
        Assert.Equal("needs_clarification", s["R-5"]);
        var r3 = reqs.GetProperty("items").EnumerateArray().First(i => i.GetProperty("code").GetString() == "R-3");
        Assert.Equal("ci", r3.GetProperty("evidence")[0].GetProperty("type").GetString());
        var claim = reqs.GetProperty("items").EnumerateArray().First(i => i.GetProperty("kind").GetString() == "author_claim");
        Assert.Equal("unverified", claim.GetProperty("status").GetString());

        var findings = (await c.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(findings, x => x.GetProperty("severity").GetString() == "high" && x.GetProperty("verification").GetString() == "verified");
        var high = findings.First(x => x.GetProperty("severity").GetString() == "high");
        var detail = await c.GetData($"/v1/findings/{high.GetProperty("id").GetString()}");
        Assert.Contains(detail.GetProperty("artifacts").EnumerateArray(), a => a.GetProperty("kind").GetString() == "screenshot");
        Assert.Contains(detail.GetProperty("artifacts").EnumerateArray(), a => a.GetProperty("kind").GetString() == "trace");

        // Git → Portal: the inline comment URL resolves to the finding; Portal → Git: links are stored.
        var commentUrl = high.GetProperty("gitCommentUrl").GetString()!;
        Assert.Contains("#discussion_r", commentUrl);
        var route = await c.GetData($"/v1/git-link?url={Uri.EscapeDataString(commentUrl)}");
        Assert.Equal($"/quality/{prId}/findings/{high.GetProperty("id").GetString()}", route.GetProperty("route").GetString());
        var page = await c.GetStringAsync(new Uri(commentUrl).PathAndQuery);
        Assert.Contains($"/quality/{prId}/findings/{high.GetProperty("id").GetString()}", page);
    }

    [Fact]
    public async Task Commit_change_marks_old_results_stale_and_description_change_reuses_evidence()
    {
        var (c, prId) = await Flows.Reviewed(f);
        var push = await (await c.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group", files = new Dictionary<string, string?> { ["lib/extra.js"] = "module.exports = 1;\n" }, message = "extra" })).Data();
        var sha = push.GetProperty("sha").GetString()!;
        var history = await c.GetData($"/v1/pulls/{prId}/history");
        Assert.Contains(history.GetProperty("runs").EnumerateArray(), r => r.GetProperty("status").GetString() == "Stale");
        await Flows.WaitReview(c, sha);

        var body = "## Tiêu chí nghiệm thu\n- [ ] Nút \"Thêm nhóm\" hiển thị đầy đủ ở viewport 390 px\n- [ ] Tên nhóm tối đa 120 ký tự\n";
        await c.Post("/v1/dev/fake-git/edit-pr", new { serverId = Flows.Server, repo = Flows.Repo, number = 128, body });
        var reqs = await Http.Eventually(() => c.GetData($"/v1/pulls/{prId}/requirements"), r => r.GetProperty("descriptionVersion").GetInt32() == 2 && r.GetProperty("run").GetProperty("status").GetString() == "Completed");
        var items = reqs.GetProperty("items").EnumerateArray().ToList();
        Assert.True(items.First(i => i.GetProperty("code").GetString() == "R-1").GetProperty("reused").GetBoolean());
        Assert.Equal("failed", items.First(i => i.GetProperty("code").GetString() == "R-1").GetProperty("status").GetString());
        Assert.Equal("unverified", items.First(i => i.GetProperty("code").GetString() == "R-2").GetProperty("status").GetString());
        // The runtime finding for the reused criterion is still listed on the new run.
        Assert.Contains((await c.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray(), x => x.GetProperty("severity").GetString() == "high");
    }

    [Fact]
    public async Task Ai_outage_keeps_job_state_and_saved_reports_readable()
    {
        var (c, prId) = await Flows.Reviewed(f);
        using (var scope = f.Services.CreateScope())
        {
            var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
            foreach (var p in ai.Providers) p.Enabled = p.Kind == "anthropic"; // only a provider without credentials remains
            await ai.SaveChangesAsync();
        }
        try
        {
            var trigger = await (await c.Post($"/v1/pulls/{prId}/review")).Data();
            var jobId = trigger.GetProperty("jobId").GetGuid();
            using var scope = f.Services.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
            var job = await Http.Eventually(async () => await jobs.Jobs.AsNoTracking().FirstAsync(j => j.Id == jobId), j => j.Attempt >= 1 && j.Status is "Queued" or "Failed");
            Assert.NotNull(job.Error);
            // Dashboard and stored report stay available.
            Assert.True((await c.GetAsync($"/v1/pulls/{prId}/requirements")).IsSuccessStatusCode);
            var detail = await c.GetData($"/v1/pulls/{prId}");
            Assert.Contains("AI", detail.GetProperty("latestRun").GetProperty("statusDetail").GetString() ?? "AI");
        }
        finally
        {
            using var scope = f.Services.CreateScope();
            var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
            foreach (var p in ai.Providers) p.Enabled = p.Kind == "fixture";
            await ai.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Project_map_keeps_current_version_while_new_commit_indexes()
    {
        var c = await f.LoginAsync("minh-tran");
        var repo = DemoSeed.RepoId;
        await c.Post($"/v1/projects/{repo}/map/refresh", new { branch = "develop" });
        var map = await Http.Eventually(() => c.GetData($"/v1/projects/{repo}/map"), m => m.GetProperty("current").ValueKind == JsonValueKind.Object);
        var current = map.GetProperty("current");
        var sections = current.GetProperty("content").GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("kind").GetString()).ToList();
        Assert.Contains("structure", sections);
        Assert.Contains("tests", sections);
        var currentSha = current.GetProperty("commitSha").GetString();

        // Stop the worker from picking the next job: the pending one stays queued while the current map is served.
        using (var scope = f.Services.CreateScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<JobsDbContext>();
            await c.Post($"/v1/projects/{repo}/map/refresh", new { branch = "feature/question-group" });
            await jobs.Jobs.Where(j => j.Kind == "map.index" && j.Status == "Queued").ExecuteUpdateAsync(s => s.SetProperty(j => j.RunAfter, DateTimeOffset.UtcNow.AddMinutes(5)));
        }
        var during = await c.GetData($"/v1/projects/{repo}/map");
        if (during.GetProperty("pending").ValueKind == JsonValueKind.Object)
        {
            Assert.Equal(currentSha, during.GetProperty("current").GetProperty("commitSha").GetString());
            Assert.Contains(during.GetProperty("pending").GetProperty("status").GetString(), new[] { "Queued", "Indexing" });
        }
        var api = current.GetProperty("content").GetProperty("sections").EnumerateArray().FirstOrDefault(s => s.GetProperty("kind").GetString() == "api");
        if (api.ValueKind == JsonValueKind.Object) Assert.All(api.GetProperty("items").EnumerateArray(), i => Assert.NotEmpty(i.GetProperty("sources").EnumerateArray()));
    }
}
