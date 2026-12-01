using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace PrQuality.Costs.Sources;

/// <summary>
/// Neon account (API key): per project the period counters (compute, active time, written data, transfer, storage),
/// turned into daily amounts between syncs; computes with their last activity (when the database woke up), branches
/// and the operations log (every compute start and suspend). Neon Free has no invoice, so this tracks usage, not money.
/// </summary>
public sealed class NeonSource : ICostSource
{
    public string Provider => CostProviders.Neon;
    public string Secret => "required";
    public string[] Settings => ["orgId"];
    public string[] RequiredSettings => [];

    private static Action<HttpRequestHeaders> Auth(CostSourceContext c) => h =>
    {
        h.Authorization = new AuthenticationHeaderValue("Bearer", c.Secret);
        h.Accept.ParseAdd("application/json");
        h.UserAgent.ParseAdd("cqe-cost-sync/1.0");
    };

    private static string Base(CostSourceContext c) => c.BaseUrl("neon", "https://console.neon.tech/api/v2");

    private static readonly (string Field, string Metric, string Unit, decimal Divisor, bool Gauge)[] Counters =
    [
        ("compute_time_seconds", "compute_hours", "hours", 3600m, false),
        ("active_time_seconds", "active_hours", "hours", 3600m, false),
        ("written_data_bytes", "written_gb", "GB", 1_000_000_000m, false),
        ("data_transfer_bytes", "transfer_gb", "GB", 1_000_000_000m, false),
        ("synthetic_storage_size", "storage_gb", "GB", 1_000_000_000m, true),
    ];

    public async Task<Dictionary<string, string?>> TestAsync(CostSourceContext c)
    {
        var info = new Dictionary<string, string?>();
        try
        {
            var me = await Http.GetAsync(c.Http, Base(c) + "/users/me", Auth(c), c.Ct, "Neon");
            info["user"] = J.S(me["email"]) ?? J.S(me["name"]);
            info["plan"] = J.S(me["plan"]);
        }
        catch (CostSourceException e) when (e.Status is 403 or 404)
        {
            // Organization API keys cannot read /users/me; listing projects proves the key works.
            await Http.GetAsync(c.Http, $"{Base(c)}/projects?limit=1{Org(c)}", Auth(c), c.Ct, "Neon");
        }
        return info;
    }

    private static string Org(CostSourceContext c) => c.Setting("orgId") is { } o ? $"&org_id={Http.Q(o)}" : "";

