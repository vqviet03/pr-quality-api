using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>Reviews and scans run the app on its mock data: findings are reproduced, touched screens captured, and the run shows in the agent trace.</summary>
public sealed class VerifyFindingsTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static async Task<JsonElement> Screens(HttpClient c, string prId, int seconds = 120) =>
        await Http.Eventually(async () => (await c.GetData($"/v1/pulls/{prId}/evidence")).GetProperty("screens"),
            s => s.GetArrayLength() >= 2 && s.EnumerateArray().All(x => x.GetProperty("images").GetArrayLength() > 0), seconds);

    [Fact]
    public async Task A_review_runs_the_app_on_mock_data_captures_the_screens_and_checks_its_findings()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        // Desktop and phone screenshots of the touched screen, served through signed links.
        var screens = await Screens(owner, prId);
        Assert.Contains(screens.EnumerateArray(), s => s.GetProperty("name").GetString()!.Contains("390px"));
        var image = screens[0].GetProperty("images")[0];
        Assert.Equal("image/png", image.GetProperty("contentType").GetString());
        Assert.True((await owner.GetAsync(image.GetProperty("url").GetString())).IsSuccessStatusCode);

        // The debug-log finding was checked by running the app: its evidence names the run.
        var debug = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("title").GetString()!.StartsWith("Log debug"));
        var detail = await owner.GetData($"/v1/findings/{debug.GetProperty("id").GetString()}");
        Assert.Contains(detail.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("type").GetString() == "run" && e.GetProperty("name").GetString()!.Contains("chạy app", StringComparison.OrdinalIgnoreCase));

        // The run is part of the review's agent trace, next to the AI calls.
        var runId = (await owner.GetData($"/v1/pulls/{prId}")).GetProperty("latestRun").GetProperty("id").GetString();
        var trace = (await owner.GetData($"/v1/agent-runs?subject=review_run:{runId}")).EnumerateArray().ToList();
        var runner = Assert.Single(trace, t => t.GetProperty("role").GetString() == "runner");
        Assert.Contains(runner.GetProperty("steps").EnumerateArray(), s => s.GetProperty("kind").GetString() == "start");
        Assert.Contains(trace, t => t.GetProperty("role").GetString() == "reviewer");
    }

    [Fact]
    public async Task A_repository_scan_also_runs_the_app_and_captures_the_main_screens()
    {
        var (owner, _) = await Flows.Reviewed(f);
        await owner.Post($"/v1/repos/{Api.DemoSeed.RepoId}/scan");
        // Scans live on the project's Scan tab.
        var scan = await Http.Eventually(() => owner.GetData($"/v1/repos/{Api.DemoSeed.RepoId}/scan"), x => x.GetProperty("scanId").ValueKind == JsonValueKind.String, 120);
        var screens = await Screens(owner, scan.GetProperty("scanId").GetString()!, 180);
        Assert.True(screens.GetArrayLength() >= 2);
        // The scan's own status stays its own; the app check reports apart and says when it is done.
        var done = await Http.Eventually(() => owner.GetData($"/v1/repos/{Api.DemoSeed.RepoId}/scan"), x => !x.GetProperty("runs")[0].GetProperty("verifying").GetBoolean(), 60);
        var run = done.GetProperty("runs")[0];
        Assert.StartsWith("Đã chạy thử trên dữ liệu mock", run.GetProperty("verificationDetail").GetString());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("statusDetail").ValueKind);
    }
}
