using System.Net.Http.Json;
using System.Text.Json;
using Anthropic.Models.Messages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>What the reviewer is shown besides the diff, the tools it may use, the budget staff set, and prompt caching.</summary>
public sealed class ReviewContextTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private const string Format = "function formatScore(result, total) {\n  const percent = Math.round((result.correct / total) * 100);\n  return `${result.name}: ${percent}%`;\n}\nmodule.exports = { formatScore };\n";
    private const string Use = "const { formatScore } = require('./format');\nfunction printAll(results) {\n  return results.map((r) => formatScore(r, 10));\n}\nmodule.exports = { printAll };\n";

    [Fact]
    public async Task Reviewer_sees_definitions_of_what_new_code_calls_within_the_budget_staff_set()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var settings = await owner.GetData("/v1/admin/ai/settings");
        Assert.Equal(20_000, settings.GetProperty("reviewContextTokens").GetInt32());
        Assert.Equal("invalid_settings", await (await owner.PutAsJsonAsync("/v1/admin/ai/settings", new { reviewContextTokens = -1, reviewToolCalls = 2 })).ErrorCode());

        await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "develop", files = new Dictionary<string, string?> { ["lib/format.js"] = Format }, message = "format" });
        using var scope = f.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        await Http.Eventually(() => projects.CodeSymbols.AsNoTracking().AnyAsync(s => s.RepoId == Api.DemoSeed.RepoId && s.Name == "formatScore"), x => x);

        var head = (await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group",
            files = new Dictionary<string, string?> { ["lib/format.js"] = Format, ["lib/print.js"] = Use }, message = "print" })).Data()).GetProperty("sha").GetString()!;
        await Flows.WaitReview(owner, head);
        var ai = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        var reviewer = await ai.AgentRuns.AsNoTracking().Where(r => r.Role == "reviewer").OrderByDescending(r => r.CreatedAt).FirstAsync();
        Assert.Contains(JsonSerializer.Deserialize<List<string>>(reviewer.SourcesJson)!, s => s.StartsWith("lib/format.js:1-"));

        // With no budget the reviewer only gets the diff.
        Assert.True((await owner.PutAsJsonAsync("/v1/admin/ai/settings", new { reviewContextTokens = 0, reviewToolCalls = 0 })).IsSuccessStatusCode);
        var head2 = (await (await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group",
            files = new Dictionary<string, string?> { ["lib/print.js"] = Use + "// v2\n" }, message = "print v2" })).Data()).GetProperty("sha").GetString()!;
        await Flows.WaitReview(owner, head2);
        var second = await ai.AgentRuns.AsNoTracking().Where(r => r.Role == "reviewer").OrderByDescending(r => r.CreatedAt).FirstAsync();
        Assert.DoesNotContain(JsonSerializer.Deserialize<List<string>>(second.SourcesJson)!, s => s.StartsWith("lib/format.js:"));
        Assert.Contains("ai_settings.updated", (await owner.GetData("/v1/admin/audit?action=ai_settings.updated")).GetRawText());
    }

    [Fact]
    public async Task Tools_read_only_this_commit_and_find_declarations()
    {
        await Flows.Reviewed(f);
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var projects = sp.GetRequiredService<ProjectsDbContext>();
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == Api.DemoSeed.RepoId);
        var server = await sp.GetRequiredService<AccessDbContext>().GitServers.AsNoTracking().FirstAsync(s => s.Id == repo.GitServerId);
        var host = sp.GetServices<IGitHost>().First(h => h.Kind == server.Kind);
        var pr = await projects.Pulls.AsNoTracking().FirstAsync(p => p.RepoId == repo.Id);
        var tools = ReviewTools.Create(projects, repo, server, host, new GitRepoRef(repo.Owner, repo.Name), pr.HeadSha, []);
        JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

        var read = await tools.RunAsync("read_file", Args(new { path = "server.js", start_line = 1, end_line = 3 }), default);
        Assert.StartsWith("server.js (lines 1-3 of", read);
        Assert.Contains("1: const http = require('http');", read);
        Assert.StartsWith("Error", await tools.RunAsync("read_file", Args(new { path = "../etc/passwd" }), default));
        Assert.StartsWith("Error", await tools.RunAsync("read_file", Args(new { path = "nope.js" }), default));
        Assert.Contains("lib/validate.js:1-", await tools.RunAsync("find_symbol", Args(new { name = "validateQuestion" }), default));
        Assert.Equal(["server.js:1-3@" + pr.HeadSha[..7]], tools.Reads);
        // A range already returned is not sent again (saves tokens).
        Assert.Contains("already returned", await tools.RunAsync("read_file", Args(new { path = "server.js", start_line = 1, end_line = 3 }), default));
        // Git and Runbox internals and absolute paths are out of reach.
        foreach (var bad in new[] { ".git/config", "/etc/passwd", ".runbox/mocks.json", "a/../../x", "C:/x" })
            Assert.StartsWith("Error", await tools.RunAsync("read_file", Args(new { path = bad }), default));
        Assert.Contains("server.js", await tools.RunAsync("list_files", Args(new { path_prefix = "" }), default));
        Assert.Contains("server.js:1:", await tools.RunAsync("search_code", Args(new { query = "require('http')" }), default));
        Assert.Contains("validateQuestion", await tools.RunAsync("find_references", Args(new { name = "validateQuestion" }), default));
    }

    [Fact]
    public void Claude_requests_cache_the_stable_prefix_and_the_conversation_and_stop_tools_when_spent()
    {
        var req = new ModelRequest(AgentRole.Reviewer, "claude-haiku-5-5", "role rules", "diff", null, 1000)
        {
            CachedPrefix = "repository summary", Tools = ReviewTools.Definitions, MaxToolCalls = 2,
        };
        var withTools = AnthropicModelProvider.BuildParams(req, [new UserMessageParam { Content = "diff" }], allowTools: true);
        // The SDK keeps the exact request body it sends in RawBodyData.
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(withTools));
        var body = doc.RootElement.GetProperty("RawBodyData");
        var system = body.GetProperty("system");
        Assert.Equal("repository summary", system[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.False(system[1].TryGetProperty("cache_control", out _));
        Assert.Equal("ephemeral", body.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal(["list_files", "read_file", "find_symbol", "find_references", "search_code"], body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!));
        Assert.Equal("auto", body.GetProperty("tool_choice").GetProperty("type").GetString());

        using var spentDoc = JsonDocument.Parse(JsonSerializer.Serialize(AnthropicModelProvider.BuildParams(req, [new UserMessageParam { Content = "diff" }], allowTools: false)));
        var spent = spentDoc.RootElement.GetProperty("RawBodyData");
        Assert.Equal("none", spent.GetProperty("tool_choice").GetProperty("type").GetString());
        Assert.Equal(5, spent.GetProperty("tools").GetArrayLength());   // same tools, so the cached prefix still matches
    }
}
