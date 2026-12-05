using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Execution;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>
/// The environment agent's workspace is its test machine: it runs commands, calls the app and starts it again. Test secrets
/// never come back in clear, what it changed is put back, and other workspaces stay out of sight.
/// </summary>
public sealed class WorkspaceToolsTests
{
    // Answers like a Vite dev server: 403 to a host name it does not know.
    private const string HostCheckingApp = """
        const http = require('node:http');
        http.createServer((req, res) => {
          const host = (req.headers.host || '').split(':')[0];
          if (!['localhost', '127.0.0.1'].includes(host)) { res.writeHead(403); return res.end('Blocked request. This host is not allowed.'); }
          res.setHeader('content-type', 'text/plain');
          res.end('hello ' + (process.env.GREETING || '') + ' ' + req.method + ' ' + req.url);
        }).listen(process.env.PORT);
        """;

    private static LocalSandboxRunner Runner(string sandbox = "none") => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Runner:Root"] = Path.Combine(Path.GetTempPath(), $"prq-tools-{Guid.NewGuid():N}"),
        ["Runner:Sandbox"] = sandbox,
    }).Build(), NullLogger<LocalSandboxRunner>.Instance);

    private static JsonElement In(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task The_app_is_asked_for_as_localhost_so_a_host_checking_dev_server_answers()
    {
        using var runner = Runner();
        const string ws = "host-check";
        await runner.PrepareAsync(ws, new Dictionary<string, string> { ["server.js"] = HostCheckingApp }, default);
        try
        {
            await runner.StartAppAsync(ws, new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/login" }, (_, _) => { }, default);
            Assert.True(await runner.WaitReadyAsync(ws, "/login", TimeSpan.FromSeconds(15), default));
        }
        finally { await runner.DestroyAsync(ws, default); }
    }

    [Fact]
    public async Task The_agent_runs_commands_calls_the_app_and_its_changes_are_put_back_with_secrets_masked()
    {
        using var runner = Runner();
        const string ws = "tools";
        var files = new Dictionary<string, string> { ["server.js"] = HostCheckingApp, ["config.json"] = "{\"a\":1}" };
        await runner.PrepareAsync(ws, files, default);
        try
        {
            var rc = new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/" };
            const string secret = "s3cret-value-123";
            RuntimeConfig ForBoot(RuntimeConfig r) => r.With(c => c.ResolvedSecrets = new() { ["GREETING"] = secret });
            string Redact(string text) => text.Replace(secret, "[ẩn]");
            await runner.StartAppAsync(ws, ForBoot(rc), (_, _) => { }, default);
            Assert.True(await runner.WaitReadyAsync(ws, "/", TimeSpan.FromSeconds(15), default));
            var output = new AppOutput();
            output.Add("app", "listening");
            var booter = new RunboxBooter(runner, new ConfigurationBuilder().Build(), NullLogger<RunboxBooter>.Instance);

            var closed = new RunboxWorkspaceTools(runner, booter, ws, rc, ForBoot, false, Redact, output, files, null);
            Assert.DoesNotContain(closed.Definitions, d => d.Name == "run_command");
            Assert.StartsWith("Error", await closed.HandleAsync("run_command", In(new { command = "ls" }), default));

            var steps = new System.Collections.Concurrent.ConcurrentQueue<(string Type, string Payload)>();
            var printed = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var tools = new RunboxWorkspaceTools(runner, booter, ws, rc, ForBoot, true, Redact, output, files, null,
                (type, payload) => { steps.Enqueue((type, JsonSerializer.Serialize(payload))); return Task.CompletedTask; },
                (source, stream, line) => { printed.Enqueue($"{source}/{stream}: {line}"); return Task.CompletedTask; });
            Assert.Contains(tools.Definitions, d => d.Name == "run_command");

            // Commands see the app's settings, and what they print has the secret masked.
            var env = await tools.HandleAsync("run_command", In(new { command = "echo \"greeting=$GREETING\"" }), default);
            Assert.Contains("greeting=[ẩn]", env);
            Assert.DoesNotContain(secret, env);
            // The terminal shows the command, its output as it comes and how it ended, masked too.
            Assert.Contains(steps, x => x.Type == "agent.command" && x.Payload.Contains("GREETING"));
            Assert.Contains(steps, x => x.Type == "agent.exit" && x.Payload.Contains("\"exitCode\":0"));
            await Http.Eventually(() => Task.FromResult(printed.ToList()), p => p.Contains("agent/stdout: greeting=[ẩn]"), 5);
            Assert.DoesNotContain(printed, l => l.Contains(secret));
            // A command that needs the package registry runs without the test secrets.
            Assert.Contains("greeting=\n", await tools.HandleAsync("run_command", In(new { command = "echo \"greeting=$GREETING\"", registry = true }), default));

            // The app answers the agent as localhost; the reply is masked too.
            var reply = await tools.HandleAsync("app_request", In(new { path = "/login?x=1", headers = new[] { new { name = "Host", value = "evil.example" } } }), default);
            Assert.StartsWith("HTTP 200", reply);
            Assert.Contains("hello [ẩn] GET /login?x=1", reply);
            Assert.Contains("listening", await tools.HandleAsync("app_output", In(new { }), default));
            Assert.Contains(steps, x => x.Type == "agent.request" && x.Payload.Contains("\"status\":200"));

            // Files it changed to try an idea are put back before the next real start.
            await tools.HandleAsync("run_command", In(new { command = "echo '{\"a\":2}' > config.json" }), default);
            Assert.True(tools.Changed);
            await tools.RestoreAsync(default);
            Assert.Equal("{\"a\":1}", (await runner.ReadFilesAsync(ws, ["config.json"], default))["config.json"]);
        }
        finally { await runner.DestroyAsync(ws, default); }
    }

    [Fact]
    public async Task A_command_does_not_see_another_workspaces_processes()
    {
        using var runner = Runner("linux");
        // Needs root, network namespaces and mounts (the CI runner); where the host forbids them, agents get no commands at all.
        if (!runner.Isolated) return;
        var marker = $"marker{Guid.NewGuid():N}";
        await runner.PrepareAsync("a", new Dictionary<string, string> { ["server.js"] = $"// {marker}\nrequire('node:http').createServer((q, s) => s.end('a')).listen(process.env.PORT);" }, default);
        await runner.PrepareAsync("b", new Dictionary<string, string> { ["x.txt"] = "b" }, default);
        try
        {
            await runner.StartAppAsync("a", new RuntimeConfig { StartCommand = $"node server.js {marker}", ReadinessPath = "/" }, (_, _) => { }, default);
            Assert.True(await runner.WaitReadyAsync("a", "/", TimeSpan.FromSeconds(15), default));
            var own = await runner.ExecAsync("a", "cat /proc/[0-9]*/cmdline 2>/dev/null | tr '\\0' ' '", new RuntimeConfig { StartCommand = "true" }, null, default);
            Assert.Contains(marker, own.Stdout);
            var other = await runner.ExecAsync("b", "cat /proc/[0-9]*/cmdline 2>/dev/null | tr '\\0' ' '; ls /proc | grep -c '^[0-9]'", new RuntimeConfig { StartCommand = "true" }, null, default);
            Assert.DoesNotContain(marker, other.Stdout);
        }
        finally
        {
            await runner.DestroyAsync("a", default);
            await runner.DestroyAsync("b", default);
        }
    }
}
