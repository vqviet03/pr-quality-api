using System.Net.Http.Json;
using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>Staff choose models per task in the portal; each call is priced by the model it used.</summary>
public sealed class AiModelTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Catalog_lists_models_presets_and_a_usage_profile_and_calls_are_priced_by_their_task_model()
    {
        var owner = await f.LoginAsync("minh-tran");
        var catalog = await owner.GetData("/v1/admin/ai/catalog");
        Assert.Contains(catalog.GetProperty("models").EnumerateArray(), m => m.GetProperty("id").GetString() == "claude-haiku-5-5"
            && m.GetProperty("price").GetProperty("input").GetDecimal() == 0.10m);
        // Presets per provider kind: Claude and Gemini each offer economy, balanced and quality.
        foreach (var kind in new[] { "anthropic", "gemini" })
            Assert.Equal(["economy", "balanced", "quality"], catalog.GetProperty("presets").EnumerateArray().Where(p => p.GetProperty("kind").GetString() == kind).Select(p => p.GetProperty("id").GetString()!));
        Assert.Contains(catalog.GetProperty("models").EnumerateArray(), m => m.GetProperty("id").GetString() == "gemini-3.1-flash-lite" && m.GetProperty("kind").GetString() == "gemini");
        Assert.Equal("demo", catalog.GetProperty("usage").GetProperty("source").GetString());
        Assert.True(catalog.GetProperty("usage").GetProperty("perRole").TryGetProperty("reviewer", out _));

        // Defaults for a new organization: the economy preset.
        var providers = await owner.GetData("/v1/admin/providers");
        var claude = providers.GetProperty("providers").EnumerateArray().First(p => p.GetProperty("kind").GetString() == "anthropic");
        Assert.Equal("claude-haiku-5-5", claude.GetProperty("defaultModel").GetString());

        // The fixture provider answers questions with a task model whose price the staff overrode.
        var fixture = providers.GetProperty("providers").EnumerateArray().First(p => p.GetProperty("kind").GetString() == "fixture");
        var id = fixture.GetProperty("id").GetString();
        var bad = await owner.PutAsJsonAsync($"/v1/admin/providers/{id}", Body(fixture, "", null));
        Assert.Equal("invalid_model", await bad.ErrorCode());
        var put = await owner.PutAsJsonAsync($"/v1/admin/providers/{id}", Body(fixture, fixture.GetProperty("defaultModel").GetString()!,
            new Dictionary<string, object> { ["claude-sonnet-5-5"] = new { input = 1m, output = 2m, cacheRead = 0.1m } }));
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
        // The model is chosen per agent: the explainer uses Sonnet on the fixture provider.
        var agents = await owner.GetData("/v1/admin/agents");
        var explainer = agents.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("role").GetString() == "explainer");
        var choose = await owner.PutAsJsonAsync("/v1/admin/agents/explainer", AgentTests.Body(explainer, providerId: Guid.Parse(id!), model: "claude-sonnet-5-5"));
        Assert.True(choose.IsSuccessStatusCode, await choose.Content.ReadAsStringAsync());

        var (asker, _) = await Flows.Reviewed(f);
        var sent = await (await asker.PostAsJsonAsync("/v1/ask", new { text = "Nhóm câu hỏi được tạo ở đâu?" })).Data();
        Assert.False(string.IsNullOrEmpty(sent.GetProperty("messageId").GetString()));
        var run = await Http.Eventually(async () => (await owner.GetData("/v1/admin/usage")).GetProperty("agentRuns").EnumerateArray()
                .FirstOrDefault(r => r.GetProperty("role").GetString() == "explainer" && r.GetProperty("status").GetString() == "Succeeded"),
            r => r.ValueKind == JsonValueKind.Object);
        Assert.Equal("claude-sonnet-5-5", run.GetProperty("model").GetString());
        var expected = (run.GetProperty("inputTokens").GetInt64() * 1m + run.GetProperty("outputTokens").GetInt64() * 2m) / 1_000_000m;
        Assert.Equal(Math.Round(expected, 6), Math.Round(run.GetProperty("costUsd").GetDecimal(), 6));

        // The change is in the audit log with what it was before.
        var audit = await owner.GetData("/v1/admin/audit?action=ai_provider.updated");
        Assert.Contains("claude-sonnet-5-5", audit.GetRawText());
        Assert.Contains("before", audit.GetRawText());
    }

    private static object Body(JsonElement p, string defaultModel, Dictionary<string, object>? prices) => new
    {
        name = p.GetProperty("name").GetString(), kind = p.GetProperty("kind").GetString(), defaultModel,
        dataClasses = p.GetProperty("dataClasses").EnumerateArray().Select(x => x.GetString()).ToArray(),
        priority = p.GetProperty("priority").GetInt32(), enabled = true, apiKeySecretRef = (string?)null,
        inputPricePerMTok = 0m, outputPricePerMTok = 0m, modelPrices = prices,
    };
}
