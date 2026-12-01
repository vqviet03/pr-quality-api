using System.Net.Http.Headers;

namespace PrQuality.Costs.Sources;

/// <summary>
/// GitHub account or organization (fine-grained token with "Plan: read", plus "Actions: read" on the repositories):
/// billed usage per day, product, SKU and repository (Actions minutes, storage, Copilot...) and the workflow runs of
/// each repository (who triggered them, how long they ran, the result).
/// </summary>
public sealed class GitHubSource : ICostSource
{
    public string Provider => CostProviders.GitHub;
    public string Secret => "required";
    public string[] Settings => ["account", "accountType", "repos"];
    public string[] RequiredSettings => ["account"];

    private static Action<HttpRequestHeaders> Auth(CostSourceContext c) => h =>
    {
        h.Authorization = new AuthenticationHeaderValue("Bearer", c.Secret);
        h.Accept.ParseAdd("application/vnd.github+json");
        h.Add("X-GitHub-Api-Version", "2022-11-28");
        h.UserAgent.ParseAdd("cqe-cost-sync/1.0");
    };

    private static string Base(CostSourceContext c) => c.BaseUrl("github", "https://api.github.com");
    private static bool IsOrg(CostSourceContext c) => string.Equals(c.Setting("accountType"), "org", StringComparison.OrdinalIgnoreCase);
    private static string Account(CostSourceContext c) => c.Setting("account") ?? throw new CostSourceException("account_required", "Nhập tên tài khoản hoặc tổ chức GitHub.");

    public async Task<Dictionary<string, string?>> TestAsync(CostSourceContext c)
    {
        var me = await Http.GetAsync(c.Http, Base(c) + "/user", Auth(c), c.Ct, "GitHub");
        var info = new Dictionary<string, string?> { ["login"] = J.S(me["login"]), ["account"] = Account(c), ["type"] = IsOrg(c) ? "org" : "user" };
        if (IsOrg(c)) info["organization"] = J.S((await Http.GetAsync(c.Http, $"{Base(c)}/orgs/{Http.Q(Account(c))}", Auth(c), c.Ct, "GitHub"))["login"]);
        return info;
    }

    public async Task SyncAsync(CostSourceContext c, SyncBatch b)
    {
        foreach (var (k, v) in await TestAsync(c)) b.Account[k] = v;
        var owner = Account(c);
        var path = IsOrg(c) ? $"/organizations/{Http.Q(owner)}" : $"/users/{Http.Q(owner)}";
        var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in (c.Setting("repos") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            repos.Add(r.Contains('/') ? r : $"{owner}/{r}");

        var lastByRepo = new Dictionary<string, DateOnly>();
        for (var m = new DateOnly(c.From.Year, c.From.Month, 1); m <= c.To; m = m.AddMonths(1))
        {
            var usage = await Http.GetAsync(c.Http, $"{Base(c)}{path}/settings/billing/usage?year={m.Year}&month={m.Month}", Auth(c), c.Ct, "GitHub");
            foreach (var it in J.Arr(usage["usageItems"]))
            {
                var day = J.Day(J.T(it["date"]) ?? c.Now);
                if (day < c.From || day > c.To) continue;
                var repo = J.S(it["repositoryName"]);
                if (repo is { Length: > 0 } && !repo.Contains('/')) repo = $"{owner}/{repo}";
                var product = J.S(it["product"]) ?? "GitHub";
                var unit = J.S(it["unitType"]);
                var qty = J.D(it["quantity"]);
                b.Cost(Title(product), J.S(it["sku"]) ?? product, day, J.D(it["netAmount"]), J.D(it["grossAmount"]), J.D(it["discountAmount"]),
                    repo is null ? null : "repo", repo, repo, quantity: qty, unit: unit, dims: new { pricePerUnit = J.D(it["pricePerUnit"]), organization = J.S(it["organizationName"]) });
                if (qty != 0 && unit is not null)
                    b.Use(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "day", $"{product}_{unit}".ToLowerInvariant(), unit, qty, Title(product), repo is null ? null : "repo", repo, repo, null, new { sku = J.S(it["sku"]) });
                if (repo is { Length: > 0 })
                {
                    repos.Add(repo);
                    if (!lastByRepo.TryGetValue(repo, out var d) || day > d) lastByRepo[repo] = day;
                }
            }
        }
        b.CostRange = (c.From, c.To);
        b.UsageRanges["day"] = (new DateTimeOffset(c.From.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new DateTimeOffset(c.To.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));

        foreach (var repo in repos.Take(20))
        {
            var res = b.Resource("repo", repo, repo);
            res.Url = $"https://github.com/{repo}";
            if (lastByRepo.TryGetValue(repo, out var last)) res.LastUsedAt = new DateTimeOffset(last.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            await b.OptionalAsync($"Workflow {repo}", async () =>
            {
                for (var page = 1; page <= 3; page++)
                {
                    var runs = await Http.GetAsync(c.Http, $"{Base(c)}/repos/{repo}/actions/runs?per_page=100&page={page}&created=%3E%3D{c.From:yyyy-MM-dd}", Auth(c), c.Ct, "GitHub");
                    var list = J.Arr(runs["workflow_runs"]).ToList();
                    foreach (var run in list)
                    {
                        var started = J.T(run["run_started_at"]) ?? J.T(run["created_at"]) ?? c.Now;
                        var updated = J.T(run["updated_at"]);
                        var done = J.S(run["status"]) == "completed";
                        b.Activity($"run:{J.S(run["id"])}:{J.S(run["run_attempt"])}", started, "workflow_run",
                            $"{J.S(run["name"])} · {J.S(run["display_title"])}", repo, J.S(run["triggering_actor"]?["login"]) ?? J.S(run["actor"]?["login"]),
                            done ? J.S(run["conclusion"]) : J.S(run["status"]), done && updated is not null ? (long)(updated.Value - started).TotalMilliseconds : null,
                            null, J.S(run["html_url"]), new { @event = J.S(run["event"]), branch = J.S(run["head_branch"]), attempt = J.L(run["run_attempt"]), sha = J.S(run["head_sha"]) });
                        if (res.LastUsedAt is null || started > res.LastUsedAt) res.LastUsedAt = started;
                    }
                    if (list.Count < 100) break;
                }
            });
        }
    }

    private static string Title(string product) => product.ToLowerInvariant() switch
    {
        "actions" => "Actions",
        "packages" => "Packages",
        "copilot" => "Copilot",
        "git_lfs" or "gitlfs" => "Git LFS",
        "codespaces" => "Codespaces",
        _ => product,
    };
}