    public async Task SyncAsync(CostSourceContext c, SyncBatch b)
    {
        foreach (var (k, v) in await TestAsync(c)) b.Account[k] = v;
        var state = c.State.DeepClone().AsObject();
        var today = J.Day(c.Now);
        var bucket = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var list = await Http.GetAsync(c.Http, $"{Base(c)}/projects?limit=100{Org(c)}", Auth(c), c.Ct, "Neon");
        foreach (var p0 in J.Arr(list["projects"]))
        {
            var id = J.S(p0["id"]) ?? "";
            var detail = await Http.GetAsync(c.Http, $"{Base(c)}/projects/{Http.Q(id)}", Auth(c), c.Ct, "Neon");
            var p = detail["project"] ?? p0;
            var name = J.S(p["name"]) ?? id;
            var r = b.Resource("project", id, name);
            r.CreatedAt = J.T(p["created_at"]);
            r.Url = $"https://console.neon.tech/app/projects/{id}";
            r.DetailsJson = Shared.Json.Serialize(new
            {
                region = J.S(p["region_id"]), pgVersion = J.S(p["pg_version"]),
                computeHours = J.D(p["compute_time_seconds"]) / 3600m, activeHours = J.D(p["active_time_seconds"]) / 3600m,
                writtenGb = J.D(p["written_data_bytes"]) / 1e9m, transferGb = J.D(p["data_transfer_bytes"]) / 1e9m, storageGb = J.D(p["synthetic_storage_size"]) / 1e9m,
                periodStart = J.S(p["consumption_period_start"]), periodEnd = J.S(p["consumption_period_end"]),
            });

            // Daily amounts: the difference between this sync's period-to-date counters and the previous sync's.
            var prev = state[id] as JsonObject;
            var prevPeriod = J.S(prev?["period"]);
            var period = J.S(p["consumption_period_start"]) ?? "";
            var snap = new JsonObject { ["period"] = period, ["day"] = today.ToString("yyyy-MM-dd") };
            foreach (var (field, metric, unit, div, gauge) in Counters)
            {
                if (p[field] is null) continue;
                var cur = J.D(p[field]);
                snap[field] = cur;
                decimal value;
                if (gauge) value = cur;
                else if (prev is null) continue;   // first sync: no baseline yet
                else
                {
                    var before = J.D(prev[field]);
                    // A new billing period (or a counter reset) starts from zero.
                    var sameDay = J.S(prev["day"]) == snap["day"]!.GetValue<string>();
                    value = prevPeriod != period || cur < before ? cur : cur - before;
                    if (sameDay) value += J.D(prev[$"today_{field}"]);
                    snap[$"today_{field}"] = value;
                }
                b.Use(bucket, "day", metric, unit, Math.Round(value / div, 6), "Postgres", "project", id, name, null, gauge ? new { gauge = true } : null);
            }
            state[id] = snap;

            await b.OptionalAsync($"Compute {name}", async () =>
            {
                var eps = await Http.GetAsync(c.Http, $"{Base(c)}/projects/{Http.Q(id)}/endpoints", Auth(c), c.Ct, "Neon");
                foreach (var e in J.Arr(eps["endpoints"]))
                {
                    var er = b.Resource("compute", J.S(e["id"]) ?? "", J.S(e["host"]) ?? J.S(e["id"]) ?? "");
                    er.Parent = name;
                    er.Status = J.S(e["current_state"]);
                    er.CreatedAt = J.T(e["created_at"]);
                    er.LastUsedAt = J.T(e["last_active"]);
                    er.DetailsJson = Shared.Json.Serialize(new
                    {
                        type = J.S(e["type"]), branchId = J.S(e["branch_id"]), minCu = J.D(e["autoscaling_limit_min_cu"]), maxCu = J.D(e["autoscaling_limit_max_cu"]),
                        suspendSeconds = J.L(e["suspend_timeout_seconds"]), poolerEnabled = e["pooler_enabled"]?.GetValue<bool>(),
                    });
                    if (r.LastUsedAt is null || er.LastUsedAt > r.LastUsedAt) r.LastUsedAt = er.LastUsedAt;
                }
            });
            await b.OptionalAsync($"Branch {name}", async () =>
            {
                var brs = await Http.GetAsync(c.Http, $"{Base(c)}/projects/{Http.Q(id)}/branches", Auth(c), c.Ct, "Neon");
                foreach (var br in J.Arr(brs["branches"]))
                {
                    var bres = b.Resource("branch", J.S(br["id"]) ?? "", J.S(br["name"]) ?? "");
                    bres.Parent = name;
                    bres.Status = J.S(br["current_state"]);
                    bres.CreatedAt = J.T(br["created_at"]);
                    bres.DetailsJson = Shared.Json.Serialize(new { primary = br["default"]?.GetValue<bool>() ?? br["primary"]?.GetValue<bool>(), logicalSizeGb = J.D(br["logical_size"]) / 1e9m });
                }
            });
            await b.OptionalAsync($"Operation {name}", async () =>
            {
                var ops = await Http.GetAsync(c.Http, $"{Base(c)}/projects/{Http.Q(id)}/operations?limit=100", Auth(c), c.Ct, "Neon");
                var since = new DateTimeOffset(c.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                foreach (var o in J.Arr(ops["operations"]))
                {
                    var at = J.T(o["created_at"]) ?? c.Now;
                    if (at < since) continue;
                    var action = J.S(o["action"]) ?? "operation";
                    b.Activity(J.S(o["id"]) ?? "", at, "db_operation", action, name, null, J.S(o["status"]), J.L(o["total_duration_ms"]) is var ms && ms > 0 ? ms : null,
                        null, $"https://console.neon.tech/app/projects/{id}", new { endpointId = J.S(o["endpoint_id"]), branchId = J.S(o["branch_id"]) });
                }
            });
        }
        b.State = state;
        b.UsageRanges["day"] = (bucket, bucket.AddDays(1));
    }
}
