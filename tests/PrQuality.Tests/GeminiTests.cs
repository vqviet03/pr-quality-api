using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>The Gemini provider against a local stand-in for the Gemini API: tool loop, signatures, usage, streaming, errors.</summary>
public sealed class GeminiTests
{
    private sealed class Key : ISecretStore { public string? Get(string? r) => r == "gemini-api-key" ? "g-key" : null; }

    private sealed class Factory : IHttpClientFactory { public HttpClient CreateClient(string name) => new(); }

    private static async Task<(WebApplication App, List<JsonNode> Bodies, List<string> Keys)> FakeAsync()
    {
        var bodies = new List<JsonNode>();
        var keys = new List<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        app.MapPost("/v1beta/models/{action}", async (string action, HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body))!;
            lock (bodies) { bodies.Add(body); keys.Add(http.Request.Headers["x-goog-api-key"].ToString()); }
            if (action.StartsWith("blocked")) { await http.Response.WriteAsJsonAsync(new { promptFeedback = new { blockReason = "SAFETY" } }); return; }
            if (action.StartsWith("busy")) { http.Response.StatusCode = 429; await http.Response.WriteAsJsonAsync(new { error = new { code = 429, message = "Resource exhausted" } }); return; }
            if (action.EndsWith(":streamGenerateContent"))
            {
                http.Response.ContentType = "text/event-stream";
                foreach (var piece in new[] { "Xin ", "chào" })
                    await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { candidates = new[] { new { content = new { role = "model", parts = new[] { new { text = piece } } } } } })}\r\n\r\n");
                await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { candidates = new[] { new { content = new { role = "model", parts = new[] { new { text = "!" } } }, finishReason = "STOP" } }, usageMetadata = new { promptTokenCount = 50, candidatesTokenCount = 3, thoughtsTokenCount = 7 } })}\r\n\r\n");
                return;
            }
            var turn = bodies.Count;
            var mode = body["toolConfig"]?["functionCallingConfig"]?["mode"]?.ToString();
            object reply = mode == "NONE" || body["tools"] is null
                ? new { candidates = new[] { new { content = new { role = "model", parts = new object[] { new { text = "{\"summary\":\"done\"}" } } }, finishReason = "STOP" } },
                        usageMetadata = new { promptTokenCount = 300, cachedContentTokenCount = 200, candidatesTokenCount = 5, thoughtsTokenCount = 20 } }
                : new { candidates = new[] { new { content = new { role = "model", parts = new object[]
                    {
                        new { text = "Đọc file.", thought = true },
                        new { functionCall = new { name = "read_file", args = new { path = "server.js", start_line = turn } }, thoughtSignature = $"sig{turn}" },
                    } }, finishReason = "STOP" } },
                        usageMetadata = new { promptTokenCount = 100, cachedContentTokenCount = turn == 1 ? 0 : 80, candidatesTokenCount = 10, thoughtsTokenCount = 30 } };
            await http.Response.WriteAsJsonAsync(reply);
        });
        await app.StartAsync();
        return (app, bodies, keys);
    }

    private static GeminiModelProvider Provider(string url) =>
        new(new Key(), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AI:GeminiBaseUrl"] = url }).Build(), new Factory());

    [Fact]
    public async Task Answers_tool_calls_echoes_the_model_turn_with_its_signature_and_counts_cached_and_thinking_tokens()
    {
        var (app, bodies, keys) = await FakeAsync();
        await using var _ = app;
        var calls = new List<string>();
        var req = new ModelRequest(AgentRole.Reviewer, "gemini-3.8-flash", "rules", "diff", null, 1000)
        {
            CachedPrefix = "summary", Tools = PrQuality.Review.ReviewTools.Definitions, MaxToolCalls = 2,
            OnTool = (name, input, _) => { calls.Add($"{name}:{input.GetProperty("start_line").GetInt32()}"); return Task.FromResult($"contents {calls.Count}"); },
        };
        var res = await Provider(app.Urls.First()).CompleteAsync(new AiProvider { Kind = "gemini", ApiKeySecretRef = "gemini-api-key" }, req, default);

        Assert.Equal("{\"summary\":\"done\"}", res.Text);
        Assert.Equal(["read_file:1", "read_file:2"], calls);
        Assert.Equal(2, res.ToolCalls);
        Assert.Equal(3, bodies.Count);
        Assert.All(keys, k => Assert.Equal("g-key", k));
        // The cacheable prefix leads the system instruction; tools stay declared, the last turn only switches calling off.
        Assert.StartsWith("summary", bodies[0]["systemInstruction"]!["parts"]![0]!["text"]!.ToString());
        Assert.Equal("AUTO", bodies[0]["toolConfig"]!["functionCallingConfig"]!["mode"]!.ToString());
        Assert.Equal("NONE", bodies[2]["toolConfig"]!["functionCallingConfig"]!["mode"]!.ToString());
        // Turn 2 carries the model's turn unchanged (signature included) and the function response.
        var contents = bodies[1]["contents"]!.AsArray();
        Assert.Equal("model", contents[1]!["role"]!.ToString());
        Assert.Equal("sig1", contents[1]!["parts"]![1]!["thoughtSignature"]!.ToString());
        Assert.Equal("contents 1", contents[2]!["parts"]![0]!["functionResponse"]!["response"]!["result"]!.ToString());
        // Input excludes cached tokens; thinking tokens are billed as output.
        Assert.Equal(100 + 20 + 100, res.InputTokens);
        Assert.Equal(80 + 200, res.CacheReadTokens);
        Assert.Equal(40 + 40 + 25, res.OutputTokens);
    }

    [Fact]
    public async Task Streams_text_and_maps_blocks_and_rate_limits_to_transient_errors()
    {
        var (app, _, _) = await FakeAsync();
        await using var __ = app;
        var p = Provider(app.Urls.First());
        var cfg = new AiProvider { Kind = "gemini", ApiKeySecretRef = "gemini-api-key" };
        var pieces = new List<string>();
        var res = await p.StreamAsync(cfg, new ModelRequest(AgentRole.Explainer, "gemini-3.1-flash-lite", "s", "u", null, 500), t => { pieces.Add(t); return Task.CompletedTask; }, default);
        Assert.Equal(["Xin ", "chào", "!"], pieces);
        Assert.Equal("Xin chào!", res.Text);
        Assert.Equal(50, res.InputTokens);
        Assert.Equal(10, res.OutputTokens);

        var blocked = await Assert.ThrowsAsync<TransientAiException>(() => p.CompleteAsync(cfg, new ModelRequest(AgentRole.Explainer, "blocked-model", "s", "u", null, 500), default));
        Assert.Contains("SAFETY", blocked.Message);
        var busy = await Assert.ThrowsAsync<TransientAiException>(() => p.CompleteAsync(cfg, new ModelRequest(AgentRole.Explainer, "busy-model", "s", "u", null, 500), default));
        Assert.Contains("429", busy.Message);
        var noKey = await Assert.ThrowsAsync<TransientAiException>(() => p.CompleteAsync(new AiProvider { Kind = "gemini", ApiKeySecretRef = "missing" }, new ModelRequest(AgentRole.Explainer, "m", "s", "u", null, 500), default));
        Assert.Contains("Missing secret", noKey.Message);
    }

    [Fact]
    public void Gemini_prices_cover_long_prompts_and_the_catalog_offers_gemini_presets()
    {
        var pro = ModelCatalog.Find("gemini-3.1-pro-preview")!;
        Assert.Equal("gemini", pro.Kind);
        Assert.Equal(2m * 100_000 / 1_000_000 + 12m * 1000 / 1_000_000, ModelCatalog.Cost(pro.Price, new TokenUsage(100_000, 1000)));
        Assert.Equal(4m * 300_000 / 1_000_000 + 18m * 1000 / 1_000_000, ModelCatalog.Cost(pro.Price, new TokenUsage(300_000, 1000)));
        var economy = ModelCatalog.Presets.Single(p => p.Kind == "gemini" && p.Id == "economy");
        Assert.All(economy.TaskModels.Values, m => Assert.Equal("gemini", ModelCatalog.Find(m)!.Kind));
        Assert.Contains(AgentRole.RunboxEnv.Name, economy.TaskModels.Keys);
    }
}
