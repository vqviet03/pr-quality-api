using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace PrQuality.Costs.Sources;

/// <summary>
/// Anthropic organization through the Admin API (key "sk-ant-admin…", created by an organization admin):
/// cost report (USD per day, workspace and line item), token usage per model and API key (daily, and hourly for the
/// last two days), API keys, workspaces, members and Claude Code usage per person and day.
/// </summary>
public sealed class AnthropicSource : ICostSource
{
    public string Provider => CostProviders.Anthropic;
    public string Secret => "required";
    public string[] Settings => [];
    public string[] RequiredSettings => [];

    private static Action<HttpRequestHeaders> Auth(CostSourceContext c) => h =>
    {
        h.Add("x-api-key", c.Secret);
        h.Add("anthropic-version", "2023-06-01");
        h.UserAgent.ParseAdd("cqe-cost-sync/1.0");
    };

    private static string Base(CostSourceContext c) => c.BaseUrl("anthropic", "https://api.anthropic.com") + "/v1/organizations";

    public async Task<Dictionary<string, string?>> TestAsync(CostSourceContext c)
    {
        if (c.Secret is null || !c.Secret.StartsWith("sk-ant-admin", StringComparison.Ordinal))
            throw new CostSourceException("admin_key_required", "Cần Admin API key (bắt đầu bằng sk-ant-admin…), không phải API key thường. Tạo ở Console → Settings → Admin keys (tài khoản phải thuộc một tổ chức).");
        try
        {
            var me = await Http.GetAsync(c.Http, Base(c) + "/me", Auth(c), c.Ct, "Anthropic");
            return new() { ["organization"] = J.S(me["name"]), ["organizationId"] = J.S(me["id"]) };
        }
        catch (CostSourceException e) when (e.Status == 404)
        {
            await Http.GetAsync(c.Http, Base(c) + "/workspaces?limit=1", Auth(c), c.Ct, "Anthropic");
            return new() { ["organization"] = null };
        }
    }

