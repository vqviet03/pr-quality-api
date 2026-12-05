using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>Money and token counts are for managers who see costs: everyone else sees what the agents did, never what it cost.</summary>
public sealed class CostVisibilityTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Only_people_who_see_costs_get_amounts_tokens_and_the_scan_cost_limit()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var member = await f.LoginAsync("linh-nguyen");
        var runId = (await owner.GetData($"/v1/pulls/{prId}")).GetProperty("latestRun").GetProperty("id").GetString();

        var managerTrace = await owner.GetData($"/v1/agent-runs?subject=review_run:{runId}");
        Assert.All(managerTrace.EnumerateArray(), r =>
        {
            Assert.Equal(JsonValueKind.Number, r.GetProperty("costUsd").ValueKind);
            Assert.Equal(JsonValueKind.Object, r.GetProperty("tokens").ValueKind);
        });
        var memberTrace = await member.GetData($"/v1/agent-runs?subject=review_run:{runId}");
        Assert.True(memberTrace.GetArrayLength() > 0);
        Assert.All(memberTrace.EnumerateArray(), r =>
        {
            Assert.Equal(JsonValueKind.Null, r.GetProperty("costUsd").ValueKind);
            Assert.Equal(JsonValueKind.Null, r.GetProperty("tokens").ValueKind);
        });

        var url = $"/v1/repos/{Api.DemoSeed.RepoId}/scan";
        var managerScan = await owner.GetData(url);
        Assert.Equal(JsonValueKind.Number, managerScan.GetProperty("defaultMaxCostUsd").ValueKind);
        Assert.Equal(JsonValueKind.Number, managerScan.GetProperty("estimate").GetProperty("approxTokens").ValueKind);
        var memberScan = await member.GetData(url);
        Assert.Equal(JsonValueKind.Null, memberScan.GetProperty("defaultMaxCostUsd").ValueKind);
        Assert.Equal(JsonValueKind.Null, memberScan.GetProperty("estimate").GetProperty("approxTokens").ValueKind);
        Assert.Equal(JsonValueKind.Null, memberScan.GetProperty("options").GetProperty("maxCostUsd").ValueKind);
        Assert.DoesNotContain("USD", memberScan.GetRawText());
    }

    [Fact]
    public void A_stop_at_the_cost_limit_reads_without_amounts_for_others()
    {
        var text = "Dừng ở 12/40 file vì đã chạm giới hạn chi phí 1 USD của lần quét (đã dùng 1.0213 USD). Quét lại để đọc tiếp các file còn lại.";
        var shown = PrQuality.Review.ReviewEndpoints.WithoutCosts(text);
        Assert.DoesNotContain("USD", shown);
        Assert.Contains("12/40", shown);
        Assert.Null(new PrQuality.Projects.ScanOptions(MaxCostUsd: 2m).ForViewer(false).MaxCostUsd);
        Assert.Equal(2m, new PrQuality.Projects.ScanOptions(MaxCostUsd: 2m).ForViewer(true).MaxCostUsd);
    }
}
