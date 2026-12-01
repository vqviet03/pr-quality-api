using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PrQuality.Costs.Sources;

/// <summary>
/// Google Cloud through the Cloud Billing export to BigQuery (the only detailed cost source Google offers): cost and
/// free-tier credits per day, service, SKU, project and region, in the billing currency and in USD. Optionally lists
/// Cloud Run services and VMs. Signs in with a service account key, or without any key through the VM's own service
/// account (grant it BigQuery Data Viewer on the dataset and BigQuery Job User on the project).
/// </summary>
public sealed partial class GcpSource : ICostSource
{
    public string Provider => CostProviders.Gcp;
    public string Secret => "optional";
    public string[] Settings => ["billingTable", "queryProject", "resourceProjects", "regions"];
    public string[] RequiredSettings => ["billingTable"];

    [GeneratedRegex("^[A-Za-z0-9_-]+\\.[A-Za-z0-9_]+\\.[A-Za-z0-9_]+$")]
    private static partial Regex TableName();

    private static string Table(CostSourceContext c)
    {
        var t = c.Setting("billingTable")?.Trim('`') ?? throw new CostSourceException("billing_table_required", "Nhập bảng billing export dạng project.dataset.gcp_billing_export_v1_XXXX.");
        if (!TableName().IsMatch(t)) throw new CostSourceException("billing_table_invalid", "Tên bảng phải có dạng project.dataset.table (chỉ chữ, số, gạch dưới, gạch ngang).");
        return t;
    }

    private static string QueryProject(CostSourceContext c) => c.Setting("queryProject") ?? Table(c).Split('.')[0];

    public async Task<Dictionary<string, string?>> TestAsync(CostSourceContext c)
    {
        var token = await TokenAsync(c);
        var rows = await QueryAsync(c, token,
            $"SELECT ANY_VALUE(billing_account_id) AS account, ANY_VALUE(currency) AS currency, MAX(export_time) AS last_export, COUNT(*) AS n FROM `{Table(c)}` WHERE usage_start_time >= TIMESTAMP_SUB(CURRENT_TIMESTAMP(), INTERVAL 35 DAY)", []);
        var r = rows.FirstOrDefault();
        return new()
        {
            ["billingAccount"] = r?.GetValueOrDefault("account"), ["currency"] = r?.GetValueOrDefault("currency"),
            ["lastExport"] = r?.GetValueOrDefault("last_export"), ["auth"] = c.Secret is null ? "vm-service-account" : "service-account-key",
        };
    }

