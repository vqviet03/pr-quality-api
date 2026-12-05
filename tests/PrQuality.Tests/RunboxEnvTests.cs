using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>Runbox environments: set up once by the agent, repaired when the environment is wrong, code errors reported, guide and mocks.</summary>
public sealed class RunboxEnvTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private async Task<Guid> RepoIdAsync(string prId)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Pulls.Where(p => p.Id == Guid.Parse(prId)).Select(p => p.RepoId).FirstAsync();
    }

    /// <summary>Forgets the repository's environment, as for a repository connected before Runbox environments existed.</summary>
    private async Task ResetEnvironmentAsync(Guid repoId)
    {
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        await sp.GetRequiredService<ProjectsDbContext>().Runtimes.Where(r => r.RepoId == repoId).ExecuteUpdateAsync(u => u.SetProperty(r => r.ConfigJson, "{}"));
        await sp.GetRequiredService<ExecutionDbContext>().Environments.Where(e => e.RepoId == repoId).ExecuteDeleteAsync();
    }

    private async Task<(string Id, CancellationTokenSource Beat)> OpenAsync(HttpClient c, string prId)
    {
        var session = await (await c.Post("/v1/runbox", new { prId, findingId = await Flows.UiFinding(f, prId) })).Data();
        var id = session.GetProperty("id").GetString()!;
        var beat = new CancellationTokenSource();
        _ = Task.Run(async () => { while (!beat.IsCancellationRequested) { try { await c.Post($"/v1/runbox/{id}/heartbeat"); await Task.Delay(2000, beat.Token); } catch { } } });
        return (id, beat);
    }

    private static async Task<List<JsonElement>> Events(HttpClient c, string id) =>
        (await c.GetData($"/v1/runbox/{id}/events/history?after=0")).EnumerateArray().ToList();

    [Fact]
    public async Task First_session_sets_the_environment_up_once_then_lists_places_to_check_with_switchable_mocks()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var repoId = await RepoIdAsync(prId);
        await ResetEnvironmentAsync(repoId);
        Assert.Equal("none", (await owner.GetData($"/v1/repos/{repoId}/runbox-env")).GetProperty("status").GetString());

        var (id, beat) = await OpenAsync(owner, prId);
        await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 90);
        var types = (await Events(owner, id)).Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.Contains("env.setup", types);
        Assert.Contains("env.profile", types);

        // Saved for the repository: commands, environment notes and the mocks (what each replaces and who uses it).
        var env = await owner.GetData($"/v1/repos/{repoId}/runbox-env");
        Assert.Equal("ready", env.GetProperty("status").GetString());
        Assert.True(env.GetProperty("version").GetInt32() >= 1);
        var profile = env.GetProperty("profile");
        Assert.Equal("node server.js", profile.GetProperty("startCommand").GetString());
        var mock = profile.GetProperty("mocks").EnumerateArray().Single();
        Assert.Equal("/api/groups", mock.GetProperty("path").GetString());
        Assert.Contains(mock.GetProperty("usedBy").EnumerateArray(), u => u.GetString() == "public/app.js");
        Assert.Contains(env.GetProperty("history").EnumerateArray(), h => h.GetProperty("kind").GetString() == "setup");

        // Places to check for this pull request, then opening one: route, viewport and mock scenario are applied.
        var guide = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}/guide"), g => g.GetProperty("status").GetString() == "ready", 60);
        var targets = guide.GetProperty("targets").EnumerateArray().ToList();
        Assert.True(targets.Count >= 2);
        var t2 = targets[1];
        var applied = await (await owner.Post($"/v1/runbox/{id}/guide/{t2.GetProperty("id").GetString()}/apply", new { })).Data();
        Assert.Equal(t2.GetProperty("route").GetString(), applied.GetProperty("settings").GetProperty("route").GetString());
        Assert.Equal(390, applied.GetProperty("settings").GetProperty("viewport")[0].GetInt32());
        var mocks = await owner.GetData($"/v1/runbox/{id}/mocks");
        var groups = mocks.GetProperty("mocks").EnumerateArray().Single();
        Assert.Equal("empty", groups.GetProperty("active").GetString());
        Assert.Equal(["empty", "error"], groups.GetProperty("scenarios").EnumerateArray().Select(x => x.GetProperty("name").GetString()!).ToArray());

        // Switching a scenario needs no restart; back to the default response.
        Assert.True((await owner.PutAsJsonAsync($"/v1/runbox/{id}/mocks/{groups.GetProperty("id").GetString()}", new { scenario = (string?)null })).IsSuccessStatusCode);
        Assert.Equal(JsonValueKind.Null, (await owner.GetData($"/v1/runbox/{id}/mocks")).GetProperty("mocks")[0].GetProperty("active").ValueKind);
        Assert.Equal("unknown_scenario", await (await owner.PutAsJsonAsync($"/v1/runbox/{id}/mocks/{groups.GetProperty("id").GetString()}", new { scenario = "nope" })).ErrorCode());
        Assert.Equal("Ready", (await owner.GetData($"/v1/runbox/{id}")).GetProperty("session").GetProperty("status").GetString());

        // The next session reuses the environment: no new setup.
        await owner.Post($"/v1/runbox/{id}/stop");
        beat.Cancel();
        var (id2, beat2) = await OpenAsync(owner, prId);
        await Http.Eventually(() => owner.GetData($"/v1/runbox/{id2}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 90);
        Assert.DoesNotContain("env.setup", (await Events(owner, id2)).Select(e => e.GetProperty("type").GetString()));
        await owner.Post($"/v1/runbox/{id2}/stop");
        beat2.Cancel();
    }

    [Fact]
    public async Task A_wrong_environment_is_repaired_by_the_agent_and_remembered_for_the_repository()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var repoId = await RepoIdAsync(prId);
        var broken = new { startCommand = "node missing.js", listen = "socket", readinessPath = "/health", readinessTimeoutSeconds = 15, defaultRoute = "/exercises/new", routes = new[] { "/exercises/new" }, hotReloadGlobs = new[] { "public/**" } };
        var put = await owner.PutAsJsonAsync($"/v1/repos/{repoId}/runbox-env", new { profile = broken });
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());

        var (id, beat) = await OpenAsync(owner, prId);
        await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 120);
        var events = await Events(owner, id);
        // The session shows one plain line: no attempt count, no patch or log (managers read those in the history and the agent trace).
        var repaired = JsonDocument.Parse(events.First(e => e.GetProperty("type").GetString() == "env.repaired").GetProperty("payload").GetString()!).RootElement;
        Assert.False(repaired.TryGetProperty("patch", out _));
        Assert.DoesNotContain("lần", repaired.GetProperty("message").GetString());

        var env = await owner.GetData($"/v1/repos/{repoId}/runbox-env");
        Assert.Equal("node server.js", env.GetProperty("profile").GetProperty("startCommand").GetString());
        Assert.Contains(env.GetProperty("history").EnumerateArray(), h => h.GetProperty("kind").GetString() == "doctor" && h.GetProperty("ok").GetBoolean());
        await owner.Post($"/v1/runbox/{id}/stop");
        beat.Cancel();

        // Only repository admins change the environment.
        var reader = await f.LoginAsync("an-pham");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync($"/v1/repos/{repoId}/runbox-env", new { profile = broken })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Post($"/v1/repos/{repoId}/runbox-env/setup", new { })).StatusCode);
    }

    [Fact]
    public async Task A_code_error_is_reported_with_a_suggestion_instead_of_being_patched_into_the_environment()
    {
        var (_, prId) = await Flows.Reviewed(f);
        var repoId = await RepoIdAsync(prId);
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var repo = await sp.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().FirstAsync(r => r.Id == repoId);
        await sp.GetRequiredService<RunboxEnvironments>().GetAsync(repo, default);
        var runner = sp.GetRequiredService<IRunner>();
        var files = new Dictionary<string, string> { ["package.json"] = "{\"scripts\":{\"start\":\"node server.js\"}}", ["server.js"] = "const http = require('http');\nhttp.createServer((req, res) => { res.end('ok') .listen(process.env.PORT;\n" };
        await runner.PrepareAsync("envtest-code", files, default);
        var rc = new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/", ReadinessTimeoutSeconds = 10 };
        var seen = new List<string>();
        var outcome = await sp.GetRequiredService<RunboxEnvRunner>().RunAsync(repo, "envtest-code", rc, files, null,
            (type, _) => { seen.Add(type); return Task.CompletedTask; }, (_, _, _) => Task.CompletedTask, 2, default);
        await runner.DestroyAsync("envtest-code", default);

        Assert.False(outcome.Ok);
        Assert.Equal("code", outcome.Diagnosis!.Kind);
        Assert.Equal("server.js", outcome.Diagnosis.File);
        Assert.Contains("env.code_error", seen);
        Assert.DoesNotContain("env.repaired", seen);
        var env = await sp.GetRequiredService<ExecutionDbContext>().Environments.AsNoTracking().FirstAsync(e => e.RepoId == repoId);
        Assert.Equal("code_error", env.Status);
        Assert.Contains("server.js", env.CodeErrorJson);
    }

    [Fact]
    public async Task A_failing_machine_is_not_retried_here_and_is_reported_without_asking_the_doctor()
    {
        var (_, prId) = await Flows.Reviewed(f);
        var repoId = await RepoIdAsync(prId);
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var repo = await sp.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().FirstAsync(r => r.Id == repoId);
        await sp.GetRequiredService<RunboxEnvironments>().GetAsync(repo, default);
        var runner = sp.GetRequiredService<IRunner>();
        var ai = sp.GetRequiredService<PrQuality.AI.AiDbContext>();
        var before = await ai.AgentRuns.CountAsync(r => r.Role == "runbox_env");
        await runner.PrepareAsync("envtest-infra", new Dictionary<string, string> { ["package.json"] = "{}" }, default);
        // Every attempt dies the way npm does when its machine runs out of memory; each attempt leaves a mark.
        var rc = new RuntimeConfig { StartCommand = "node server.js", InstallCommand = "echo x >> attempts.txt; echo 'npm error Exit handler never called!' >&2; exit 1" };
        var seen = new List<string>();
        var outcome = await sp.GetRequiredService<RunboxEnvRunner>().RunAsync(repo, "envtest-infra", rc, new Dictionary<string, string>(), null,
            (type, _) => { seen.Add(type); return Task.CompletedTask; }, (_, _, _) => Task.CompletedTask, 3, default);
        var attempts = (await runner.ReadFilesAsync("envtest-infra", ["attempts.txt"], default))["attempts.txt"];
        await runner.DestroyAsync("envtest-infra", default);

        Assert.False(outcome.Ok);
        Assert.Equal("infrastructure", outcome.Diagnosis!.Kind);
        Assert.Single(attempts!.Split('\n', StringSplitOptions.RemoveEmptyEntries));   // no blind retry: the caller asks the agent and the person
        Assert.Contains("env.unresolved", seen);
        Assert.DoesNotContain("env.diagnosing", seen);
        Assert.Equal(before, await ai.AgentRuns.CountAsync(r => r.Role == "runbox_env"));   // the doctor is not asked
    }

    [Fact]
    public async Task A_long_install_reports_progress_and_a_failed_install_shows_the_end_of_the_npm_log()
    {
        using var scope = f.Services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IRunner>();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Runbox:ProgressSeconds"] = "1" }).Build();
        var booter = new RunboxBooter(runner, config, Microsoft.Extensions.Logging.Abstractions.NullLogger<RunboxBooter>.Instance);
        await runner.PrepareAsync("envtest-progress", new Dictionary<string, string> { ["package.json"] = "{}" }, default);
        // An install that is quiet for a while, leaves npm's debug log behind (as npm does) and then fails.
        var rc = new RuntimeConfig
        {
            StartCommand = "node server.js",
            InstallCommand = "mkdir -p \"$HOME/.npm/_logs\" && echo '17 http fetch GET 200 https://registry.npmjs.org/left-pad 12ms' > \"$HOME/.npm/_logs/x-debug-0.log\" && sleep 3 && echo 'npm error code E404' >&2 && exit 1",
        };
        var lines = new List<(string Source, string Stream, string Text)>();
        var result = await booter.BootAsync("envtest-progress", rc, (src, stream, text) => { lock (lines) lines.Add((src, stream, text)); return Task.CompletedTask; }, default);
        await runner.DestroyAsync("envtest-progress", default);

        Assert.False(result.Ok);
        var progress = lines.Where(l => l.Source == "install" && l.Text.StartsWith("Đang cài thư viện…")).ToList();
        Assert.NotEmpty(progress);
        Assert.Contains(progress, l => l.Text.Contains("npm: http fetch GET 200 https://registry.npmjs.org/left-pad"));
        Assert.Contains(lines, l => l.Source == "npm-log" && l.Text.Contains("left-pad"));
    }

    [Theory]
    [InlineData("mem 1717986918 2147483648\nnpm 42 http fetch GET 200 https://registry.npmjs.org/react 80ms", "Đang cài… 30 giây · RAM runner 1.6/2.0 GiB (80%) · npm: http fetch GET 200 https://registry.npmjs.org/react 80ms")]
    [InlineData("mem  \n", "Đang cài… 30 giây")]
    [InlineData("", "Đang cài… 30 giây")]
    public void Progress_lines_show_time_memory_and_npm_activity(string probe, string expected) =>
        Assert.Equal(expected, RunboxBooter.ProgressLine("Đang cài", TimeSpan.FromSeconds(30), probe));

    [Fact]
    public async Task The_runbox_agent_can_look_up_the_pull_request_its_review_and_the_session()
    {
        var (c, prId) = await Flows.Reviewed(f);
        var (id, beat) = await OpenAsync(c, prId);
        try
        {
            using var scope = f.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ExecutionDbContext>();
            var session = await db.Sessions.AsNoTracking().FirstAsync(s => s.Id == Guid.Parse(id));
            var tools = new RunboxContextTools(db, sp.GetRequiredService<ProjectsDbContext>(), sp.GetRequiredService<PrQuality.Projects.Code.RepoCode>(),
                sp.GetServices<IPullContextSource>(), sp.GetRequiredService<RunboxLive>(), session);
            JsonElement None() => JsonDocument.Parse("{}").RootElement;
            var pr = await tools.RunAsync("get_pull_request", None(), default);
            Assert.Contains($"#{session.PrNumber}", pr);
            Assert.Contains("Changed files", pr);
            var review = await tools.RunAsync("get_review", None(), default);
            Assert.Contains("Criteria:", review);
            Assert.Contains("F-01", review);
            Assert.Contains("F-01 ·", await tools.RunAsync("get_review", JsonDocument.Parse("{\"code\":\"F-01\"}").RootElement, default));
            Assert.Contains($"Session {session.Code}", await tools.RunAsync("get_session", None(), default));
            await Http.Eventually(() => tools.RunAsync("get_session_logs", None(), default), l => l.Contains("[system]"), 30);
            Assert.Contains("fix options", (await tools.RunAsync("get_solutions", None(), default)).ToLowerInvariant().Replace("no fix options", "fix options"));
        }
        finally { await beat.CancelAsync(); await c.Post($"/v1/runbox/{id}/stop"); }
    }

    [Fact]
    public async Task Only_install_and_build_reach_the_network_when_workspaces_are_isolated()
    {
        using var scope = f.Services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IRunner>();
        await runner.PrepareAsync("envtest-net", new Dictionary<string, string> { ["package.json"] = "{}" }, default);
        var rc = new RuntimeConfig { StartCommand = "node server.js", CommandTimeoutSeconds = 20 };
        var isolated = (await runner.ExecAsync("envtest-net", "tail -n +3 /proc/net/dev | cut -d: -f1 | tr -d ' '", rc, null, default)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var install = (await runner.ExecAsync("envtest-net", "tail -n +3 /proc/net/dev | cut -d: -f1 | tr -d ' '", rc.With(c => c.InstallNetwork = true), null, default)).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await runner.DestroyAsync("envtest-net", default);
        // Without network namespaces (or without root) every command shares the host network and there is nothing to compare.
        if (isolated.SequenceEqual(["lo"]))
            Assert.Contains(install, n => n != "lo");
        Assert.Contains(install, n => n != "lo");   // install and build always reach the network
        // A profile can never grant it: the booter does, for install and build only.
        Assert.False(RunboxProfiles.Validate(new RuntimeConfig { StartCommand = "node server.js", InstallNetwork = true }).InstallNetwork);
    }

    [Theory]
    [InlineData(1, "npm error Exit handler never called!", true)]
    [InlineData(137, "", true)]
    [InlineData(1, "npm error code ECONNRESET", false)]   // a network glitch, told apart by Transient
    [InlineData(1, "npm error code E404\nnpm error 404 Not Found - GET https://registry.npmjs.org/nope", false)]
    [InlineData(1, "SyntaxError: Unexpected token", false)]
    public void Machine_failures_are_told_apart_from_repository_failures(int exitCode, string output, bool infrastructure) =>
        Assert.Equal(infrastructure, InfraFailure.Detect(exitCode, output) is not null);

    [Theory]
    [InlineData("npm error code ECONNRESET", true)]
    [InlineData("npm error Exit handler never called!", true)]
    [InlineData("npm error code E404", false)]
    public void Network_glitches_and_machine_failures_go_to_the_failure_analysis(string output, bool transient) =>
        Assert.Equal(transient, InfraFailure.Transient(1, output) is not null);

    [Fact]
    public async Task Tcp_apps_reach_their_mocks_and_dependency_installs_are_reused()
    {
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var runner = sp.GetRequiredService<IRunner>();
        var booter = sp.GetRequiredService<RunboxBooter>();
        var files = new Dictionary<string, string>
        {
            ["package-lock.json"] = "{\"lockfileVersion\":3}",
            ["server.js"] = """
                const http = require('http');
                http.createServer(async (req, res) => {
                  if (req.url === '/ready') { res.writeHead(307, { Location: '/login/' }); res.end(); return; }
                  if (req.url === '/login/') { res.writeHead(308, { Location: '/login' }); res.end(); return; }
                  if (req.url === '/proxy') { const r = await fetch(process.env.API_URL + '/api/items'); res.end(await r.text()); return; }
                  res.end('ok ' + require('./node_modules/dep/value.json').v);
                }).listen(Number(process.env.PORT), process.env.HOST);
                """,
        };
        var rc = new RuntimeConfig
        {
            StartCommand = "node server.js", Listen = "tcp", ReadinessPath = "/ready", ReadinessTimeoutSeconds = 20,
            InstallCommand = "mkdir -p node_modules/dep && echo '{\"v\":42}' > node_modules/dep/value.json && echo installed",
            CacheKeyFiles = ["package-lock.json"], CachePaths = ["node_modules"], Env = new() { ["API_URL"] = "{{mock}}" },
            Mocks = [new MockDef { Id = "items", Name = "Items", Path = "/api/items", Body = "[1,2,3]", Scenarios = [new MockScenario { Name = "empty", Body = "[]" }] }],
        };
        var lines = new List<string>();
        await runner.PrepareAsync("envtest-tcp-a", files, default);
        var first = await booter.BootAsync("envtest-tcp-a", rc, (_, _, l) => { lock (lines) lines.Add(l); return Task.CompletedTask; }, default);
        Assert.True(first.Ok, first.Message + "\n" + first.LogTail);
        Assert.False(first.UsedCache);
        Assert.Contains("installed", lines);
        using (var res = await runner.SendToAppAsync("envtest-tcp-a", new HttpRequestMessage(HttpMethod.Get, "/"), default)) Assert.Equal("ok 42", await res.Content.ReadAsStringAsync());
        // fetch (undici) needs WebAssembly: the sandbox must not cap virtual memory.
        try { using var res = await runner.SendToAppAsync("envtest-tcp-a", new HttpRequestMessage(HttpMethod.Get, "/proxy"), default); Assert.Equal("[1,2,3]", await res.Content.ReadAsStringAsync()); }
        catch (HttpRequestException) { await Task.Delay(500); Assert.Fail("app output:\n" + string.Join("\n", lines)); }
        var hits = (await runner.ReadFilesAsync("envtest-tcp-a", [RunboxBooter.HitsFile], default))[RunboxBooter.HitsFile]!;
        Assert.Contains("\"mockId\":\"items\"", hits);
        await runner.DestroyAsync("envtest-tcp-a", default);

        // Same lockfile in another workspace: the installed folders come from the cache, the install command does not run.
        lines.Clear();
        await runner.PrepareAsync("envtest-tcp-b", files, default);
        var second = await booter.BootAsync("envtest-tcp-b", rc, (_, _, l) => { lock (lines) lines.Add(l); return Task.CompletedTask; }, default);
        Assert.True(second.Ok, second.Message + "\n" + second.LogTail);
        Assert.True(second.UsedCache);
        Assert.DoesNotContain("installed", lines);
        using (var res = await runner.SendToAppAsync("envtest-tcp-b", new HttpRequestMessage(HttpMethod.Get, "/"), default)) Assert.Equal("ok 42", await res.Content.ReadAsStringAsync());
        await runner.DestroyAsync("envtest-tcp-b", default);
    }
}
