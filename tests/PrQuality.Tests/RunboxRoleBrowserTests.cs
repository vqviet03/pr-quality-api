using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class RunboxRoleBrowserTests
{
    [Fact]
    public async Task Role_check_authenticates_before_observing_the_page_and_keeps_evidence()
    {
        var root = Path.Combine(Path.GetTempPath(), $"prq-role-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Root"] = root,
            ["Runner:Sandbox"] = "none",
        }).Build();
        using var runner = new LocalSandboxRunner(config, NullLogger<LocalSandboxRunner>.Instance);
        const string workspace = "role-fixture";
        var files = new Dictionary<string, string> { ["server.js"] = """
            const http = require('node:http');
            http.createServer((req, res) => {
              if (req.url === '/login') {
                res.setHeader('Content-Type', 'text/html; charset=utf-8');
                res.end('<form action="/signin" method="post"><input name="user"><button>Login</button></form>');
              } else if (req.url === '/signin') {
                res.writeHead(302, { Location: '/home', 'Set-Cookie': 'role=manager; Path=/; HttpOnly' });
                res.end();
              } else if (req.url === '/restricted') {
                res.writeHead(302, { Location: '/login' });
                res.end();
              } else if (req.url === '/missing') {
                res.writeHead(404);
                res.end();
              } else if (req.url === '/console') {
                res.setHeader('Content-Type', 'text/html');
                res.end('<p>Console fixture</p><script>for (let i=0;i<2166;i++) console.error("Missing mock");console.error("Different problem");</script>');
              } else if (req.headers.cookie === 'role=manager') {
                res.setHeader('Content-Type', 'text/html; charset=utf-8');
                res.end('<span id="role">Manager</span><main style="height:1400px">Report</main><button id="export">Export</button>');
              } else {
                res.writeHead(302, { Location: '/login' });
                res.end();
              }
            }).listen(process.env.PORT);
            """ };
        await runner.PrepareAsync(workspace, files, default);
        try
        {
            var profile = new RuntimeConfig { StartCommand = "node server.js", ReadinessPath = "/login" };
            await runner.StartAppAsync(workspace, profile, (_, _) => { }, default);
            Assert.True(await runner.WaitReadyAsync(workspace, "/login", TimeSpan.FromSeconds(10), default));
            Assert.False(await runner.WaitReadyAsync(workspace, "/missing", TimeSpan.FromMilliseconds(350), default));
            var role = new BrowserRole("/login", JsonSerializer.SerializeToElement(new object[]
            {
                new { action = "fill", selector = "input", value = "fake-manager" },
                new { action = "click", selector = "button" },
            }), "#role", "Manager");
            var steps = JsonSerializer.SerializeToElement(new[] { new { action = "expectText", selector = "#export", text = "Export" } });
            var good = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], steps, true, role), default);
            Assert.True(good.Result.GetProperty("status").GetString() == "passed", good.Result.GetRawText());
            Assert.NotNull(good.Screenshot);
            Assert.NotNull(good.Trace);
            var replay = good.Result.GetProperty("steps").EnumerateArray().ToList();
            Assert.False(replay.First().TryGetProperty("frame", out _));
            Assert.Contains(replay, step => step.TryGetProperty("action", out var action) && action.GetString() == "open" && step.TryGetProperty("frame", out _));
            Assert.Contains(replay, step => step.TryGetProperty("action", out var action) && action.GetString() == "expectText" &&
                step.TryGetProperty("box", out _) && step.TryGetProperty("frame", out _));
            var targeted = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], steps, true, role,
                Evidence: new("text=Export", ExpectedRoute: "/home", CaptureSelector: "#export")), default);
            Assert.NotNull(targeted.Screenshot);
            Assert.Equal("full_page", targeted.CaptureScope);
            Assert.Equal(1600, BinaryPrimitives.ReadInt32BigEndian(targeted.Screenshot.AsSpan(16, 4)));
            Assert.True(BinaryPrimitives.ReadInt32BigEndian(targeted.Screenshot.AsSpan(20, 4)) >= 2800);
            Assert.NotNull(targeted.DetailScreenshot);
            Assert.Equal("target", targeted.DetailScope);
            Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(targeted.DetailScreenshot.AsSpan(16, 4)), 80, 200);
            Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(targeted.DetailScreenshot.AsSpan(20, 4)), 30, 80);
            Assert.Null(targeted.LaterScreenshot);
            Assert.Null(targeted.Trace);
            Assert.All(targeted.Result.GetProperty("steps").EnumerateArray(), s => Assert.False(s.TryGetProperty("frame", out _)));

            var belowFold = JsonSerializer.SerializeToElement(new[] { new { action = "expectVisibleInViewport", selector = "#export" } });
            var scrolled = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], belowFold, false, role, Capture: false), default);
            Assert.Equal("passed", scrolled.Result.GetProperty("status").GetString());
            var strict = JsonSerializer.SerializeToElement(new[] { new { action = "expectVisibleInViewport", selector = "#export", initialViewport = true } });
            var beforeScroll = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], strict, false, role, Capture: false), default);
            var failure = beforeScroll.Result.GetProperty("steps")[2].GetProperty("error").GetString();
            Assert.Contains("nằm ngoài viewport", failure);
            Assert.DoesNotContain("bị phần tử khác che", failure);

            var wrongPage = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], steps, false, role,
                Evidence: new("#missing-target", DataTimeoutMs: 5_000, ExpectedRoute: "/elsewhere")), default);
            Assert.Null(wrongPage.Screenshot);
            Assert.Contains("/elsewhere", wrongPage.Result.GetProperty("captureError").GetString());
            Assert.Equal("wrong_route", wrongPage.Result.GetProperty("captureIssue").GetString());
            Assert.Contains(wrongPage.Result.GetProperty("page").GetProperty("controls").EnumerateArray(), c =>
                c.GetProperty("id").GetString() == "export");
            var hidden = JsonSerializer.SerializeToElement(new[] { new { action = "expectHidden", selector = "#export" } });
            var redirected = await runner.BrowseAsync(workspace, new BrowserRequest("/restricted", [800, 600], hidden, false, role), default);
            Assert.Equal("error", redirected.Result.GetProperty("status").GetString());
            var bad = await runner.BrowseAsync(workspace, new BrowserRequest("/home", [800, 600], steps, true, role with { VerifyText = "Viewer" }), default);
            Assert.Equal("error", bad.Result.GetProperty("status").GetString());
            Assert.Null(bad.Screenshot);
            Assert.Null(bad.Trace);
            var noConsole = JsonSerializer.SerializeToElement(new[] { new { action = "expectNoConsole", level = "error", pattern = "Missing mock" } });
            var noisy = await runner.BrowseAsync(workspace, new BrowserRequest("/console", [800, 600], noConsole, false, Capture: false), default);
            var output = noisy.Result.GetProperty("console").EnumerateArray().ToList();
            Assert.Equal(2, output.Count);
            Assert.Equal(2166, output.Single(line => line.GetProperty("text").GetString() == "Missing mock").GetProperty("count").GetInt32());
            Assert.Equal("failed", noisy.Result.GetProperty("status").GetString());
            Assert.Contains("Có 2166 dòng console", noisy.Result.GetProperty("steps")[1].GetProperty("error").GetString());
        }
        finally
        {
            await runner.DestroyAsync(workspace, default);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
