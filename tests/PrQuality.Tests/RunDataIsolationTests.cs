using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Git;

namespace PrQuality.Tests;

public sealed class RunDataIsolationTests(ConfiguredRunnerFactory factory) : IClassFixture<ConfiguredRunnerFactory>
{
    [Fact]
    public async Task A_shared_browser_check_generates_mocks_and_serves_them_to_the_page()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var (git, commit) = await HeadAsync(scope, pr);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        files["server.js"] = """
            require('node:http').createServer((req, res) => {
                if (req.url === '/health') { res.end('ready'); return; }
                if (req.url === '/api/dependency') { res.writeHead(503).end(); return; }
                res.setHeader('content-type', 'text/html');
                res.end('<div id="shell"></div><script>fetch("/api/dependency").then(r=>r.json()).then(rows=>{setTimeout(()=>{const el=document.createElement("div");el.id="output";el.textContent=rows[0].title;const offscreen=document.createElement("button");offscreen.id="offscreen";offscreen.style="position:absolute;left:2000px";offscreen.textContent="Control";el.append(offscreen);document.querySelector("#shell").append(el)},1250)})</script>');
            }).listen(process.env.PORT);
            """;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            var scenario = await ScenarioAsync(scope, "playwright", new { route = "/", readySelector = "#output", dataTimeoutMs = 5000, steps = Array.Empty<object>() });
            var opened = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data();
            var id = opened.GetProperty("id").GetString();
            var reader = await factory.LoginAsync("an-pham");
            var done = await UntilAsync(owner, id, "Passed", "Error", "Failed");
            Assert.Equal("Passed", done.GetProperty("run").GetProperty("status").GetString());
            Assert.Contains((await reader.GetData($"/v1/runs/{id}")).GetProperty("mocks").EnumerateArray(), m => m.GetProperty("path").GetString() == "/api/dependency");
            var image = Assert.Single(done.GetProperty("artifacts").EnumerateArray(), a => a.GetProperty("kind").GetString() == "screenshot");
            Assert.Equal("ready", image.GetProperty("visual").GetProperty("status").GetString());
            Assert.Contains("Trial playwright", image.GetProperty("visual").GetProperty("purpose").GetString());
            Assert.Contains("Trial playwright", image.GetProperty("visual").GetProperty("caption").GetString());

