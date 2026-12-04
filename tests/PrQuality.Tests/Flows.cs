using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;

namespace PrQuality.Tests;

public static class Flows
{
    public const string Repo = DemoSeed.RepoName;

    /// <summary>The agent checks the solution's current draft; a person approves the passed result (needed before writing to Git).</summary>
    public static async Task<System.Text.Json.JsonElement> CheckAndApprove(HttpClient c, string solutionId, int seconds = 180)
    {
        await (await c.Post($"/v1/solutions/{solutionId}/check")).Data();
        var done = await Http.Eventually(() => c.GetData($"/v1/solutions/{solutionId}/check"), x => x.GetProperty("check").GetProperty("status").GetString() != "Running", seconds);
        if (done.GetProperty("check").GetProperty("status").GetString() != "Passed")
            throw new InvalidOperationException($"Check did not pass: {done.GetProperty("check")}");
        if (done.GetProperty("check").GetProperty("approved").ValueKind == System.Text.Json.JsonValueKind.Null)
            await (await c.Post($"/v1/solutions/{solutionId}/check/approve")).Data();
        return done;
    }
    public static readonly Guid Server = DemoSeed.FakeServerId;

    public static async Task<HttpResponseMessage> SendWebhook(HttpClient c, string evt, object payload, string? deliveryId = null, string secret = "dev-only-webhook-secret")
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var req = new HttpRequestMessage(HttpMethod.Post, $"/v1/webhooks/{Server}") { Content = new ByteArrayContent(body) };
        req.Headers.Add("X-GitHub-Event", evt);
        req.Headers.Add("X-GitHub-Delivery", deliveryId ?? Guid.NewGuid().ToString());
        req.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        return await c.SendAsync(req);
    }

    public static object PrEvent(string action) => new { action, number = 128, repository = new { full_name = Repo }, sender = new { login = "linh-nguyen" } };

    public static async Task<JsonElement> PullRow(HttpClient c) => (await c.GetData("/v1/pulls")).GetProperty("items")[0];

    /// <summary>Waits until the newest review of PR #128 is Completed (optionally on a given commit).</summary>
    public static async Task<JsonElement> WaitReview(HttpClient c, string? sha = null, int seconds = 120) =>
        await Http.Eventually(() => PullRow(c), r => r.GetProperty("review").ValueKind == JsonValueKind.Object
            && r.GetProperty("review").GetProperty("status").GetString() == "Completed"
            && (sha is null || r.GetProperty("review").GetProperty("headSha").GetString() == sha), seconds);

    public static async Task<(HttpClient Owner, string PrId)> Reviewed(ApiFactory f)
    {
        var owner = await f.LoginAsync("minh-tran");
        var rows = (await owner.GetData("/v1/pulls")).GetProperty("items");
        if (rows.GetArrayLength() == 0 || rows[0].GetProperty("review").ValueKind != JsonValueKind.Object)
        {
            Assert.True((await SendWebhook(owner, "pull_request", PrEvent("opened"))).IsSuccessStatusCode);
        }
        var row = await WaitReview(owner);
        return (owner, row.GetProperty("id").GetString()!);
    }

    public static Dictionary<string, string> Statuses(JsonElement requirements) =>
        requirements.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "requirement")
            .ToDictionary(i => i.GetProperty("code").GetString()!, i => i.GetProperty("status").GetString()!);

    /// <summary>
    /// Marks one of the pull request's findings as reproduced on screen (a failed run with a screenshot), the only kind of
    /// finding Runbox opens for. Returns its id.
    /// </summary>
    public static async Task<string> UiFinding(ApiFactory f, string prId) => await UiFinding(f, prId, null, null);

    /// <param name="findingId">The finding to mark (default: the first by code).</param>
    /// <param name="test">The reproducing test (a <see cref="PrQuality.Execution.GeneratedScenario"/> config: route, viewport, steps, readySelector); stored in a run the evidence points to.</param>
    public static async Task<string> UiFinding(ApiFactory f, string prId, string? findingId, object? test)
    {
        using var scope = f.Services.CreateScope();
        var review = scope.ServiceProvider.GetRequiredService<PrQuality.Review.ReviewDbContext>();
        var execution = scope.ServiceProvider.GetRequiredService<PrQuality.Execution.ExecutionDbContext>();
        var pr = Guid.Parse(prId);
        var finding = findingId is null
            ? await review.Findings.Where(x => x.PrId == pr).OrderBy(x => x.Code).FirstAsync()
            : await review.Findings.FirstAsync(x => x.Id == Guid.Parse(findingId));
        var evidence = PrQuality.Shared.Json.Deserialize(finding.EvidenceJson, new List<PrQuality.Review.EvidenceRef>());
        if (test is not null || !evidence.Any(e => e.Type == "run" && e.Status == "failed" && e.ArtifactIds.Count > 0))
        {
            var runId = Guid.NewGuid(); var scenarioId = Guid.NewGuid();
            if (test is not null)
            {
                var scenario = new PrQuality.Execution.GeneratedScenario(scenarioId, finding.Code, "[AI] Tái hiện " + finding.Code, "playwright", null, PrQuality.Shared.Json.Serialize(test), null);
                execution.Runs.Add(new PrQuality.Execution.Run
                {
                    Id = runId, OrgId = (await review.Runs.FirstAsync(r => r.Id == finding.ReviewRunId)).OrgId, RepoId = finding.RepoId, PrId = pr, Kind = "verify",
                    GeneratedJson = PrQuality.Shared.Json.Serialize(new[] { scenario }), HeadSha = finding.CommitSha, VersionLabel = "test", Status = "Failed", TriggeredBy = "test", CreatedAt = DateTimeOffset.UtcNow,
                });
            }
            var shot = new PrQuality.Execution.Artifact
            {
                Id = Guid.NewGuid(), OrgId = (await review.Runs.FirstAsync(r => r.Id == finding.ReviewRunId)).OrgId, RepoId = finding.RepoId, Kind = "screenshot", Name = "repro.png",
                StorageKey = $"test/{Guid.NewGuid()}.png", ContentType = "image/png", CommitSha = finding.CommitSha, VersionLabel = "test", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            };
            execution.Artifacts.Add(shot);
            await execution.SaveChangesAsync();
            evidence.Add(new PrQuality.Review.EvidenceRef("run", runId, scenarioId, "Tái hiện khi chạy app", "failed", [shot.Id], "test"));
            finding.EvidenceJson = PrQuality.Shared.Json.Serialize(evidence);
            await review.SaveChangesAsync();
        }
        return finding.Id.ToString();
    }
}
