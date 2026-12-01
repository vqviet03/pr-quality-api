using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace PrQuality.Costs.Sources;

/// <summary>
/// Vercel team (access token): billing charges in FOCUS format per day, service and project (usage quantities too, so a
/// Hobby team sees how close it is to the free limits), projects and every deployment with its creator and duration.
/// </summary>
public sealed class VercelSource : ICostSource
{
    public string Provider => CostProviders.Vercel;
    public string Secret => "required";
    public string[] Settings => ["teamId"];
    public string[] RequiredSettings => [];

    private static Action<HttpRequestHeaders> Auth(CostSourceContext c) => h =>
    {
        h.Authorization = new AuthenticationHeaderValue("Bearer", c.Secret);
        h.UserAgent.ParseAdd("cqe-cost-sync/1.0");
    };

    private static string Base(CostSourceContext c) => c.BaseUrl("vercel", "https://api.vercel.com");
    private static string Team(CostSourceContext c, char sep = '&') => c.Setting("teamId") is { } t ? $"{sep}teamId={Http.Q(t)}" : "";

    public async Task<Dictionary<string, string?>> TestAsync(CostSourceContext c)
    {
        var user = await Http.GetAsync(c.Http, Base(c) + "/v2/user", Auth(c), c.Ct, "Vercel");
        var info = new Dictionary<string, string?> { ["user"] = J.S(user["user"]?["username"]) ?? J.S(user["user"]?["email"]) };
        if (c.Setting("teamId") is { } team)
        {
            var t = await Http.GetAsync(c.Http, $"{Base(c)}/v2/teams/{Http.Q(team)}", Auth(c), c.Ct, "Vercel");
            info["team"] = J.S(t["name"]); info["teamSlug"] = J.S(t["slug"]);
        }
        return info;
    }

    public async Task SyncAsync(CostSourceContext c, SyncBatch b)
    {
        foreach (var (k, v) in await TestAsync(c)) b.Account[k] = v;
        var slug = b.Account.GetValueOrDefault("teamSlug") ?? b.Account.GetValueOrDefault("user");

        var projects = new Dictionary<string, string>();
        await b.OptionalAsync("Project", async () =>
        {
            var res = await Http.GetAsync(c.Http, $"{Base(c)}/v10/projects?limit=100{Team(c)}", Auth(c), c.Ct, "Vercel");
            foreach (var p in J.Arr(res["projects"]))
            {
                var id = J.S(p["id"]) ?? "";
                projects[id] = J.S(p["name"]) ?? id;
                var r = b.Resource("project", id, projects[id]);
                r.CreatedAt = J.T(p["createdAt"]);
                r.LastUsedAt = J.T(p["updatedAt"]);
                r.Url = slug is null ? null : $"https://vercel.com/{slug}/{projects[id]}";
                r.DetailsJson = Shared.Json.Serialize(new { framework = J.S(p["framework"]), repo = J.S(p["link"]?["repo"]), repoOwner = J.S(p["link"]?["org"]), gitProvider = J.S(p["link"]?["type"]) });
            }
        });

        // FOCUS charges: one row per day, service and project. Billed cost is what is invoiced; list cost before discounts.
        var to = c.To.AddDays(1);
        var charges = await Http.GetAsync(c.Http, $"{Base(c)}/v1/billing/charges?from={Http.Q(Http.Iso(c.From))}&to={Http.Q(Http.Iso(to))}{Team(c)}", Auth(c), c.Ct, "Vercel");
        foreach (var row in charges is JsonArray a ? J.Arr(a) : J.Arr(charges["data"]))
        {
            var day = J.Day(J.T(row["ChargePeriodStart"]) ?? c.Now);
            var billed = J.D(row["BilledCost"]);
            var list = row["ListCost"] is null ? billed : J.D(row["ListCost"]);
            var service = J.S(row["ServiceName"]) ?? J.S(row["ServiceCategory"]) ?? "Vercel";
            var projectId = J.S(row["Tags"]?["ProjectId"]) ?? J.S(row["ResourceId"]);
            var projectName = J.S(row["Tags"]?["ProjectName"]) ?? J.S(row["ResourceName"]) ?? (projectId is null ? null : projects.GetValueOrDefault(projectId));
            var qty = J.D(row["ConsumedQuantity"]);
            var unit = J.S(row["ConsumedUnit"]) ?? J.S(row["PricingUnit"]);
            b.Cost(service, J.S(row["ChargeDescription"]) ?? service, day, billed, list, Math.Max(0, list - billed), projectId is null ? null : "project", projectId, projectName,
                region: J.S(row["RegionName"]) ?? J.S(row["RegionId"]), quantity: qty, unit: unit, currency: J.S(row["BillingCurrency"]) ?? "USD",
                dims: new { category = J.S(row["ServiceCategory"]), chargeCategory = J.S(row["ChargeCategory"]), pricingUnit = J.S(row["PricingUnit"]) });
            if (qty != 0 && unit is not null)
                b.Use(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "day", Slug(service), unit, qty, service, projectId is null ? null : "project", projectId, projectName);
        }
        b.CostRange = (c.From, c.To);
        b.UsageRanges["day"] = (new DateTimeOffset(c.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

        // Deployments: who deployed what, when, how long the build took and whether it worked.
        await b.OptionalAsync("Deployment", async () =>
        {
            var since = new DateTimeOffset(c.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();
            long? until = null;
            for (var page = 0; page < 10; page++)
            {
                var res = await Http.GetAsync(c.Http, $"{Base(c)}/v6/deployments?limit=100&since={since}{(until is null ? "" : $"&until={until}")}{Team(c)}", Auth(c), c.Ct, "Vercel");
                foreach (var d in J.Arr(res["deployments"]))
                {
                    var created = J.T(d["created"]) ?? J.T(d["createdAt"]) ?? c.Now;
                    var ready = J.T(d["ready"]);
                    var building = J.T(d["buildingAt"]) ?? created;
                    var project = J.S(d["name"]);
                    var commit = J.S(d["meta"]?["githubCommitMessage"])?.Split('\n')[0];
                    b.Activity(J.S(d["uid"]) ?? J.S(d["id"]) ?? "", created, "deployment", commit ?? $"Deploy {project}", project,
                        J.S(d["creator"]?["username"]) ?? J.S(d["creator"]?["email"]), J.S(d["state"]) ?? J.S(d["readyState"]),
                        ready is null ? null : (long)(ready.Value - building).TotalMilliseconds, null,
                        J.S(d["inspectorUrl"]) ?? (J.S(d["url"]) is { } u ? $"https://{u}" : null),
                        new { target = J.S(d["target"]) ?? "preview", branch = J.S(d["meta"]?["githubCommitRef"]), commit = J.S(d["meta"]?["githubCommitSha"]), source = J.S(d["source"]) });
                    var projId = J.S(d["projectId"]);
                    if (projId is not null && projects.ContainsKey(projId))
                    {
                        var r = b.Resource("project", projId, projects[projId]);
                        if (r.LastUsedAt is null || created > r.LastUsedAt) r.LastUsedAt = created;
                    }
                }
                until = J.L(res["pagination"]?["next"]) is var n && n > 0 ? n : null;
                if (until is null) break;
            }
        });
    }

    private static string Slug(string s) => new string(s.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray()).Trim('_');
}
