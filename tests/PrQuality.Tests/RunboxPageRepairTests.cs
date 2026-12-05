using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>
/// A page that does not work although the app started: the agent opens it in the browser, reads the client code, fixes the mock
/// and the scenario runs again; a blank page is never graded as passed; a change already tried is refused.
/// </summary>
public sealed class RunboxPageRepairTests(ConfiguredRunnerFactory factory) : IClassFixture<ConfiguredRunnerFactory>
{
    // The page reads me.orgs and maps over it: a mock with the wrong shape (a list) crashes it before anything shows.
    private const string App = """
        require('node:http').createServer((req, res) => {
            if (req.url === '/health') { res.end('ready'); return; }
            if (req.url.startsWith('/api/')) { res.writeHead(503).end(); return; }
            res.setHeader('content-type', 'text/html');
            res.end('<div id="shell"></div><script>fetch("/api/me").then(r=>r.json()).then(me=>{const el=document.createElement("div");el.id="output";el.textContent=me.orgs.map(o=>o.name).join(", ");document.querySelector("#shell").append(el);fetch("https://avatars.example.com/u/1").catch(()=>{})})</script>');
        }).listen(process.env.PORT);
        """;

    [Fact]
    public async Task A_page_left_blank_by_a_wrong_mock_is_repaired_by_the_agent_and_the_scenario_passes()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var (git, commit) = await HeadAsync(scope, pr);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        files["server.js"] = App;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            var scenario = await ScenarioAsync(scope, new { route = "/", readySelector = "#output", dataTimeoutMs = 5000, steps = Array.Empty<object>() });
            var opened = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data();
            var id = opened.GetProperty("id").GetString();
            var done = await UntilAsync(owner, id, "Passed", "Error", "Failed");
            Assert.True(done.GetProperty("run").GetProperty("status").GetString() == "Passed", done.GetRawText() + (await owner.GetData($"/v1/runs/{id}/logs")).GetRawText());

            // What the agent did is in the run's terminal: it looked at the page, changed the mock with a reason, looked again.
            var logs = (await owner.GetData($"/v1/runs/{id}/logs")).GetRawText();
            Assert.Contains("agent.browse", logs);
            Assert.Contains("agent.browse_result", logs);
            Assert.Contains("agent.mocks", logs);

            // The run shows the mock as it was fixed: the shape the page reads.
            var me = Assert.Single(done.GetProperty("mocks").EnumerateArray(), m => m.GetProperty("path").GetString() == "/api/me");
            Assert.Contains("orgs", me.GetProperty("body").GetString());

            // Proven by the scenario, so remembered for the repository's next runs.
            var repoId = await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Pulls.Where(p => p.Id == Guid.Parse(pr)).Select(p => p.RepoId).SingleAsync();
            var env = await owner.GetData($"/v1/repos/{repoId}/runbox-env");
            Assert.Contains(env.GetProperty("profile").GetProperty("mocks").EnumerateArray(), m => m.GetProperty("path").GetString() == "/api/me" && m.GetProperty("body").GetString()!.Contains("orgs"));
            Assert.Contains(env.GetProperty("history").EnumerateArray(), h => h.GetProperty("kind").GetString() == "repaired");
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_repair_that_gets_the_page_past_its_stuck_screen_is_kept_even_if_the_scenario_still_fails()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var (git, commit) = await HeadAsync(scope, pr);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        files["server.js"] = App;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            // The scenario waits for an element this page never has: it fails either way, but the page got further after the repair.
            var scenario = await ScenarioAsync(scope, new { route = "/", readySelector = "#not-on-this-page", dataTimeoutMs = 4000, steps = Array.Empty<object>() });
            var opened = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data();
            var id = opened.GetProperty("id").GetString();
            var done = await UntilAsync(owner, id, "Passed", "Error", "Failed");
            var logs = (await owner.GetData($"/v1/runs/{id}/logs")).GetRawText();
            Assert.Contains("agent.mocks", logs);
            Assert.DoesNotContain("không làm trang tốt hơn", logs);
            var me = Assert.Single(done.GetProperty("mocks").EnumerateArray(), m => m.GetProperty("path").GetString() == "/api/me");
            Assert.Contains("orgs", me.GetProperty("body").GetString());
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_blank_page_is_never_graded_as_passed()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var (git, commit) = await HeadAsync(scope, pr);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        // Nothing to fix in the environment: the page itself renders nothing.
        files["server.js"] = """
            require('node:http').createServer((req, res) => {
                if (req.url === '/health') { res.end('ready'); return; }
                res.setHeader('content-type', 'text/html');
                res.end('<div id="root"></div>');
            }).listen(process.env.PORT);
            """;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            // No steps and no ready element: before, such a scenario "passed" on a blank screen.
            var scenario = await ScenarioAsync(scope, new { route = "/", dataTimeoutMs = 3000, steps = Array.Empty<object>() });
            var opened = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data();
            var done = await UntilAsync(owner, opened.GetProperty("id").GetString(), "Passed", "Error", "Failed");
            Assert.NotEqual("Passed", done.GetProperty("run").GetProperty("status").GetString());
            var result = done.GetProperty("run").GetProperty("results")[0];
            Assert.NotEqual("passed", result.GetProperty("status").GetString());
            Assert.Contains(result.GetProperty("steps").EnumerateArray(), s => s.GetProperty("name").GetString() == "Trang hiển thị nội dung");
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_change_already_tried_is_refused_and_a_change_needs_its_evidence()
    {
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var runner = sp.GetRequiredService<IRunner>();
        var files = new Dictionary<string, string> { ["server.js"] = App };
        await runner.PrepareAsync("pagetest-repeat", files, default);
        var rc = new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/health" };
        var tools = new RunboxWorkspaceTools(runner, sp.GetRequiredService<RunboxBooter>(), "pagetest-repeat", rc, r => r, false, t => t, new AppOutput(), files, null);
        var change = JsonSerializer.SerializeToElement(new { mocks = new[] { new { id = "me", target = "app-api", method = "GET", path = "/api/me", status = 200, body = "{\"orgs\":[]}" } }, reason = "GET /api/me no_mock" });

        Assert.StartsWith("Error", await tools.HandleAsync("set_mocks", JsonSerializer.SerializeToElement(new { mocks = new[] { new { id = "x", path = "/x" } } }), default));
        Assert.StartsWith("Mocks now: 1", await tools.HandleAsync("set_mocks", change, default));
        Assert.Contains("already tried", await tools.HandleAsync("set_mocks", change, default));
        Assert.Equal("/api/me", Assert.Single(tools.Current.Mocks).Path);
    }

    private static async Task<(FakeGitDbContext Git, FakeCommit Commit)> HeadAsync(IServiceScope scope, string pr)
    {
        var project = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var sha = await project.Pulls.Where(p => p.Id == Guid.Parse(pr)).Select(p => p.HeadSha).SingleAsync();
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        return (git, await git.Commits.SingleAsync(c => c.Sha == sha));
    }

    private static async Task<Guid> ScenarioAsync(IServiceScope scope, object config)
    {
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var scenario = new CheckScenario { Id = Guid.NewGuid(), RepoId = DemoSeed.RepoId, Name = "Trang chính", Kind = "playwright", ConfigJson = JsonSerializer.Serialize(config) };
        db.Scenarios.Add(scenario);
        await db.SaveChangesAsync();
        return scenario.Id;
    }

    private static Task<JsonElement> UntilAsync(HttpClient client, string? id, params string[] statuses) =>
        Http.Eventually(() => client.GetData($"/v1/runs/{id}"), x => statuses.Contains(x.GetProperty("run").GetProperty("status").GetString()), 180);
}