            var layout = await ScenarioAsync(scope, "playwright", new
            {
                route = "/", readySelector = "#output", dataTimeoutMs = 5000,
                steps = new[] { new { action = "expectVisibleInViewport", selector = "#offscreen" } },
            });
            var layoutRun = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { layout } })).Data();
            var layoutResult = await UntilAsync(owner, layoutRun.GetProperty("id").GetString(), "Passed", "Error", "Failed");
            var visual = layoutResult.GetProperty("run").GetProperty("results")[0].GetProperty("visual");
            Assert.Equal("issues", visual.GetProperty("status").GetString());
            Assert.Contains(visual.GetProperty("issues").EnumerateArray(), issue => issue.GetString()!.Contains("viewport"));

            var incomplete = await ScenarioAsync(scope, "playwright", new { route = "/", readySelector = "#never-ready", dataTimeoutMs = 5000 });
            var blocked = await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { incomplete } })).Data();
            var checkedRun = await UntilAsync(owner, blocked.GetProperty("id").GetString(), "Passed", "Error", "Failed");
            Assert.DoesNotContain(checkedRun.GetProperty("artifacts").EnumerateArray(), a => a.GetProperty("kind").GetString() == "screenshot");
            Assert.Equal("unusable", checkedRun.GetProperty("run").GetProperty("results")[0].GetProperty("visual").GetProperty("status").GetString());
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Private_check_reuses_encrypted_inputs_and_guards_runs_logs_traces_and_evidence()
    {
        var (owner, pr) = await Flows.Reviewed(factory);
        using var scope = factory.Services.CreateScope();
        var (git, commit) = await HeadAsync(scope, pr);
        var original = commit.FilesJson;
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(original)!;
        files[".env.example"] = "TRIAL_ACCESS_TOKEN=\n";
        files["server.js"] = """
            const token = process.env.TRIAL_ACCESS_TOKEN;
            if (!token) throw new Error('Missing environment variable TRIAL_ACCESS_TOKEN');
            console.log(token);
            require('node:http').createServer((req, res) => {
                if (req.url === '/private' && token === 'stale-test-value') res.writeHead(401);
                res.end(token);
            }).listen(process.env.PORT);
            """;
        commit.FilesJson = JsonSerializer.Serialize(files);
        await git.SaveChangesAsync();
        try
        {
            var scenario = await ScenarioAsync(scope, "http", new { path = "/private", expectStatus = 200 });
            var request = new { prId = pr, scenarioIds = new[] { scenario }, dataMode = "configured", confirm = true };
            var opened = await (await owner.Post("/v1/runs", request)).Data();
            var id = opened.GetProperty("id").GetString();
            var waiting = await UntilAsync(owner, id, "WaitingInput", "Error");
            Assert.Contains(waiting.GetProperty("run").GetProperty("inputs").EnumerateArray(), f => f.GetProperty("name").GetString() == "TRIAL_ACCESS_TOKEN");
            const string secret = "test-only-private-input-93842";
            var values = new Dictionary<string, string> { ["TRIAL_ACCESS_TOKEN"] = secret };
            var colleague = await factory.LoginAsync("linh-nguyen");
            var urls = new[] { $"/v1/runs/{id}", $"/v1/runs/{id}/logs", $"/v1/agent-runs?subject=run:{id}" };
            foreach (var url in urls) Assert.Equal(HttpStatusCode.NotFound, (await colleague.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await colleague.Post($"/v1/runs/{id}/inputs", new { values })).StatusCode);
            await (await owner.Post($"/v1/runs/{id}/inputs", new { values })).Data();
            var finished = await UntilAsync(owner, id, "Passed", "Error");
            Assert.Equal("Passed", finished.GetProperty("run").GetProperty("status").GetString());
            Assert.Empty(finished.GetProperty("artifacts").EnumerateArray());
            foreach (var url in urls) Assert.DoesNotContain(secret, (await owner.GetData(url)).GetRawText());
            Assert.DoesNotContain(id!, (await colleague.GetData("/v1/runs")).GetRawText());
            Assert.DoesNotContain(id!, (await owner.GetData($"/v1/pulls/{pr}/evidence")).GetRawText());

            var store = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            var row = await store.PersonalInputs.SingleAsync();
            Assert.DoesNotContain(secret, row.ProtectedValue);
            var stranger = new RunboxTrial();
            stranger.Add(["TRIAL_ACCESS_TOKEN"], "example");
            await scope.ServiceProvider.GetRequiredService<PersonalRuntimeInputs>()
                .LoadAsync(new(row.OrgId, row.RepoId, Guid.NewGuid()), stranger, default);
            Assert.Single(stranger.Missing());

            async Task<string?> NewCheckAsync() => (await (await owner.Post("/v1/runs", request)).Data()).GetProperty("id").GetString();
            var reuse = await UntilAsync(owner, await NewCheckAsync(), "Passed", "WaitingInput", "Error");
            Assert.Equal("Passed", reuse.GetProperty("run").GetProperty("status").GetString());
            await scope.ServiceProvider.GetRequiredService<PersonalRuntimeInputs>().SaveAsync(
                new(row.OrgId, row.RepoId, row.UserId), [new("TRIAL_ACCESS_TOKEN", "secret", "example")],
                new() { ["TRIAL_ACCESS_TOKEN"] = "stale-test-value" }, null, default);
            var stale = await UntilAsync(owner, await NewCheckAsync(), "WaitingInput", "Passed", "Error");
            Assert.Equal("WaitingInput", stale.GetProperty("run").GetProperty("status").GetString());
            Assert.True(await store.PersonalInputs.AsNoTracking().AnyAsync(input => input.ExpiresAt < DateTimeOffset.UtcNow));
            var expired = await UntilAsync(owner, await NewCheckAsync(), "WaitingInput", "Passed", "Error");
            Assert.Equal("WaitingInput", expired.GetProperty("run").GetProperty("status").GetString());
        }
        finally
        {
            commit.FilesJson = original;
            await git.SaveChangesAsync();
        }
    }

    private static async Task<(FakeGitDbContext Git, FakeCommit Commit)> HeadAsync(IServiceScope scope, string pr)
    {
        var project = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var sha = await project.Pulls.Where(p => p.Id == Guid.Parse(pr)).Select(p => p.HeadSha).SingleAsync();
        var git = scope.ServiceProvider.GetRequiredService<FakeGitDbContext>();
        return (git, await git.Commits.SingleAsync(c => c.Sha == sha));
    }

    private static async Task<Guid> ScenarioAsync(IServiceScope scope, string kind, object config)
    {
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var scenario = new CheckScenario { Id = Guid.NewGuid(), RepoId = DemoSeed.RepoId, Name = $"Trial {kind}", Kind = kind, ConfigJson = JsonSerializer.Serialize(config) };
        db.Scenarios.Add(scenario);
        await db.SaveChangesAsync();
        return scenario.Id;
    }

    private static Task<JsonElement> UntilAsync(HttpClient client, string? id, params string[] statuses) =>
        Http.Eventually(() => client.GetData($"/v1/runs/{id}"), x => statuses.Contains(x.GetProperty("run").GetProperty("status").GetString()), 95);
}
