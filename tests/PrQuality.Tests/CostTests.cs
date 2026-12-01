using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>Fake Anthropic Admin, Vercel, Neon, Google (OAuth + BigQuery + Cloud Run + Compute) and GitHub APIs on a local port.</summary>
public sealed class FakeCostApis : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string Url { get; }
    public int NeonCalls;
    public static readonly string Yesterday = DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd");
    public static readonly string Today = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");

    public FakeCostApis()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        _app = b.Build();
        var app = _app;
        static IResult J(object o) => Results.Json(o);
        bool Key(HttpContext c, string header, string value) => c.Request.Headers[header].ToString() == value;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Anthropic Admin API
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/anthropic") && !Key(ctx, "x-api-key", "sk-ant-admin01-test")) { ctx.Response.StatusCode = 401; await ctx.Response.WriteAsJsonAsync(new { error = new { message = "invalid x-api-key" } }); return; }
            await next();
        });
        var an = "/anthropic/v1/organizations";
        app.MapGet(an + "/me", () => J(new { id = "org_1", name = "Ees edu" }));
        app.MapGet(an + "/users", () => J(new { data = new[] { new { id = "user_1", email = "owner@ees.test", name = "Owner", role = "admin", added_at = "2026-01-01T00:00:00Z" } }, has_more = false }));
        app.MapGet(an + "/workspaces", () => J(new { data = new[] { new { id = "wrkspc_1", name = "Prod", created_at = "2026-01-02T00:00:00Z", archived_at = (string?)null } }, has_more = false }));
        app.MapGet(an + "/api_keys", () => J(new { data = new[] { new { id = "apikey_1", name = "cqe-prod", status = "active", created_at = "2026-02-01T00:00:00Z", created_by = new { id = "user_1", type = "user" }, workspace_id = "wrkspc_1", partial_key_hint = "sk-ant-api03-ab...yz" } }, has_more = false }));
        app.MapGet(an + "/cost_report", (HttpContext c) => c.Request.Query["page"] == "p2"
            ? J(new { data = new[] { new { starting_at = Today + "T00:00:00Z", results = new[] { new { amount = "49.5", currency = "USD", workspace_id = "wrkspc_1", description = "Claude Haiku 5.5 Usage - Output Tokens", cost_type = "tokens", model = "claude-haiku-5-5", token_type = "output_tokens" } } } }, has_more = false, next_page = (string?)null })
            : J(new { data = new[] { new { starting_at = Today + "T00:00:00Z", results = new[] { new { amount = "150.5", currency = "USD", workspace_id = "wrkspc_1", description = "Claude Haiku 5.5 Usage - Input Tokens", cost_type = "tokens", model = "claude-haiku-5-5", token_type = "uncached_input_tokens" } } } }, has_more = true, next_page = "p2" }));
        app.MapGet(an + "/usage_report/messages", (HttpContext c) => J(new
        {
            data = new[]
            {
                new
                {
                    starting_at = (c.Request.Query["bucket_width"] == "1h" ? DateTime.UtcNow.AddHours(-2).ToString("yyyy-MM-ddTHH:00:00Z") : Yesterday + "T00:00:00Z"),
                    results = new[] { new { uncached_input_tokens = 1000, cache_creation = new { ephemeral_5m_input_tokens = 100, ephemeral_1h_input_tokens = 0 }, cache_read_input_tokens = 500, output_tokens = 200, server_tool_use = new { web_search_requests = 0 }, api_key_id = "apikey_1", workspace_id = "wrkspc_1", model = "claude-haiku-5-5" } },
                },
            },
            has_more = false,
        }));
        app.MapGet(an + "/usage_report/claude_code", (HttpContext c) => c.Request.Query["starting_at"] == Today
            ? J(new { data = new[] { new { date = Today + "T00:00:00Z", actor = new { type = "user_actor", email_address = "dev@ees.test" }, terminal_type = "vscode", core_metrics = new { num_sessions = 3, lines_of_code = new { added = 100, removed = 10 }, commits_by_claude_code = 2, pull_requests_by_claude_code = 1 }, model_breakdown = new[] { new { model = "claude-opus-5-5", tokens = new { input = 10, output = 20, cache_read = 0, cache_creation = 0 }, estimated_cost = new { currency = "USD", amount = "25" } } } } }, has_more = false })
            : J(new { data = Array.Empty<object>(), has_more = false }));

        // Vercel
        app.MapGet("/vercel/v2/user", () => J(new { user = new { username = "vq" } }));
        app.MapGet("/vercel/v2/teams/team_1", () => J(new { name = "vqv1", slug = "vqv1" }));
        app.MapGet("/vercel/v10/projects", () => J(new { projects = new[] { new { id = "prj_1", name = "cqe-web", createdAt = nowMs - 86_400_000, updatedAt = nowMs - 3_600_000, link = new { type = "github", repo = "pr-quality-web", org = "vqviet03" } } } }));
        app.MapGet("/vercel/v1/billing/charges", () => Results.Text(
            $"{{\"BilledCost\":0,\"ListCost\":0.12,\"ChargePeriodStart\":\"{Yesterday}T00:00:00Z\",\"ServiceName\":\"Fast Data Transfer\",\"ConsumedQuantity\":1.5,\"ConsumedUnit\":\"GB\",\"Tags\":{{\"ProjectId\":\"prj_1\",\"ProjectName\":\"cqe-web\"}},\"BillingCurrency\":\"USD\"}}\n" +
            $"{{\"BilledCost\":0,\"ListCost\":0,\"ChargePeriodStart\":\"{Today}T00:00:00Z\",\"ServiceName\":\"Edge Requests\",\"ConsumedQuantity\":2500,\"ConsumedUnit\":\"Requests\",\"Tags\":{{\"ProjectId\":\"prj_1\",\"ProjectName\":\"cqe-web\"}},\"BillingCurrency\":\"USD\"}}\n", "application/jsonl"));
        app.MapGet("/vercel/v6/deployments", () => J(new
        {
            deployments = new[] { new { uid = "dpl_1", name = "cqe-web", projectId = "prj_1", url = "cqe-x.vercel.app", created = nowMs - 7_200_000, buildingAt = nowMs - 7_200_000, ready = nowMs - 7_170_000, state = "READY", target = "production", creator = new { username = "vq" }, meta = new { githubCommitMessage = "Merge pull request #9\n\nbody", githubCommitRef = "main" } } },
            pagination = new { next = (long?)null },
        }));

        // Neon: counters grow by one hour of compute per sync.
        app.MapGet("/neon/users/me", () => J(new { email = "vq@ees.test", plan = "free" }));
        app.MapGet("/neon/projects", () => J(new { projects = new[] { new { id = "proj_1", name = "prq-identity" } } }));
        app.MapGet("/neon/projects/proj_1", () =>
        {
            var n = Interlocked.Increment(ref NeonCalls);
            return J(new { project = new { id = "proj_1", name = "prq-identity", region_id = "aws-us-west-2", created_at = "2026-11-01T00:00:00Z", compute_time_seconds = 3600 * n, active_time_seconds = 7200 * n, written_data_bytes = 1_000_000_000L * n, data_transfer_bytes = 500_000_000L * n, synthetic_storage_size = 40_000_000, consumption_period_start = "2026-12-01T00:00:00Z" } });
        });
        app.MapGet("/neon/projects/proj_1/endpoints", () => J(new { endpoints = new[] { new { id = "ep-1", host = "ep-1.us-west-2.aws.neon.tech", type = "read_write", current_state = "idle", last_active = DateTime.UtcNow.AddMinutes(-30).ToString("O"), branch_id = "br-1" } } }));
        app.MapGet("/neon/projects/proj_1/branches", () => J(new { branches = new[] { new { id = "br-1", name = "main", @default = true, logical_size = 30_000_000 } } }));
        app.MapGet("/neon/projects/proj_1/operations", () => J(new { operations = new[] { new { id = "op-1", action = "start_compute", status = "finished", created_at = DateTime.UtcNow.AddHours(-1).ToString("O"), total_duration_ms = 800, endpoint_id = "ep-1" } } }));

        // Google: OAuth token exchange, BigQuery, Cloud Run, Compute Engine.
        app.MapPost("/google/token", async (HttpContext c) =>
        {
            var form = await c.Request.ReadFormAsync();
            return form["assertion"].ToString().Split('.').Length == 3 ? J(new { access_token = "gtok", expires_in = 3600 }) : Results.StatusCode(400);
        });
        app.MapPost("/google/bigquery/v2/projects/billing-proj/queries", async (HttpContext c) =>
        {
            if (c.Request.Headers.Authorization != "Bearer gtok") return Results.StatusCode(401);
            var body = await JsonDocument.ParseAsync(c.Request.Body);
            var sql = body.RootElement.GetProperty("query").GetString()!;
            if (sql.Contains("COUNT(*) AS n"))
                return J(new { jobComplete = true, schema = new { fields = new[] { new { name = "account" }, new { name = "currency" }, new { name = "last_export" }, new { name = "n" } } }, rows = new[] { new { f = new[] { new { v = "0000-AAAA" }, new { v = "VND" }, new { v = "2026-12-01 00:00:00" }, new { v = "2" } } } } });
            string[] fields = ["day", "service", "sku", "project_id", "project_name", "region", "cost", "credits", "qty", "unit", "currency", "rate", "account"];
            object Row(params string[] v) => new { f = v.Select(x => new { v = x }).ToArray() };
            return J(new
            {
                jobComplete = true, jobReference = new { jobId = "job_1", location = "US" },
                schema = new { fields = fields.Select(x => new { name = x }) },
                rows = new[]
                {
                    Row(Yesterday, "Compute Engine", "E2 Micro Instance Core running in Americas", "eesp", "eesp", "us-west1", "200000", "-200000", "24", "hour", "VND", "25000", "0000-AAAA"),
                    Row(Yesterday, "Cloud Run", "CPU Allocation Time", "eesp", "eesp", "us-west1", "50000", "0", "3600", "vCPU-second", "VND", "25000", "0000-AAAA"),
                },
            });
        });
        app.MapGet("/google/run/v2/projects/eesp/locations/us-west1/services", () => J(new { services = new[] { new { name = "projects/eesp/locations/us-west1/services/prq-runner", uri = "https://prq-runner-x-uw.a.run.app", updateTime = DateTime.UtcNow.AddHours(-3).ToString("O"), template = new { scaling = new { maxInstanceCount = 1 } } } } }));
        app.MapGet("/google/compute/v1/projects/eesp/aggregated/instances", () => J(new { items = new Dictionary<string, object> { ["zones/us-west1-b"] = new { instances = new[] { new { id = "123", name = "prq", status = "RUNNING", machineType = "zones/us-west1-b/machineTypes/e2-micro", zone = "zones/us-west1-b" } } } } }));

        // GitHub
        app.MapGet("/github/user", (HttpContext c) => c.Request.Headers.Authorization == "Bearer ghp_test" ? J(new { login = "vqviet03" }) : Results.StatusCode(401));
        app.MapGet("/github/users/vqviet03/settings/billing/usage", (HttpContext c) => int.Parse(c.Request.Query["month"]!) == DateTime.UtcNow.AddDays(-1).Month
            ? J(new { usageItems = new[] { new { date = Yesterday + "T00:00:00Z", product = "actions", sku = "actions_linux", quantity = 120, unitType = "Minutes", pricePerUnit = 0.008, grossAmount = 0.96, discountAmount = 0.96, netAmount = 0.0, repositoryName = "pr-quality-api" } } })
            : J(new { usageItems = Array.Empty<object>() }));
        app.MapGet("/github/repos/vqviet03/pr-quality-api/actions/runs", () => J(new
        {
            workflow_runs = new[] { new { id = 1, name = "deploy", display_title = "Merge #17", @event = "push", status = "completed", conclusion = "success", run_started_at = DateTime.UtcNow.AddHours(-1).ToString("O"), created_at = DateTime.UtcNow.AddHours(-1).ToString("O"), updated_at = DateTime.UtcNow.AddMinutes(-50).ToString("O"), actor = new { login = "vqviet03" }, html_url = "https://github.com/vqviet03/pr-quality-api/actions/runs/1", run_attempt = 1, head_branch = "main" } },
        }));

        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

