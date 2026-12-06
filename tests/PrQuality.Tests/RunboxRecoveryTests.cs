using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Execution;
using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class RunboxRecoveryTests
{
    [Fact]
    public void Uses_the_workspace_lockfile_for_a_nested_frontend()
    {
        var rc = RunboxFallback.Detect(new Dictionary<string, string>
        {
            ["package.json"] = """{"workspaces":["apps/*"]}""",
            ["package-lock.json"] = "{}",
            ["apps/shell/package.json"] = """{"devDependencies":{"vite":"^6"}}""",
        });
        Assert.NotNull(rc);
        Assert.Null(rc.WorkDir);
        Assert.StartsWith("npm ci", rc.InstallCommand);
        Assert.Equal(["package-lock.json"], rc.CacheKeyFiles);
        Assert.StartsWith("cd -- 'apps/shell' &&", rc.StartCommand);
    }

    [Fact]
    public void Automatically_retries_only_temporary_failures_within_budget()
    {
        var busy = new RunnerUnavailableException(HttpStatusCode.TooManyRequests, "Rate exceeded");
        Assert.Equal(15, RetryAdvisor.AutomaticDelay(busy, 1, 4));
        Assert.Equal(30, RetryAdvisor.AutomaticDelay(busy, 2, 4));
        Assert.Null(RetryAdvisor.AutomaticDelay(busy, 3, 4));
        Assert.Null(RetryAdvisor.AutomaticDelay(busy, 1, 0));
        Assert.Equal(15, RetryAdvisor.AutomaticDelay(new RunboxBootFailed("install", true, "install", "EAI_AGAIN"), 1, 4));
        Assert.Null(RetryAdvisor.AutomaticDelay(new RunboxBootFailed("install", true, "install", "ENOSPC"), 1, 4));
    }

    [Fact]
    public void Browser_logs_count_repeats_without_combining_distinct_resources()
    {
        using var result = JsonDocument.Parse("""
            {"console":[
              {"type":"error","text":"404"},{"type":"error","text":"404"},
              {"type":"error","text":"404","path":"/v1/a","count":2166},
              {"type":"error","text":"404","path":"/v1/b","count":1}
            ]}
            """);
        Assert.Equal(new[] { ("error", "[Lặp 2 lần] 404"), ("error", "[Lặp 2166 lần] /v1/a · 404"), ("error", "/v1/b · 404") },
            ScenarioExecutor.BrowserLogLines(result.RootElement));
    }

    [Fact]
    public void Preview_keeps_root_assets_and_relative_navigation_inside_the_grant()
    {
        const string grant = "/v1/runbox/id/preview/_grant/value/";
        var html = PreviewDocument.Scope("""
            <html><head><base href="/"><script src="/_next/static/chunks/bundle.js"></script>
            <script>self.__next_f.push([1,"I[42,[\"/_next/static/chunks/client.js\"],\"default\"]"]);</script></head>
            <body><a href="/home/">Home</a><img srcset="/a.png 1x, /b.png 2x"><img src="relative.png"><a href="https://example.org/">External</a></body></html>
            """, grant, "login/", "window.test = true;");
        Assert.Contains($"<base href=\"{grant}login/\">", html);
        Assert.Contains($"src=\"{grant}_next/static/chunks/bundle.js\"", html);
        Assert.Contains($"{grant}_next/static/chunks/client.js", html);
        Assert.Contains($"TURBOPACK_CHUNK_BASE_PATH = \"{grant}_next/\"", html);
        Assert.Contains($"href=\"{grant}home/\"", html);
        Assert.Contains($"{grant}a.png 1x, {grant}b.png 2x", html);
        Assert.Contains("src=\"relative.png\"", html);
        Assert.Contains("href=\"https://example.org/\"", html);
        Assert.True(html.IndexOf("window.test", StringComparison.Ordinal) < html.IndexOf("bundle.js", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Local_stack_seeds_sqlite_before_the_backend_and_proxies_its_data()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Root"] = Path.Combine(Path.GetTempPath(), $"stack-{Guid.NewGuid():N}"[..16]),
            ["Runner:Sandbox"] = "none",
        }).Build();
        var runner = new LocalSandboxRunner(settings, NullLogger<LocalSandboxRunner>.Instance);
        const string ws = "envtest-local-stack";
        await runner.PrepareAsync(ws, new Dictionary<string, string>
        {
            ["frontend.js"] = "require('http').createServer((_, res) => res.end('frontend')).listen(Number(process.env.PORT), '127.0.0.1');",
            ["backend.js"] = """
                const db = new (require('node:sqlite').DatabaseSync)(process.env.DB_PATH);
                require('http').createServer((req, res) => {
                  res.end(req.url + ' ' + db.prepare('SELECT name FROM students').get().name);
                }).listen(Number(process.env.PORT), '127.0.0.1');
                """,
        }, default);
        try
        {
            var config = RunboxProfiles.Validate(new RuntimeConfig
            {
                Listen = "tcp", StartCommand = "node frontend.js", ReadinessPath = "/",
                Env = new() { ["DB_PATH"] = "{{databasePath}}" },
                LocalStack = new()
                {
                    Database = "sqlite", BackendCommand = "node backend.js",
                    MigrateCommand = """node -e 'new (require("node:sqlite").DatabaseSync)(process.env.DB_PATH).exec("CREATE TABLE students(name TEXT)")'""",
                    SeedCommand = """node -e 'new (require("node:sqlite").DatabaseSync)(process.env.DB_PATH).prepare("INSERT INTO students VALUES (?)").run("Demo")'""",
                },
            });
            var boot = await new RunboxBooter(runner, settings, NullLogger<RunboxBooter>.Instance).BootAsync(ws, config, (_, _, _) => Task.CompletedTask, default);
            Assert.True(boot.Ok, boot.Message + "\n" + boot.LogTail);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/__runbox_backend/students?page=1");
            using var res = await runner.SendToAppAsync(ws, request, default);
            Assert.Equal("/students?page=1 Demo", await res.Content.ReadAsStringAsync());
        }
        finally { await runner.DestroyAsync(ws, default); Directory.Delete(settings["Runner:Root"]!, true); }
    }

    [Theory]
    [InlineData("npx next dev --hostname 127.0.0.1 --port $PORT --strictPort", "npx next dev --hostname 127.0.0.1 --port $PORT")]
    [InlineData("npx next dev --strictPort --port $PORT", "npx next dev --port $PORT")]
    [InlineData("npx vite --host 127.0.0.1 --port $PORT --strictPort", null)]
    public void Only_next_commands_drop_the_unsupported_flag(string command, string? expected)
    {
        var failure = new BootResult(false, "start", "App exited", "[app] error: unknown option '--strictPort'", false);
        Assert.Equal(expected, RunboxEnvRunner.RepairStartCommand(command, failure));
        Assert.Null(RunboxEnvRunner.RepairStartCommand(command, failure with { LogTail = "Error loading next.config.js" }));
    }

    [Fact]
    public void A_repository_can_only_reference_its_own_test_secrets_and_the_doctor_cannot_change_them()
    {
        var repo = Guid.NewGuid();
        var valid = $"runbox-{repo:N}-test-key";
        Assert.True(RunboxEnvRunner.IsRepositorySecret(repo, valid));
        Assert.False(RunboxEnvRunner.IsRepositorySecret(Guid.NewGuid(), valid));
        Assert.False(RunboxEnvRunner.IsRepositorySecret(repo, "ai-provider-key"));
        var saved = new RuntimeConfig { SecretEnv = new() { ["FIXTURE_KEY"] = valid } };
        var patch = new System.Text.Json.Nodes.JsonObject { ["SECRETENV"] = new System.Text.Json.Nodes.JsonObject { ["OTHER"] = "new-key" } };
        Assert.Equal(saved.SecretEnv, RunboxProfiles.Apply(saved, patch).SecretEnv);
    }

    [Fact]
    public async Task A_rate_limited_exec_is_reported_as_transient_without_replaying_the_command()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = "http://runner.test",
            ["Runner:Remote:Token"] = "test-runner",
        }).Build();
        using var handler = new RateLimitedRunner();
        using var runner = new RemoteRunner(config, NullLogger<RemoteRunner>.Instance, handler);
        var error = await Assert.ThrowsAsync<RunnerUnavailableException>(() =>
            runner.ExecAsync("test-workspace", "node --version", new RuntimeConfig(), null, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.Status);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task A_cold_vm_waits_for_the_isolated_runner_to_replace_an_old_container()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = "http://runner.test",
            ["Runner:Remote:Token"] = "test-runner",
        }).Build();
        using var handler = new WarmingRunner();
        using var runner = new RemoteRunner(config, NullLogger<RemoteRunner>.Instance, handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await runner.WaitHealthyAsync(deadline.Token);
        Assert.Equal(2, handler.CapabilityRequests);
    }

    private sealed class WarmingRunner : HttpMessageHandler
    {
        public int CapabilityRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath == "/healthz" ? """{"status":"ok"}""" :
                ++CapabilityRequests == 1 ? """{"isolation":"none"}""" : """{"isolation":"linux"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RateLimitedRunner : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("Rate exceeded.") });
        }
    }
}
