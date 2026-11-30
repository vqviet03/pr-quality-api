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

/// <summary>The Claude provider's tool loop against a local stand-in for the Messages API (no network, no key).</summary>
public sealed class ToolLoopTests
{
    private sealed class Key : ISecretStore { public string? Get(string? r) => "test-key"; }

    private static string Reply(string id, object[] content, string stop, int input, int output, int cacheRead = 0) => JsonSerializer.Serialize(new
    {
        id, type = "message", role = "assistant", model = "claude-haiku-5-5", content, stop_reason = stop, stop_sequence = (string?)null,
        usage = new { input_tokens = input, output_tokens = output, cache_creation_input_tokens = 0, cache_read_input_tokens = cacheRead },
    });

    [Fact]
    public async Task Answers_tool_calls_echoes_the_turn_and_stops_at_the_limit()
    {
        var bodies = new List<JsonNode>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = b.Build();
        app.MapPost("/v1/messages", async (HttpContext http) =>
        {
            var body = (await JsonNode.ParseAsync(http.Request.Body))!;
            lock (bodies) bodies.Add(body);
            var turn = bodies.Count;
            var toolUse = new { type = "tool_use", id = $"tu_{turn}", name = "read_file", input = new { path = "server.js", start_line = turn } };
            // The model keeps asking for more until tools are switched off for the last turn.
            var json = body["tool_choice"]?["type"]?.GetValue<string>() == "none"
                ? Reply($"m{turn}", [new { type = "text", text = "{\"summary\":\"done\"}" }], "end_turn", 10, 5, 100)
                : Reply($"m{turn}", [new { type = "thinking", thinking = "", signature = $"sig{turn}" }, new { type = "text", text = "Reading." }, toolUse], "tool_use", 10, 5, turn == 1 ? 0 : 100);
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(json);
        });
        await app.StartAsync();
        var url = app.Urls.First();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AI:AnthropicBaseUrl"] = url }).Build();
        var provider = new AnthropicModelProvider(new Key(), config);
        var calls = new List<string>();
        var req = new ModelRequest(AgentRole.Reviewer, "claude-haiku-5-5", "rules", "diff", null, 1000)
        {
            CachedPrefix = "summary", Tools = PrQuality.Review.ReviewTools.Definitions, MaxToolCalls = 2,
            OnTool = (name, input, _) => { calls.Add($"{name}:{input.GetProperty("start_line").GetInt32()}"); return Task.FromResult($"contents {calls.Count}"); },
        };
        var res = await provider.CompleteAsync(new AiProvider { ApiKeySecretRef = "anthropic-api-key" }, req, default);

        Assert.Equal("{\"summary\":\"done\"}", res.Text);
        Assert.Equal(["read_file:1", "read_file:2"], calls);
        Assert.Equal(2, res.ToolCalls);
        Assert.Equal(3, bodies.Count);
        Assert.Equal(30, res.InputTokens);
        Assert.Equal(200, res.CacheReadTokens);

        // Turn 2 carries turn 1 back unchanged (thinking signature included) and the tool result for its id.
        var messages = bodies[1]["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        var assistant = messages[1]!["content"]!.AsArray();
        Assert.Equal("sig1", assistant.First(c => c!["type"]!.GetValue<string>() == "thinking")!["signature"]!.GetValue<string>());
        Assert.Equal("tu_1", assistant.First(c => c!["type"]!.GetValue<string>() == "tool_use")!["id"]!.GetValue<string>());
        var result = messages[2]!["content"]!.AsArray()[0]!;
        Assert.Equal("tool_result", result["type"]!.GetValue<string>());
        Assert.Equal("tu_1", result["tool_use_id"]!.GetValue<string>());
        // Every turn keeps the same cached prefix and tool list; only the last forbids calling tools.
        Assert.All(bodies, x => Assert.Equal("summary", x["system"]![0]!["text"]!.GetValue<string>()));
        Assert.All(bodies, x => Assert.Equal(2, x["tools"]!.AsArray().Count));
        Assert.Equal(["auto", "auto", "none"], bodies.Select(x => x["tool_choice"]!["type"]!.GetValue<string>()));
    }
}