public sealed class CostFactory : ApiFactory
{
    public static readonly FakeCostApis Fake = new();
    protected override Dictionary<string, string?> Overrides => new()
    {
        ["Costs:anthropic:BaseUrl"] = Fake.Url + "/anthropic",
        ["Costs:vercel:BaseUrl"] = Fake.Url + "/vercel",
        ["Costs:neon:BaseUrl"] = Fake.Url + "/neon",
        ["Costs:github:BaseUrl"] = Fake.Url + "/github",
        ["Costs:gcp:BigQueryUrl"] = Fake.Url + "/google",
        ["Costs:gcp:RunUrl"] = Fake.Url + "/google/run",
        ["Costs:gcp:ComputeUrl"] = Fake.Url + "/google",
        ["Costs:gcp:TokenUrl"] = Fake.Url + "/google/token",
    };
}

public sealed class CostTests(CostFactory f) : IClassFixture<CostFactory>
{
    private static async Task<JsonElement> Connect(HttpClient c, object body)
    {
        var res = await c.PostAsJsonAsync("/v1/admin/costs/connections", body);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
    }

    private static async Task<JsonElement> WaitSynced(HttpClient c, string id, int after = 0)
    {
        for (var i = 0; i < 120; i++)
        {
            var runs = await c.GetData($"/v1/admin/costs/connections/{id}/runs");
            var done = runs.EnumerateArray().Where(r => r.GetProperty("status").GetString() != "running").ToList();
            if (done.Count > after) return done[0];
            await Task.Delay(500);
        }
        throw new TimeoutException("sync did not finish");
    }

