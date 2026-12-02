using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>The review agent writes tests for criteria no scenario covers, runs the project on the runner and keeps the evidence.</summary>
public sealed class GeneratedTestsTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Agent_writes_ui_api_and_terminal_tests_runs_the_app_and_saves_screenshots_requests_and_logs()
    {
        var (c, prId) = await Flows.Reviewed(f);
        var body = "## Tiêu chí nghiệm thu\n" +
                   "- [ ] API GET /api/questions trả 200\n" +
                   "- [ ] Lệnh `node --version` chạy được\n" +
                   "- [ ] Trang chủ có nút \"Nhập từ ngân hàng câu hỏi\"\n" +
                   "- [ ] API GET /api/khong-co trả 404\n";
        await c.Post("/v1/dev/fake-git/edit-pr", new { serverId = Flows.Server, repo = Flows.Repo, number = 128, body });
        var ev = await Http.Eventually(async () =>
        {
            var reqs = await c.GetData($"/v1/pulls/{prId}/requirements");
            return reqs.GetProperty("run").GetProperty("status").GetString() == "Completed" && reqs.GetProperty("descriptionVersion").GetInt32() == 2 ? await c.GetData($"/v1/pulls/{prId}/evidence") : default;
        }, e => e.ValueKind == JsonValueKind.Object, 180);

        var criteria = ev.GetProperty("criteria").EnumerateArray().ToDictionary(x => x.GetProperty("text").GetString()!);
        string Status(string text) => criteria.First(k => k.Key.Contains(text)).Value.GetProperty("status").GetString()!;
        Assert.Equal("passed", Status("GET /api/questions"));
        Assert.Equal("passed", Status("node --version"));
        Assert.Equal("passed", Status("Nhập từ ngân hàng"));
        Assert.Equal("failed", Status("/api/khong-co"));   // the app answers 200: a real failure, reported as a finding
        Assert.All(criteria.Values, x => Assert.Contains(x.GetProperty("evidence").EnumerateArray(), e => e.GetProperty("name").GetString()!.StartsWith("[AI]") || e.GetProperty("type").GetString() != "run"));

        // Evidence kept per kind: screenshot for the screen, request/response for the API, input/output log for the command.
        var kinds = ev.GetProperty("runs")[0].GetProperty("artifacts").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).ToHashSet();
        Assert.Contains("screenshot", kinds);
        Assert.Contains("http", kinds);
        Assert.Contains("log", kinds);
        Assert.Contains((await c.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray(), x => x.GetProperty("title").GetString()!.Contains("/api/khong-co"));
    }

    [Fact]
    public void Tests_the_agent_writes_are_checked_before_they_run()
    {
        var rc = new PrQuality.Runner.RuntimeConfig();
        var codes = new HashSet<string> { "R-1" };
        PrQuality.Review.GeneratedTest T(string kind, string? path = null, string? command = null, string code = "R-1") =>
            new(code, "t", kind, path, null, null, "GET", path, null, null, command, null, null, null);
        var ok = PrQuality.Review.GeneratedTests.Clean([T("http", "/api/x"), T("playwright", "/"), T("command", command: "npm test")], codes, rc);
        Assert.Equal(3, ok.Count);
        Assert.All(ok, g => Assert.StartsWith("[AI]", g.Name));
        // Other hosts, unknown kinds or criteria, and multi-line commands are dropped.
        Assert.Empty(PrQuality.Review.GeneratedTests.Clean([T("http", "https://evil.example/x"), T("http", "//evil/x"), T("shell", "/"), T("http", "/x", code: "R-9"), T("command", command: "a\nb")], codes, rc));
    }
}
