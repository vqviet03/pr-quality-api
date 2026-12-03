using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using PrQuality.Shared;

namespace PrQuality.AI;

/// <summary>
/// Google Gemini through the Gemini Developer API (key from Google AI Studio, kept in the secret store). Same contract as
/// the Claude provider: system prompt, optional tool loop (function calling, model turns echoed back unchanged so Gemini's
/// thought signatures survive), streaming, and usage with implicitly cached tokens reported as cache reads.
/// </summary>
public sealed class GeminiModelProvider(ISecretStore secrets, IConfiguration config, IHttpClientFactory http) : IModelProvider
{
    public string Kind => "gemini";

    /// <summary>AI:GeminiBaseUrl routes calls through a company gateway; default is the public Gemini API.</summary>
    private string Base => (config["AI:GeminiBaseUrl"] is { Length: > 0 } u ? u : "https://generativelanguage.googleapis.com").TrimEnd('/');

    private static readonly HashSet<string> Blocked = ["SAFETY", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII", "RECITATION"];

    private string Key(AiProvider p) => secrets.Get(p.ApiKeySecretRef) ?? throw new TransientAiException($"Missing secret {p.ApiKeySecretRef}");

    /// <summary>Request body for one turn. The cacheable prefix goes first in the system instruction (Gemini caches repeated prefixes implicitly).</summary>
    public static JsonObject Body(ModelRequest r, JsonArray contents, bool allowTools)
    {
        var system = string.IsNullOrEmpty(r.CachedPrefix) ? r.System : r.CachedPrefix + "\n\n" + r.System;
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
            ["contents"] = contents.DeepClone(),
            // Thinking tokens count against the output limit: leave room so the answer itself is not cut off.
            ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = r.MaxTokens + 8192 },
        };
        if (r.Tools.Count > 0)
        {
            body["tools"] = new JsonArray(new JsonObject
            {
                ["functionDeclarations"] = new JsonArray(r.Tools.Select(t => (JsonNode)new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description,
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = JsonSerializer.SerializeToNode(t.Properties),
                        ["required"] = new JsonArray(t.Required.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    },
                }).ToArray()),
            });
            body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = allowTools ? "AUTO" : "NONE" } };
        }
        // JSON mode with the contract's schema, on the turn that answers (not while the model may still call tools).
        if (r.OutputSchema is { } schema && !allowTools && !AiSchema.IsOpen(schema))
        {
            var gc = (JsonObject)body["generationConfig"]!;
            gc["responseMimeType"] = "application/json";
            gc["responseJsonSchema"] = schema.DeepClone();
        }
        return body;
    }

    private static JsonArray Start(ModelRequest r)
    {
        var parts = new JsonArray(new JsonObject { ["text"] = r.User });
        foreach (var img in r.Images)
        {
            parts.Add(new JsonObject { ["text"] = $"Image: {img.Caption}" });
            parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = img.MediaType, ["data"] = Convert.ToBase64String(img.Data) } });
        }
        return new(new JsonObject { ["role"] = "user", ["parts"] = parts });
    }

    private async Task<JsonNode> PostAsync(AiProvider p, string model, string action, JsonObject body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/v1beta/models/{Uri.EscapeDataString(model)}:{action}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", Key(p));
        HttpResponseMessage res;
        try { res = await http.CreateClient("gemini").SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new TransientAiException(ex.Message); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw Error(res.StatusCode, text);
            return JsonNode.Parse(text) ?? new JsonObject();
        }
    }

    private static TransientAiException Error(HttpStatusCode status, string body)
    {
        string? message = null;
        try { message = JsonNode.Parse(body)?["error"]?["message"]?.ToString(); } catch (JsonException) { }
        message ??= body.Length > 300 ? body[..300] : body;
        return new TransientAiException($"Gemini {(int)status}: {message}");
    }

    private static (long Input, long Output, long CacheRead) Usage(JsonNode? u)
    {
        if (u is null) return (0, 0, 0);
        long N(string k) => u[k]?.GetValue<long>() ?? 0;
        var cached = N("cachedContentTokenCount");
        // Input excludes cached tokens (as the Anthropic API reports it); thinking tokens are billed as output.
        return (Math.Max(0, N("promptTokenCount") + N("toolUsePromptTokenCount") - cached), N("candidatesTokenCount") + N("thoughtsTokenCount"), cached);
    }

    private static void ThrowIfBlocked(JsonNode res)
    {
        if (res["promptFeedback"]?["blockReason"]?.ToString() is { } block) throw new TransientAiException($"Model declined the request ({block})");
        if (res["candidates"]?[0]?["finishReason"]?.ToString() is { } reason && Blocked.Contains(reason)) throw new TransientAiException($"Model declined the request ({reason})");
    }

    private static string TextOf(JsonNode? content) =>
        string.Concat((content?["parts"] as JsonArray ?? []).Where(p => p?["thought"]?.GetValue<bool>() != true).Select(p => p?["text"]?.ToString() ?? ""));

    public async Task<ModelResponse> CompleteAsync(AiProvider config, ModelRequest r, CancellationToken ct)
    {
        var contents = Start(r);
        long input = 0, output = 0, cacheRead = 0;
        var calls = 0;
        while (true)
        {
            // Out of tool calls: one last turn with function calling off makes the model answer with what it has.
            var allowTools = r.Tools.Count > 0 && r.OnTool is not null && calls < r.MaxToolCalls;
            var res = await PostAsync(config, r.Model, "generateContent", Body(r, contents, allowTools), ct);
            var (i, o, c) = Usage(res["usageMetadata"]);
            input += i; output += o; cacheRead += c;
            ThrowIfBlocked(res);
            var content = res["candidates"]?[0]?["content"];
            var parts = content?["parts"] as JsonArray ?? [];
            var functionCalls = parts.Where(p => p?["functionCall"] is not null).ToList();
            if (functionCalls.Count == 0 || !allowTools) return new ModelResponse(TextOf(content), input, output, 0, cacheRead) { ToolCalls = calls };

            // Echo the model turn unchanged (thought signatures included), then answer every call in one user turn.
            contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts.DeepClone() });
            var responses = new JsonArray();
            foreach (var part in functionCalls)
            {
                var call = part!["functionCall"]!;
                var name = call["name"]?.ToString() ?? "";
                calls++;
                string result;
                try { result = await r.OnTool!(name, JsonSerializer.SerializeToElement(call["args"] ?? new JsonObject()), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { result = $"Error: {ex.Message}"; }
                var response = new JsonObject { ["name"] = name, ["response"] = new JsonObject { ["result"] = result } };
                if (call["id"] is { } id) response["id"] = id.DeepClone();
                responses.Add(new JsonObject { ["functionResponse"] = response });
            }
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = responses });
        }
    }

    /// <summary>Streams text as Gemini generates it (server-sent events); usage comes with the last chunk.</summary>
    public async Task<ModelResponse> StreamAsync(AiProvider config, ModelRequest r, Func<string, Task> onText, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/v1beta/models/{Uri.EscapeDataString(r.Model)}:streamGenerateContent?alt=sse")
        {
            Content = new StringContent(Body(r with { Tools = [] }, Start(r), false).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", Key(config));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var text = new StringBuilder();
        (long Input, long Output, long CacheRead) usage = (0, 0, 0);
        try
        {
            using var res = await http.CreateClient("gemini").SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) throw Error(res.StatusCode, await res.Content.ReadAsStringAsync(ct));
            using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:")) continue;
                var chunk = JsonNode.Parse(line[5..].Trim());
                if (chunk is null) continue;
                ThrowIfBlocked(chunk);
                var piece = TextOf(chunk["candidates"]?[0]?["content"]);
                if (piece.Length > 0) { text.Append(piece); await onText(piece); }
                if (chunk["usageMetadata"] is { } u) usage = Usage(u);
            }
        }
        catch (HttpRequestException ex) { throw new TransientAiException(ex.Message); }
        return new ModelResponse(text.ToString(), usage.Input, usage.Output, 0, usage.CacheRead);
    }
}
