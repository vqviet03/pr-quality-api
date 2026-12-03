using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>The runner service on its own: who may call it, and the workspace operations through <see cref="RemoteRunner"/>.</summary>
public sealed class RunnerServiceTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prq-runner-svc-" + Guid.NewGuid().ToString("N")[..8]);
    private RunnerHost _host = null!;

    public Task InitializeAsync() { _host = RunnerHost.Start(_root); return Task.CompletedTask; }
    public async Task DisposeAsync() { await _host.DisposeAsync(); try { Directory.Delete(_root, true); } catch { } }

    private RemoteRunner Client(string? token) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Runner:Remote:Url"] = _host.Url, ["Runner:Remote:Token"] = token,
        // No metadata server here: without a token the client must fail rather than call anything else.
        ["Runner:Remote:MetadataUrl"] = "http://127.0.0.1:9",
    }).Build(), NullLogger<RemoteRunner>.Instance);

    [Fact]
    public async Task Refuses_callers_without_the_token()
    {
        using var http = new HttpClient();
        var anonymous = await http.PostAsJsonAsync($"{_host.Url}/runner/v1/workspaces/x1", new { files = new Dictionary<string, string>() });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_host.Url}/runner/v1/workspaces");
        req.Headers.Add(RunnerService.TokenHeader, "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(req)).StatusCode);

        using var wrong = Client("wrong");
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.PrepareAsync("x1", new Dictionary<string, string>(), default));
        using var noToken = Client(null);
        await Assert.ThrowsAnyAsync<Exception>(() => noToken.PrepareAsync("x1", new Dictionary<string, string>(), default));
        Assert.False(Directory.Exists(Path.Combine(_root, "x1")));
    }

    [Fact]
    public async Task Preserves_binary_and_executable_files_and_protects_capacity_endpoint()
    {
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"{_host.Url}/runner/v1/disk")).StatusCode);
        using var runner = Client(_host.Token);
        var files = new WorkspaceSnapshot
        {
            ["tool.sh"] = "#!/bin/sh\necho pass\n",
            BinaryFiles = new() { ["asset.bin"] = [0, 255, 128, 13, 10] },
            ExecutableFiles = ["tool.sh"],
        };
        await runner.PrepareAsync("with-assets", files, default);
        Assert.Equal(files.BinaryFiles["asset.bin"], await File.ReadAllBytesAsync(Path.Combine(_root, "with-assets", "asset.bin")));
        if (OperatingSystem.IsLinux())
            Assert.True(File.GetUnixFileMode(Path.Combine(_root, "with-assets", "tool.sh")).HasFlag(UnixFileMode.UserExecute));
        var capacity = await runner.DiskCapacityAsync(default);
        Assert.True(capacity.TotalBytes > 0);
        Assert.InRange(capacity.AvailableBytes, 0, capacity.TotalBytes);
    }

    [Fact]
    public async Task Refuses_everything_when_no_caller_is_configured()
    {
        await using var bare = RunnerHost.Start(_root + "-bare", new() { ["Runner:Service:Token"] = "" });
        using var http = new HttpClient();
        var res = await http.DeleteAsync($"{bare.Url}/runner/v1/workspaces");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Contains("runner_auth_not_configured", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Reads_the_caller_of_a_Cloud_Run_verified_token()
    {
        static string Jwt(object claims) => "Bearer e30." + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(claims))).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".";
        var exp = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        Assert.Equal("vm@p.iam.gserviceaccount.com", RunnerService.CallerEmail(Jwt(new { iss = "https://accounts.google.com", email = "vm@p.iam.gserviceaccount.com", email_verified = true, exp })));
        Assert.Null(RunnerService.CallerEmail(Jwt(new { iss = "https://evil.example", email = "vm@p.iam.gserviceaccount.com", exp })));
        Assert.Null(RunnerService.CallerEmail(Jwt(new { iss = "https://accounts.google.com", email = "vm@p.iam.gserviceaccount.com", exp = exp - 7200 })));
        Assert.Null(RunnerService.CallerEmail("Bearer not-a-jwt"));
        Assert.Null(RunnerService.CallerEmail(""));
    }

    [Fact]
    public async Task Runs_a_workspace_remotely_and_keeps_it_inside_the_workspace()
    {
        using var r = Client(_host.Token);
        const string server = "require('http').createServer((q,s)=>{let b='';q.on('data',c=>b+=c);q.on('end',()=>{console.log('hit '+q.url);s.writeHead(q.url==='/health'?200:201,{'content-type':'application/json','x-app':'1'});s.end(JSON.stringify({url:q.url,auth:q.headers.authorization||null,body:b}))})}).listen(process.env.PORT)";
        await r.PrepareAsync("rt-1", new Dictionary<string, string> { ["server.js"] = server, ["tests/runbox/a.scenario.json"] = "{}", ["big.txt"] = "x" }, default);

        var lines = new List<string>();
        var exec = await r.ExecAsync("rt-1", "echo out; echo err >&2; exit 3", new RuntimeConfig(), (s, t) => { lock (lines) lines.Add($"{s}:{t}"); }, default);
        Assert.Equal(3, exec.ExitCode);
        Assert.Contains("stdout:out", lines);
        Assert.Contains("stderr:err", lines);

        await r.WriteFilesAsync("rt-1", [("notes/a.txt", "v1"), ("big.txt", null)], default);
        var read = await r.ReadFilesAsync("rt-1", ["notes/a.txt", "big.txt"], default);
        Assert.Equal("v1", read["notes/a.txt"]);
        Assert.Null(read["big.txt"]);
        Assert.Equal(["tests/runbox/a.scenario.json"], (await r.ListFilesAsync("rt-1", "tests/runbox", ".scenario.json", 10, default)).Keys);
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.WriteFilesAsync("rt-1", [("../escape.txt", "x")], default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.WriteFilesAsync("rt-1", [(".prq/app.sock", "x")], default));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));

        var output = new List<string>();
        await r.StartAppAsync("rt-1", new RuntimeConfig(), (s, t) => { lock (output) output.Add(t); }, default);
        Assert.True(await r.WaitReadyAsync("rt-1", "/health", TimeSpan.FromSeconds(20), default));
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("api/items?x=1", UriKind.Relative)) { Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer app-user");
        using var res = await r.SendToAppAsync("rt-1", req, default);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.True(res.Headers.Contains("x-app") || res.Content.Headers.Contains("x-app"));
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("/api/items?x=1", body.GetProperty("url").GetString());
        Assert.Equal("Bearer app-user", body.GetProperty("auth").GetString());   // the app's own Authorization header reaches the app
        Assert.Equal("{\"a\":1}", body.GetProperty("body").GetString());
        await Http.Eventually(() => Task.FromResult(output.ToArray()), o => o.Any(l => l.Contains("hit /api/items")), 10);

        await r.DestroyAsync("rt-1", default);
        Assert.False(Directory.Exists(Path.Combine(_root, "rt-1")));
        await Assert.ThrowsAsync<WorkspaceGoneException>(() => r.ReadFilesAsync("rt-1", ["server.js"], default));
    }
}