    private static string ServiceAccountKey()
    {
        using var rsa = RSA.Create(2048);
        return Json.Serialize(new { type = "service_account", client_email = "cost-reader@eesp.iam.gserviceaccount.com", private_key = rsa.ExportPkcs8PrivateKeyPem(), token_uri = "https://oauth2.googleapis.com/token" });
    }

    [Fact]
    public async Task Connected_accounts_sync_costs_usage_resources_and_activity_into_one_view()
    {
        var owner = await f.LoginAsync("minh-tran");

        // A wrong or non-admin key is refused before anything is stored.
        var bad = await owner.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "anthropic", name = "Anthropic", secret = "sk-ant-api03-normal-key" });
        Assert.Equal("connection_failed", await bad.ErrorCode());
        Assert.Equal("connection_failed", await (await owner.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "anthropic", name = "A", secret = "sk-ant-admin01-wrong" })).ErrorCode());
        Assert.Equal("setting_required", await (await owner.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "gcp", name = "G", secret = ServiceAccountKey() })).ErrorCode());

        var anthropic = await Connect(owner, new { provider = "anthropic", name = "Anthropic", secret = "sk-ant-admin01-test", monthlyBudgetUsd = 2.5m, alertPercent = 50 });
        Assert.Equal("Ees edu", anthropic.GetProperty("account").GetProperty("organization").GetString());
        Assert.DoesNotContain("sk-ant-admin01-test", anthropic.GetRawText());
        var vercel = await Connect(owner, new { provider = "vercel", name = "Vercel", secret = "vercel_tok", settings = new { teamId = "team_1" } });
        var neon = await Connect(owner, new { provider = "neon", name = "Neon", secret = "neon_key" });
        var gcp = await Connect(owner, new { provider = "gcp", name = "Google Cloud", secret = ServiceAccountKey(), settings = new { billingTable = "billing-proj.billing.gcp_billing_export_v1_X", resourceProjects = "eesp" } });
        var github = await Connect(owner, new { provider = "github", name = "GitHub", secret = "ghp_test", settings = new { account = "vqviet03" } });

        foreach (var c in new[] { anthropic, vercel, neon, gcp, github })
        {
            var run = await WaitSynced(owner, c.GetProperty("id").GetString()!);
            Assert.True(run.GetProperty("status").GetString() is "succeeded" or "warning", run.GetRawText());
        }

        // Connections list never shows a secret, only where it lives and its last characters.
        var conns = await owner.GetData("/v1/admin/costs/connections");
        Assert.Equal(5, conns.GetArrayLength());
        Assert.DoesNotContain("ghp_test", conns.GetRawText());
        Assert.DoesNotContain("PRIVATE KEY", conns.GetRawText());
        Assert.All(conns.EnumerateArray(), c => Assert.NotEqual(JsonValueKind.Null, c.GetProperty("nextSyncAt").ValueKind));

        // Overview: Anthropic $2.00 (cents in the report), Google 10 USD gross of which 8 USD free-tier credit, Vercel and GitHub free.
        var ov = await owner.GetData("/v1/admin/costs/overview");
        var totals = ov.GetProperty("totals");
        Assert.Equal(4.00m, totals.GetProperty("costUsd").GetDecimal());
        Assert.Equal(9.08m, totals.GetProperty("creditsUsd").GetDecimal());   // Google free tier 8 + Vercel 0.12 + GitHub 0.96
        var series = ov.GetProperty("series").EnumerateArray().ToDictionary(s => s.GetProperty("key").GetString()!, s => s.GetProperty("total").GetDecimal());
        Assert.Equal(2.00m, series["anthropic"]);
        Assert.Equal(2m, series["gcp"]);
        Assert.Equal(ov.GetProperty("buckets").GetArrayLength(), ov.GetProperty("series")[0].GetProperty("values").GetArrayLength());
        var gcpCard = ov.GetProperty("connections").EnumerateArray().First(c => c.GetProperty("provider").GetString() == "gcp");
        Assert.Equal(2m, gcpCard.GetProperty("rangeCostUsd").GetDecimal());
        Assert.Contains(ov.GetProperty("top").GetProperty("services").EnumerateArray(), s => s.GetProperty("key").GetString() == "Compute Engine" && s.GetProperty("creditsUsd").GetDecimal() == 8m);
        // Budget $2.50 at 50%: Anthropic spent $2.00 → one alert (50%), not the 100% one.
        var alerts = ov.GetProperty("alerts").EnumerateArray().ToList();
        Assert.Single(alerts);
        Assert.Equal(50, alerts[0].GetProperty("percent").GetInt32());

        var byService = await owner.GetData("/v1/admin/costs/overview?groupBy=service&granularity=week");
        Assert.Equal("week", byService.GetProperty("granularity").GetString());
        Assert.Contains(byService.GetProperty("series").EnumerateArray(), s => s.GetProperty("key").GetString() == "anthropic:Messages API");

        // Cost lines: filter, page, CSV in USD and the original currency (VND).
        var lines = await owner.GetData("/v1/admin/costs/lines?provider=gcp");
        Assert.Equal(2, lines.GetProperty("total").GetInt32());
        var compute = lines.GetProperty("items").EnumerateArray().First(l => l.GetProperty("service").GetString() == "Compute Engine");
        Assert.Equal("VND", compute.GetProperty("currency").GetString());
        Assert.Equal(0m, compute.GetProperty("costUsd").GetDecimal());
        Assert.Equal(8m, compute.GetProperty("grossUsd").GetDecimal());
        var csv = await owner.GetStringAsync("/v1/admin/costs/lines?format=csv");
        Assert.Contains("Fast Data Transfer", csv);
        Assert.Contains("cost_original", csv.Split('\n')[0]);

        // Usage: tokens per model, Neon compute hours (period counters become daily amounts), Vercel transfer, Actions minutes.
        var usage = await owner.GetData("/v1/admin/costs/usage?metric=output_tokens");
        Assert.Equal(200m, usage.GetProperty("series")[0].GetProperty("total").GetDecimal());
        var metrics = usage.GetProperty("metrics").EnumerateArray().Select(m => m.GetProperty("metric").GetString()).ToList();
        Assert.Contains("fast_data_transfer", metrics);
        Assert.Contains("actions_minutes", metrics);
        Assert.Contains("storage_gb", metrics);
        Assert.DoesNotContain("compute_hours", metrics);   // first Neon sync is the baseline
        var hourly = await owner.GetData("/v1/admin/costs/usage?granularity=hour&metric=input_tokens");
        Assert.Equal(1000m, hourly.GetProperty("series")[0].GetProperty("total").GetDecimal());

        var neonId = neon.GetProperty("id").GetString()!;
        Assert.True((await owner.PostAsJsonAsync($"/v1/admin/costs/connections/{neonId}/sync", new { })).IsSuccessStatusCode);
        await WaitSynced(owner, neonId, after: 1);
        var neonUsage = await owner.GetData("/v1/admin/costs/usage?provider=neon&metric=compute_hours&groupBy=resource");
        Assert.Equal(1m, neonUsage.GetProperty("series")[0].GetProperty("total").GetDecimal());

        // Where each account is used: API keys with creator and last use, projects, computes, VMs, Cloud Run, repositories.
        var res = await owner.GetData("/v1/admin/costs/resources");
        var items = res.GetProperty("items").EnumerateArray().ToList();
        var key = items.First(r => r.GetProperty("kind").GetString() == "api_key");
        Assert.Equal("cqe-prod", key.GetProperty("name").GetString());
        Assert.Equal("owner@ees.test", key.GetProperty("createdBy").GetString());
        Assert.Equal("Prod", key.GetProperty("parent").GetString());
        Assert.NotEqual(JsonValueKind.Null, key.GetProperty("lastUsedAt").ValueKind);
        Assert.Contains(key.GetProperty("usage30d").EnumerateArray(), u => u.GetProperty("metric").GetString() == "output_tokens");
        foreach (var kind in new[] { "workspace", "member", "claude_code_user", "project", "compute", "branch", "vm", "cloud_run", "service", "repo" })
            Assert.Contains(items, r => r.GetProperty("kind").GetString() == kind);
        Assert.Equal(2.00m, items.Single(r => r.GetProperty("kind").GetString() == "workspace" && r.GetProperty("externalId").GetString() == "wrkspc_1").GetProperty("mtdCostUsd").GetDecimal());

        // History: deployments, workflow runs, DB wake-ups, Claude Code days, syncs.
        var act = await owner.GetData("/v1/admin/costs/activity");
        var kinds = act.GetProperty("items").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).ToHashSet();
        foreach (var k in new[] { "deployment", "workflow_run", "db_operation", "claude_code", "sync", "alert" }) Assert.Contains(k, kinds);
        var deploy = act.GetProperty("items").EnumerateArray().First(a => a.GetProperty("kind").GetString() == "deployment");
        Assert.Equal("Merge pull request #9", deploy.GetProperty("title").GetString());
        Assert.Equal(30000, deploy.GetProperty("durationMs").GetInt64());
        var cc = act.GetProperty("items").EnumerateArray().First(a => a.GetProperty("kind").GetString() == "claude_code");
        Assert.Equal("dev@ees.test", cc.GetProperty("actor").GetString());
        Assert.Equal(0.25m, cc.GetProperty("costUsd").GetDecimal());
        var onlyRuns = await owner.GetData("/v1/admin/costs/activity?kind=workflow_run");
        Assert.All(onlyRuns.GetProperty("items").EnumerateArray(), a => Assert.Equal("workflow_run", a.GetProperty("kind").GetString()));

        // Re-syncing replaces the window instead of duplicating lines.
        var anthropicId = anthropic.GetProperty("id").GetString()!;
        Assert.True((await owner.PostAsJsonAsync($"/v1/admin/costs/connections/{anthropicId}/sync", new { })).IsSuccessStatusCode);
        await WaitSynced(owner, anthropicId, after: 1);
        Assert.Equal(2.00m, (await owner.GetData("/v1/admin/costs/overview?provider=anthropic")).GetProperty("totals").GetProperty("costUsd").GetDecimal());

        // Updating budget and interval; deleting removes data and the stored secret.
        var put = await owner.PutAsJsonAsync($"/v1/admin/costs/connections/{github.GetProperty("id").GetString()}", new { syncIntervalHours = 24, monthlyBudgetUsd = 5m });
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
        var store = f.Services.GetRequiredService<ISecretStore>();
        var vercelId = vercel.GetProperty("id").GetString()!;
        Assert.NotNull(store.Get($"cost-vercel-{vercelId.Replace("-", "")[..8]}"));
        Assert.True((await owner.DeleteAsync($"/v1/admin/costs/connections/{vercelId}")).IsSuccessStatusCode);
        Assert.Null(store.Get($"cost-vercel-{vercelId.Replace("-", "")[..8]}"));
        Assert.Equal(0, (await owner.GetData("/v1/admin/costs/lines?provider=vercel")).GetProperty("total").GetInt32());

        var audit = await owner.GetData("/v1/admin/audit?action=costs.");
        Assert.True(audit.GetProperty("total").GetInt32() >= 6);
        Assert.DoesNotContain("sk-ant-admin01-test", audit.GetRawText());
    }

    [Fact]
    public async Task Only_cost_managers_connect_accounts_and_failures_are_reported_on_the_connection()
    {
        var member = await f.LoginAsync("linh-nguyen");
        Assert.Equal("permission_denied", await (await member.GetAsync("/v1/admin/costs/overview")).ErrorCode());
        Assert.Equal("permission_denied", await (await member.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "neon", secret = "x" })).ErrorCode());

        var owner = await f.LoginAsync("minh-tran");
        Assert.Equal("unknown_provider", await (await owner.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "aws", secret = "x" })).ErrorCode());
        // A token the service rejects fails the connection test, so nothing is stored.
        Assert.Equal("connection_failed", await (await owner.PostAsJsonAsync("/v1/admin/costs/connections", new { provider = "github", secret = "ghp_wrong", settings = new { account = "vqviet03" } })).ErrorCode());
        var test = await owner.PostAsync($"/v1/admin/costs/connections/{Guid.NewGuid()}/test", null);
        Assert.Equal("not_found_or_forbidden", await test.ErrorCode());
    }
}
