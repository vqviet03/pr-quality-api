using System.Net;
using System.Text.Json;
using PrQuality.Execution;
using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class RunboxDemoTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static readonly object Repro = new
    {
        route = "/exercises/new", viewport = new[] { 390, 844 }, readySelector = "[data-testid=add-group]",
        steps = new object[] { new { action = "expectVisibleInViewport", selector = "[data-testid=add-group]", name = "Nút Thêm nhóm không bị che" } },
    };

    [Fact]
    public void The_demo_opens_where_the_test_reproduced_it_and_isolates_what_it_checked()
    {
        var finding = new FindingSeed(Guid.NewGuid(), "F-01", "Nút bị che", Guid.NewGuid(), Guid.NewGuid(), true);
        var test = new GeneratedScenario(Guid.NewGuid(), "F-01", "[AI] Tái hiện", "playwright", null, PrQuality.Shared.Json.Serialize(new
        {
            route = "/exercises/new", viewport = new[] { 390, 844 },
            steps = new object[] { new { action = "click", selector = "#open", name = "Mở" }, new { action = "expectText", selector = ".total", text = "3", name = "Tổng" } },
        }), new() { ["groups"] = "empty" });
        var demo = RunboxDemo.From(finding, test, new RuntimeConfig(), solution: true);
        Assert.Equal("/exercises/new", demo.Route);
        Assert.Equal([390, 844], demo.Viewport);
        Assert.Equal(".total", demo.Focus);           // the element its last check looked at
        Assert.Equal("empty", demo.Mocks!["groups"]);
        Assert.Equal("after", demo.Side);
        Assert.Equal("F-01 · Nút bị che", demo.Title);

        var plain = RunboxDemo.From(finding, null, new RuntimeConfig { DefaultRoute = "/home" }, solution: false);
        Assert.Equal("/home", plain.Route);
        Assert.Null(plain.Focus);                      // nothing to isolate: the locked screen is shown whole
        Assert.Null(plain.Side);

        Assert.True(ExecutionEndpoints.InScope(demo, "exercises/new/"));
        Assert.True(ExecutionEndpoints.InScope(demo, "exercises/new?tab=2"));
        Assert.False(ExecutionEndpoints.InScope(demo, "exercises"));
        Assert.False(ExecutionEndpoints.InScope(demo, ""));
    }

    [Fact]
    public async Task A_finding_session_is_a_scoped_demo_frame_and_a_solution_switches_before_and_after()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("filePath").ValueKind == JsonValueKind.String);
        var findingId = await Flows.UiFinding(f, prId, finding.GetProperty("id").GetString(), Repro);

        var opened = await (await owner.Post("/v1/runbox", new { prId, findingId })).Data();
        var id = opened.GetProperty("id").GetString()!;
        var demo = opened.GetProperty("demo");
        Assert.Equal("/exercises/new", demo.GetProperty("route").GetString());
        Assert.Equal("[data-testid=add-group]", demo.GetProperty("focus").GetString());
        Assert.Equal(JsonValueKind.Null, demo.GetProperty("side").ValueKind);
        Assert.Equal("/exercises/new", opened.GetProperty("settings").GetProperty("route").GetString());
        Assert.Equal(390, opened.GetProperty("settings").GetProperty("viewport")[0].GetInt32());
        Assert.Equal("demo_side", await (await owner.Post($"/v1/runbox/{id}/demo/side", new { side = "before" })).ErrorCode());
        using (KeepOpen(owner, id))
        {
            await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 90);
            // Route lock: opening another page in the frame goes back to the demo's screen; the page carries the component view.
            var other = new HttpRequestMessage(HttpMethod.Get, $"/v1/runbox/{id}/preview/");
            other.Headers.Add("Sec-Fetch-Dest", "document");
            var redirected = await owner.SendAsync(other);
            Assert.Equal(HttpStatusCode.Redirect, redirected.StatusCode);
            Assert.EndsWith("/exercises/new", redirected.Headers.Location!.ToString());
            var html = await owner.GetStringAsync($"/v1/runbox/{id}/preview/exercises/new");
            Assert.Contains("prq-demo-focus", html);
            Assert.Contains("[data-testid=add-group]", html);
            await owner.Post($"/v1/runbox/{id}/stop");
        }

        // A solution of the finding opens on the fixed code and switches to the code before the fix and back.
        var solution = await Http.Eventually(async () => (await owner.GetData($"/v1/findings/{findingId}/solutions"))[0], s => s.GetProperty("draft").ValueKind == JsonValueKind.Object, 120);
        var fix = await (await owner.Post("/v1/runbox", new { prId, solutionId = solution.GetProperty("id").GetString(), draftVersion = solution.GetProperty("draft").GetProperty("version").GetInt32() })).Data();
        var sid = fix.GetProperty("id").GetString()!;
        Assert.Equal("after", fix.GetProperty("demo").GetProperty("side").GetString());
        using (KeepOpen(owner, sid))
        {
            await Http.Eventually(() => owner.GetData($"/v1/runbox/{sid}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 90);
            var version = fix.GetProperty("workspaceVersion").GetInt32();
            var before = await (await owner.Post($"/v1/runbox/{sid}/demo/side", new { side = "before" })).Data();
            Assert.Equal("before", before.GetProperty("side").GetString());
            var now = await Http.Eventually(() => owner.GetData($"/v1/runbox/{sid}"), s => s.GetProperty("session").GetProperty("status").GetString() == "Ready", 90);
            Assert.Equal("before", now.GetProperty("session").GetProperty("demo").GetProperty("side").GetString());
            Assert.True(now.GetProperty("session").GetProperty("workspaceVersion").GetInt32() > version);
            Assert.Equal("none", (await (await owner.Post($"/v1/runbox/{sid}/demo/side", new { side = "before" })).Data()).GetProperty("mode").GetString());
            Assert.Equal("after", (await (await owner.Post($"/v1/runbox/{sid}/demo/side", new { side = "after" })).Data()).GetProperty("side").GetString());
            await owner.Post($"/v1/runbox/{sid}/stop");
        }
    }

    private static CancellationTokenSource KeepOpen(HttpClient owner, string id)
    {
        var token = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try { while (await interval.WaitForNextTickAsync(token.Token)) await owner.Post($"/v1/runbox/{id}/heartbeat"); }
            catch (OperationCanceledException) { }
        });
        return token;
    }
}
