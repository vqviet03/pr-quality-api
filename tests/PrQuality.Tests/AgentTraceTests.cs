using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>Each task shows what its agents did: runs with their steps (start, tool calls, done), only for readers of the repository.</summary>
public sealed class AgentTraceTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Review_and_solution_traces_list_agent_runs_with_steps_for_readers_only()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var runId = (await owner.GetData($"/v1/pulls/{prId}")).GetProperty("latestRun").GetProperty("id").GetString();
        var review = await owner.GetData($"/v1/agent-runs?subject=review_run:{runId}");
        var roles = review.EnumerateArray().Select(r => r.GetProperty("role").GetString()).ToList();
        Assert.Contains("pr_reader", roles);
        Assert.Contains("reviewer", roles);
        Assert.All(review.EnumerateArray(), r =>
        {
            var kinds = r.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("kind").GetString()).ToList();
            Assert.Equal("start", kinds.First());
            Assert.Contains(kinds.Last(), new[] { "done", "error" });
        });

        // The fix proposer searches the repository with the tools: the call shows as a step.
        var finding = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().First(x => x.GetProperty("severity").GetString() == "high").GetProperty("id").GetString();
        var sol = (await Http.Eventually(() => owner.GetData($"/v1/findings/{finding}/solutions"), l => l.GetArrayLength() > 0 && l[0].GetProperty("status").GetString() != "Proposing"))[0].GetProperty("id").GetString();
        var trace = await owner.GetData($"/v1/agent-runs?subject=solution:{sol}");
        Assert.Contains(trace[0].GetProperty("steps").EnumerateArray(), s => s.GetProperty("kind").GetString() == "tool" && s.GetProperty("name").GetString() == "search_code");

        Assert.All(trace[0].GetProperty("steps").EnumerateArray().Where(s => s.GetProperty("kind").GetString() == "tool"),
            step => Assert.Equal("", step.GetProperty("detail").GetString()));

        // Someone without access to the repository sees nothing; bad subjects are refused.
        var outsider = await f.LoginAsync("khoa-le");
        Assert.Equal(0, (await outsider.GetData($"/v1/agent-runs?subject=review_run:{runId}")).GetArrayLength());
        Assert.Equal("invalid_subject", await (await owner.GetAsync("/v1/agent-runs?subject=drop:table")).ErrorCode());
    }
}