    public async Task SyncAsync(CostSourceContext c, SyncBatch b)
    {
        var token = await TokenAsync(c);
        b.Account["auth"] = c.Secret is null ? "vm-service-account" : "service-account-key";
        var sql = $@"SELECT DATE(usage_start_time) AS day, service.description AS service, sku.description AS sku,
  project.id AS project_id, ANY_VALUE(project.name) AS project_name, location.region AS region,
  SUM(cost) AS cost, SUM(IFNULL((SELECT SUM(x.amount) FROM UNNEST(credits) x), 0)) AS credits,
  SUM(usage.amount_in_pricing_units) AS qty, ANY_VALUE(usage.pricing_unit) AS unit,
  ANY_VALUE(currency) AS currency, ANY_VALUE(currency_conversion_rate) AS rate, ANY_VALUE(billing_account_id) AS account
FROM `{Table(c)}`
WHERE usage_start_time >= TIMESTAMP(@from) AND usage_start_time < TIMESTAMP(@to)
GROUP BY day, service, sku, project_id, region";
        var rows = await QueryAsync(c, token, sql, [("from", c.From.ToString("yyyy-MM-dd")), ("to", c.To.AddDays(1).ToString("yyyy-MM-dd"))]);
        var projects = new Dictionary<string, (string Name, DateOnly Last)>();
        foreach (var r in rows)
        {
            var day = DateOnly.Parse(r["day"]!);
            var rate = Num(r.GetValueOrDefault("rate")) is var x && x > 0 ? x : 1m;
            var currency = r.GetValueOrDefault("currency") ?? "USD";
            var cost = Num(r.GetValueOrDefault("cost"));
            var credits = -Num(r.GetValueOrDefault("credits"));   // credits are negative in the export
            var projectId = r.GetValueOrDefault("project_id");
            var projectName = r.GetValueOrDefault("project_name") ?? projectId;
            b.Cost(r.GetValueOrDefault("service") ?? "Google Cloud", r.GetValueOrDefault("sku") ?? "", day,
                Math.Round((cost - credits) / rate, 6), Math.Round(cost / rate, 6), Math.Round(credits / rate, 6),
                projectId is null ? null : "project", projectId, projectName, region: r.GetValueOrDefault("region"),
                quantity: Num(r.GetValueOrDefault("qty")), unit: r.GetValueOrDefault("unit"), currency: currency, costOriginal: cost - credits,
                dims: new { billingAccount = r.GetValueOrDefault("account"), rate });
            if (Num(r.GetValueOrDefault("qty")) is var q && q != 0 && r.GetValueOrDefault("unit") is { } unit)
                b.Use(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "day", "gcp_usage", unit, q, r.GetValueOrDefault("service"),
                    projectId is null ? null : "project", projectId, projectName, null, new { sku = r.GetValueOrDefault("sku") });
            if (projectId is not null && (!projects.TryGetValue(projectId, out var p) || day > p.Last)) projects[projectId] = (projectName ?? projectId, day);
            b.Account["billingAccount"] = r.GetValueOrDefault("account");
            b.Account["currency"] = currency;
        }
        foreach (var (id, (name, last)) in projects)
        {
            var res = b.Resource("project", id, name);
            res.LastUsedAt = new DateTimeOffset(last.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            res.Url = $"https://console.cloud.google.com/billing?project={id}";
        }
        foreach (var svc in b.Costs.GroupBy(l => l.Service))
        {
            var res = b.Resource("service", svc.Key, svc.Key);
            res.LastUsedAt = new DateTimeOffset(svc.Max(l => l.Day).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }
        b.CostRange = (c.From, c.To);
        b.UsageRanges["day"] = (new DateTimeOffset(c.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new DateTimeOffset(c.To.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

        var resourceProjects = (c.Setting("resourceProjects") ?? QueryProject(c)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var regions = (c.Setting("regions") ?? "us-west1").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var project in resourceProjects)
        {
            await b.OptionalAsync($"Cloud Run ({project})", async () =>
            {
                foreach (var region in regions)
                {
                    var res = await Http.GetAsync(c.Http, $"{c.Url("gcp", "RunUrl", "https://run.googleapis.com")}/v2/projects/{Http.Q(project)}/locations/{Http.Q(region)}/services", Bearer(token), c.Ct, "Cloud Run");
                    foreach (var s in J.Arr(res["services"]))
                    {
                        var full = J.S(s["name"]) ?? "";
                        var r = b.Resource("cloud_run", full, full.Split('/').Last());
                        r.Parent = project; r.Url = J.S(s["uri"]);
                        r.CreatedAt = J.T(s["createTime"]); r.LastUsedAt = J.T(s["updateTime"]);
                        r.CreatedBy = J.S(s["creator"]); r.Status = J.S(s["terminalCondition"]?["state"]);
                        r.DetailsJson = Shared.Json.Serialize(new
                        {
                            region, lastModifier = J.S(s["lastModifier"]), minInstances = J.L(s["template"]?["scaling"]?["minInstanceCount"]),
                            maxInstances = J.L(s["template"]?["scaling"]?["maxInstanceCount"]), serviceAccount = J.S(s["template"]?["serviceAccount"]),
                            ingress = J.S(s["ingress"]), latestRevision = J.S(s["latestReadyRevision"])?.Split('/').Last(),
                        });
                    }
                }
            });
            await b.OptionalAsync($"Compute Engine ({project})", async () =>
            {
                var res = await Http.GetAsync(c.Http, $"{c.Url("gcp", "ComputeUrl", "https://compute.googleapis.com")}/compute/v1/projects/{Http.Q(project)}/aggregated/instances", Bearer(token), c.Ct, "Compute Engine");
                foreach (var (_, zone) in res["items"] as JsonObject ?? [])
                    foreach (var vm in J.Arr(zone?["instances"]))
                    {
                        var r = b.Resource("vm", J.S(vm["id"]) ?? "", J.S(vm["name"]) ?? "");
                        r.Parent = project; r.Status = J.S(vm["status"]); r.CreatedAt = J.T(vm["creationTimestamp"]);
                        r.LastUsedAt = J.T(vm["lastStartTimestamp"]);
                        r.DetailsJson = Shared.Json.Serialize(new
                        {
                            zone = J.S(vm["zone"])?.Split('/').Last(), machineType = J.S(vm["machineType"])?.Split('/').Last(),
                            ip = J.S(vm["networkInterfaces"]?[0]?["accessConfigs"]?[0]?["natIP"]), networkTier = J.S(vm["networkInterfaces"]?[0]?["accessConfigs"]?[0]?["networkTier"]),
                            disks = J.Arr(vm["disks"]).Select(d => new { size = J.S(d["diskSizeGb"]), type = J.S(d["type"])?.Split('/').Last() }),
                        });
                    }
            });
        }
    }

    private static decimal Num(string? s) => decimal.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    private static Action<HttpRequestHeaders> Bearer(string token) => h => h.Authorization = new AuthenticationHeaderValue("Bearer", token);

    /// <summary>Runs a standard SQL query and returns rows as column → value (all pages).</summary>
    private static async Task<List<Dictionary<string, string?>>> QueryAsync(CostSourceContext c, string token, string sql, (string Name, string Value)[] ps)
    {
        var bq = c.Url("gcp", "BigQueryUrl", "https://bigquery.googleapis.com") + "/bigquery/v2/projects/" + Http.Q(QueryProject(c));
        var body = new
        {
            query = sql, useLegacySql = false, timeoutMs = 60000, maxResults = 10000, parameterMode = "NAMED",
            queryParameters = ps.Select(p => new { name = p.Name, parameterType = new { type = "STRING" }, parameterValue = new { value = p.Value } }),
        };
        var res = await Http.SendAsync(c.Http, HttpMethod.Post, bq + "/queries", Bearer(token), c.Ct, Bodies.Json(body), "BigQuery");
        var jobId = J.S(res["jobReference"]?["jobId"]);
        var location = J.S(res["jobReference"]?["location"]);
        var rows = new List<Dictionary<string, string?>>();
        for (var i = 0; i < 100; i++)
        {
            if (res["jobComplete"]?.GetValue<bool>() == false)
            {
                await Task.Delay(1000, c.Ct);
            }
            else
            {
                var fields = J.Arr(res["schema"]?["fields"]).Select(f => J.S(f["name"]) ?? "").ToArray();
                foreach (var row in J.Arr(res["rows"]))
                {
                    var cells = J.Arr(row["f"]).ToArray();
                    var d = new Dictionary<string, string?>();
                    for (var k = 0; k < fields.Length && k < cells.Length; k++) d[fields[k]] = J.S(cells[k]["v"]);
                    rows.Add(d);
                }
                if (J.S(res["pageToken"]) is null) break;
            }
            if (jobId is null) break;
            var page = J.S(res["pageToken"]);
            res = await Http.GetAsync(c.Http, $"{bq}/queries/{Http.Q(jobId)}?timeoutMs=30000{(location is null ? "" : $"&location={Http.Q(location)}")}{(page is null ? "" : $"&pageToken={Http.Q(page)}")}", Bearer(token), c.Ct, "BigQuery");
        }
        return rows;
    }

    private const string Scope = "https://www.googleapis.com/auth/cloud-platform.read-only https://www.googleapis.com/auth/bigquery";

    /// <summary>OAuth access token: service account key (JWT bearer grant) or the metadata server of the VM.</summary>
    private static async Task<string> TokenAsync(CostSourceContext c)
    {
        if (string.IsNullOrWhiteSpace(c.Secret))
        {
            var meta = c.Url("gcp", "MetadataUrl", "http://metadata.google.internal") + "/computeMetadata/v1/instance/service-accounts/default/token";
            try
            {
                var res = await Http.GetAsync(c.Http, meta, h => h.Add("Metadata-Flavor", "Google"), c.Ct, "Metadata");
                return J.S(res["access_token"]) ?? throw new CostSourceException("no_token", "Máy chủ metadata không trả token.");
            }
            catch (HttpRequestException)
            {
                throw new CostSourceException("no_credentials", "Ứng dụng không chạy trên Google Cloud nên không dùng được service account của VM. Dán khóa JSON của một service account.");
            }
        }
        JsonNode key;
        try { key = JsonNode.Parse(c.Secret)!; }
        catch { throw new CostSourceException("invalid_key", "Khóa service account phải là nội dung file JSON tải từ IAM → Service accounts → Keys."); }
        var email = J.S(key["client_email"]); var pem = J.S(key["private_key"]);
        if (email is null || pem is null) throw new CostSourceException("invalid_key", "File JSON thiếu client_email hoặc private_key.");
        var tokenUrl = c.Url("gcp", "TokenUrl", J.S(key["token_uri"]) ?? "https://oauth2.googleapis.com/token");
        var now = c.Now.ToUnixTimeSeconds();
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
        var claims = B64(Encoding.UTF8.GetBytes(Shared.Json.Serialize(new { iss = email, scope = Scope, aud = tokenUrl, iat = now, exp = now + 3600 })));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        var sig = B64(rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var tok = await Http.SendAsync(c.Http, HttpMethod.Post, tokenUrl, null, c.Ct,
            Bodies.Form(new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = $"{header}.{claims}.{sig}" }), "Google OAuth");
        return J.S(tok["access_token"]) ?? throw new CostSourceException("no_token", "Google không trả access token.");
    }
}
