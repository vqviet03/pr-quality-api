using System.Text.Json;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>Every finding of a review, not only security ones, is checked by a second agent that tries to disprove it.</summary>
public sealed class FindingRefuterTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Review_findings_are_cross_checked_by_the_refuter_agent()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var runId = (await owner.GetData($"/v1/pulls/{prId}")).GetProperty("latestRun").GetProperty("id").GetString();
        var roles = (await owner.GetData($"/v1/agent-runs?subject=review_run:{runId}")).EnumerateArray().Select(r => r.GetProperty("role").GetString()).ToList();
        Assert.Contains("finding_refuter", roles);
        var items = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, x => x.GetProperty("verification").GetString() is "confirmed" or "verified");
    }

    [Fact]
    public void A_rejected_finding_is_dropped_and_a_missing_verdict_keeps_the_finding_as_it_was()
    {
        var r = new FindingRefuter.Result(new Dictionary<int, RefuterVerdict> { [0] = new(0, "rejected", "x"), [1] = new(1, "confirmed", "y") }, []);
        Assert.True(r.Rejected(0));
        Assert.False(r.Rejected(1));
        Assert.Equal("confirmed", r.Verification(1, "hypothesis"));
        Assert.Equal("hypothesis", r.Verification(2, "hypothesis"));
    }
}