    public async Task SyncAsync(CostSourceContext c, SyncBatch b)
    {
        foreach (var (k, v) in await TestAsync(c)) b.Account[k] = v;
        var from = c.From; var to = c.To.AddDays(1);

        var users = new Dictionary<string, string>();
        await b.OptionalAsync("Thành viên", async () =>
        {
            foreach (var u in await PagedAsync(c, "/users?limit=100"))
            {
                var id = J.S(u["id"]) ?? "";
                users[id] = J.S(u["email"]) ?? J.S(u["name"]) ?? id;
                var r = b.Resource("member", id, J.S(u["name"]) ?? users[id]);
                r.Status = J.S(u["role"]); r.CreatedAt = J.T(u["added_at"]);
                r.DetailsJson = Shared.Json.Serialize(new { email = J.S(u["email"]), role = J.S(u["role"]) });
            }
        });

        var workspaces = new Dictionary<string, string> { ["default"] = "Default" };
        await b.OptionalAsync("Workspace", async () =>
        {
            b.Resource("workspace", "default", "Default").Status = "active";
            foreach (var w in await PagedAsync(c, "/workspaces?limit=100&include_archived=true"))
            {
                var id = J.S(w["id"]) ?? "";
                workspaces[id] = J.S(w["name"]) ?? id;
                var r = b.Resource("workspace", id, workspaces[id]);
                r.CreatedAt = J.T(w["created_at"]);
                r.Status = J.S(w["archived_at"]) is null ? "active" : "archived";
            }
        });

        var keys = new Dictionary<string, string>();
        await b.OptionalAsync("API key", async () =>
        {
            foreach (var k in await PagedAsync(c, "/api_keys?limit=100"))
            {
                var id = J.S(k["id"]) ?? "";
                keys[id] = J.S(k["name"]) ?? id;
                var r = b.Resource("api_key", id, keys[id]);
                r.Status = J.S(k["status"]);
                r.CreatedAt = J.T(k["created_at"]);
                var by = J.S(k["created_by"]?["id"]);
                r.CreatedBy = by is null ? null : users.GetValueOrDefault(by, by);
                var ws = J.S(k["workspace_id"]) ?? "default";
                r.Parent = workspaces.GetValueOrDefault(ws, ws);
                r.DetailsJson = Shared.Json.Serialize(new { hint = J.S(k["partial_key_hint"]), workspaceId = ws });
            }
        });

        // Cost report: amounts are decimal strings in cents.
        var costQuery = $"/cost_report?starting_at={Http.Iso(from)}&ending_at={Http.Iso(to)}&bucket_width=1d&group_by[]=workspace_id&group_by[]=description&limit=31";
        foreach (var bucket in await PagedAsync(c, costQuery))
        {
            var day = J.Day(J.T(bucket["starting_at"]) ?? c.Now);
            foreach (var r in J.Arr(bucket["results"]))
            {
                var usd = J.D(r["amount"]) / 100m;
                var ws = J.S(r["workspace_id"]) ?? "default";
                var costType = J.S(r["cost_type"]) ?? "tokens";
                b.Cost(ServiceName(costType), J.S(r["description"]) ?? costType, day, usd, resourceType: "workspace", resourceId: ws,
                    resourceName: workspaces.GetValueOrDefault(ws, ws), model: J.S(r["model"]),
                    dims: new { costType, tokenType = J.S(r["token_type"]), contextWindow = J.S(r["context_window"]), serviceTier = J.S(r["service_tier"]) });
            }
        }
        b.CostRange = (from, c.To);

        // Token usage per day, model, API key and workspace.
        var lastUsed = new Dictionary<string, DateTimeOffset>();
        var dayQuery = $"/usage_report/messages?starting_at={Http.Iso(from)}&ending_at={Http.Iso(to)}&bucket_width=1d&group_by[]=model&group_by[]=api_key_id&group_by[]=workspace_id&limit=31";
        foreach (var bucket in await PagedAsync(c, dayQuery))
        {
            var start = J.T(bucket["starting_at"]) ?? c.Now;
            foreach (var r in J.Arr(bucket["results"]))
            {
                var key = J.S(r["api_key_id"]);
                var keyId = key ?? "console";
                var keyName = key is null ? "Console / Workbench" : keys.GetValueOrDefault(key, key);
                var ws = J.S(r["workspace_id"]) ?? "default";
                var total = AddTokens(b, start, "day", r, keyId, keyName, J.S(r["model"]), new { workspace = workspaces.GetValueOrDefault(ws, ws) });
                if (total > 0 && key is not null && (!lastUsed.TryGetValue(key, out var t) || start > t)) lastUsed[key] = start;
            }
        }
        b.UsageRanges["day"] = (new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

        // The last 48 hours per hour and model (what is being used right now).
        await b.OptionalAsync("Theo giờ", async () =>
        {
            var hFrom = new DateTimeOffset(c.Now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-1);
            var hQuery = $"/usage_report/messages?starting_at={hFrom:yyyy-MM-ddTHH:mm:ssZ}&ending_at={hFrom.AddDays(2):yyyy-MM-ddTHH:mm:ssZ}&bucket_width=1h&group_by[]=model&group_by[]=api_key_id&limit=48";
            foreach (var bucket in await PagedAsync(c, hQuery))
            {
                var start = J.T(bucket["starting_at"]) ?? c.Now;
                foreach (var r in J.Arr(bucket["results"]))
                {
                    var key = J.S(r["api_key_id"]);
                    var total = AddTokens(b, start, "hour", r, key ?? "console", key is null ? "Console / Workbench" : keys.GetValueOrDefault(key, key), J.S(r["model"]), null);
                    if (total > 0 && key is not null && (!lastUsed.TryGetValue(key, out var t) || start.AddHours(1) > t)) lastUsed[key] = start.AddHours(1);
                }
            }
            b.UsageRanges["hour"] = (hFrom, hFrom.AddDays(2));
        });
        foreach (var (key, at) in lastUsed) b.Resource("api_key", key, keys.GetValueOrDefault(key, key)).LastUsedAt = at;

        // Claude Code (API-billed): sessions, lines, commits, PRs and estimated cost per person and day.
        await b.OptionalAsync("Claude Code", async () =>
        {
            var start = c.From < c.To.AddDays(-30) ? c.To.AddDays(-30) : c.From;
            for (var d = start; d <= c.To; d = d.AddDays(1))
                foreach (var r in await PagedAsync(c, $"/usage_report/claude_code?starting_at={d:yyyy-MM-dd}&limit=1000"))
                {
                    var actor = J.S(r["actor"]?["email_address"]) ?? J.S(r["actor"]?["api_key_name"]) ?? "?";
                    decimal cost = 0; long tokens = 0;
                    var models = new JsonArray();
                    foreach (var m in J.Arr(r["model_breakdown"]))
                    {
                        var usd = J.D(m["estimated_cost"]?["amount"]) / 100m;
                        var t = J.L(m["tokens"]?["input"]) + J.L(m["tokens"]?["output"]) + J.L(m["tokens"]?["cache_read"]) + J.L(m["tokens"]?["cache_creation"]);
                        cost += usd; tokens += t;
                        models.Add(new JsonObject { ["model"] = J.S(m["model"]), ["tokens"] = t, ["costUsd"] = usd });
                    }
                    var core = r["core_metrics"];
                    var sessions = J.L(core?["num_sessions"]);
                    var day = DateOnly.TryParse(J.S(r["date"])?[..Math.Min(10, J.S(r["date"])!.Length)], out var dd) ? dd : d;
                    var at = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    b.Activity($"cc:{day:yyyyMMdd}:{actor}:{J.S(r["terminal_type"])}", at, "claude_code", $"Claude Code · {sessions} phiên", J.S(r["terminal_type"]), actor, null, null, cost, null,
                        new
                        {
                            sessions, tokens, models,
                            linesAdded = J.L(core?["lines_of_code"]?["added"]), linesRemoved = J.L(core?["lines_of_code"]?["removed"]),
                            commits = J.L(core?["commits_by_claude_code"]), pullRequests = J.L(core?["pull_requests_by_claude_code"]),
                        });
                    var res = b.Resource("claude_code_user", actor, actor);
                    if (res.LastUsedAt is null || at > res.LastUsedAt) res.LastUsedAt = at;
                    b.Use(at, "day", "claude_code_sessions", "sessions", sessions, "Claude Code", "claude_code_user", actor, actor);
                }
        });
    }

    private static long AddTokens(SyncBatch b, DateTimeOffset start, string g, JsonNode r, string keyId, string keyName, string? model, object? dims)
    {
        var input = J.L(r["uncached_input_tokens"]);
        var cacheWrite = J.L(r["cache_creation"]?["ephemeral_5m_input_tokens"]) + J.L(r["cache_creation"]?["ephemeral_1h_input_tokens"]);
        var cacheRead = J.L(r["cache_read_input_tokens"]);
        var output = J.L(r["output_tokens"]);
        var search = J.L(r["server_tool_use"]?["web_search_requests"]);
        b.Use(start, g, "input_tokens", "tokens", input, "Messages API", "api_key", keyId, keyName, model, dims);
        b.Use(start, g, "cache_write_tokens", "tokens", cacheWrite, "Messages API", "api_key", keyId, keyName, model, dims);
        b.Use(start, g, "cache_read_tokens", "tokens", cacheRead, "Messages API", "api_key", keyId, keyName, model, dims);
        b.Use(start, g, "output_tokens", "tokens", output, "Messages API", "api_key", keyId, keyName, model, dims);
        b.Use(start, g, "web_search_requests", "requests", search, "Web search", "api_key", keyId, keyName, model, dims);
        return input + cacheWrite + cacheRead + output;
    }

    private static string ServiceName(string costType) => costType switch
    {
        "tokens" => "Messages API",
        "web_search" => "Web search",
        "code_execution" => "Code execution",
        _ => costType,
    };

    /// <summary>Report endpoints page with next_page; list endpoints with has_more + last_id.</summary>
    private static async Task<List<JsonNode>> PagedAsync(CostSourceContext c, string path)
    {
        var all = new List<JsonNode>();
        string? page = null, after = null;
        for (var i = 0; i < 50; i++)
        {
            var url = Base(c) + path + (page is null ? "" : $"&page={Http.Q(page)}") + (after is null ? "" : $"&after_id={Http.Q(after)}");
            var res = await Http.GetAsync(c.Http, url, Auth(c), c.Ct, "Anthropic");
            all.AddRange(J.Arr(res["data"]));
            if (res["has_more"]?.GetValue<bool>() != true) break;
            page = J.S(res["next_page"]);
            after = page is null ? J.S(res["last_id"]) : null;
            if (page is null && after is null) break;
        }
        return all;
    }
}
