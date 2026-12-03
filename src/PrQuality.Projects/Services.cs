using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using PrQuality.Access;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Projects;

/// <summary>Implemented by Review/AI: reacts to PR changes (stale marking, re-reading requirements, CI wake-up).</summary>
public interface IPrChangeListener
{
    Task OnCommitChangedAsync(PullRequest pr, Repository repo, string oldSha, bool cancelOld, CancellationToken ct);
    Task OnDescriptionChangedAsync(PullRequest pr, Repository repo, CancellationToken ct);
    Task OnChecksUpdatedAsync(Repository repo, string sha, CancellationToken ct);
}

/// <summary>Implemented by Review: a review thread on Git was resolved or reopened by someone.</summary>
public interface IReviewThreadListener
{
    Task OnThreadChangedAsync(Repository repo, int prNumber, IReadOnlyList<string> commentIds, bool resolved, CancellationToken ct);
}

/// <summary>Implemented by Review/AI: queues a review run (idempotent per PR + commit + description version).</summary>
public interface IReviewScheduler
{
    Task<(Guid JobId, bool Created)> ScheduleAsync(PullRequest pr, Repository repo, string trigger, string actor, CancellationToken ct);
}

public static class Glob
{
    public static bool Match(string pattern, string value)
    {
        var rx = "^" + Regex.Escape(pattern).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(value, rx);
    }
}

public sealed record SyncResult(PullRequest Pr, bool Created, bool CommitChanged, bool DescriptionChanged, string? OldSha, bool BaseChanged);

public sealed class PrSyncService(ProjectsDbContext db, IClock clock, IEnumerable<IPrChangeListener> listeners)
{
    public async Task<SyncResult> UpsertAsync(Repository repo, GitPullInfo info, bool cancelOldOnCommit, CancellationToken ct)
    {
        var pr = await db.Pulls.FirstOrDefaultAsync(p => p.RepoId == repo.Id && p.Number == info.Number, ct);
        var descHash = Hashing.Sha256Hex(info.Title + "\n" + info.Body);
        var created = pr is null;
        string? oldSha = pr?.HeadSha;
        var wasMerged = pr?.State == "merged";
        var commitChanged = !created && pr!.HeadSha != info.HeadSha;
        var baseChanged = !created && (pr!.BaseSha != info.BaseSha || pr.BaseBranch != info.BaseBranch);
        var descChanged = !created && pr!.DescHash != descHash;
        pr ??= new PullRequest { Id = Guid.NewGuid(), RepoId = repo.Id, OrgId = repo.OrgId, Number = info.Number, DescVersion = 1 };
        if (created) db.Pulls.Add(pr);
        pr.Title = info.Title; pr.Body = info.Body; pr.AuthorGitId = info.AuthorId; pr.AuthorLogin = info.AuthorLogin; pr.AuthorName = info.AuthorName ?? pr.AuthorName;
        pr.HeadBranch = info.HeadBranch; pr.BaseBranch = info.BaseBranch; pr.HeadSha = info.HeadSha; pr.BaseSha = info.BaseSha;
        pr.State = info.State; pr.Draft = info.Draft; pr.LabelsJson = Json.Serialize(info.Labels); pr.HtmlUrl = info.HtmlUrl;
        pr.CreatedAt = info.CreatedAt; pr.UpdatedAt = info.UpdatedAt; pr.SyncedAt = clock.UtcNow;
        // A pull request that has just been merged (or is first seen already merged) leaves the tracked list; running it by hand puts it back.
        if (info.State == "merged" && !wasMerged) pr.Tracked = false;
        // Imported already closed (an older pull request): listed for its history, never reviewed unless run by hand.
        if (created && info.State != "open") pr.Tracked = false;
        if (descChanged) pr.DescVersion++;
        pr.DescHash = descHash;
        if (created || commitChanged || descChanged)
            db.Revisions.Add(new PrRevision
            {
                Id = Guid.NewGuid(), PrId = pr.Id, Kind = created ? "opened" : commitChanged ? "commit" : "description",
                HeadSha = pr.HeadSha, DescVersion = pr.DescVersion, DescHash = descHash, Body = pr.Body, CreatedAt = clock.UtcNow,
            });
        await db.SaveChangesAsync(ct);
        foreach (var l in listeners)
        {
            if (commitChanged) await l.OnCommitChangedAsync(pr, repo, oldSha!, cancelOldOnCommit, ct);
            else if (descChanged) await l.OnDescriptionChangedAsync(pr, repo, ct);
        }
        return new SyncResult(pr, created, commitChanged, descChanged, oldSha, baseChanged);
    }
}

public sealed class TriggerEvaluator
{
    public static (bool Match, string? Reason) Evaluate(Trigger t, string evt, PullRequest pr, string[] changedPaths, string? addedLabel)
    {
        if (!t.Enabled) return (false, $"Trigger \"{t.Name}\" đang tắt");
        var events = Json.Deserialize(t.EventsJson, Array.Empty<string>());
        if (!events.Contains(evt)) return (false, $"Sự kiện {evt} không nằm trong trigger \"{t.Name}\"");
        var branches = Json.Deserialize(t.BranchesJson, new[] { "*" });
        if (branches.Length > 0 && !branches.Any(b => Glob.Match(b, pr.BaseBranch))) return (false, $"Nhánh đích {pr.BaseBranch} không khớp {string.Join(", ", branches)}");
        var labels = Json.Deserialize(t.LabelsJson, Array.Empty<string>());
        if (evt == "labeled" && labels.Length > 0 && (addedLabel is null || !labels.Contains(addedLabel))) return (false, $"Nhãn {addedLabel} không thuộc danh sách theo dõi");
        var paths = Json.Deserialize(t.PathsJson, Array.Empty<string>());
        if (paths.Length > 0 && evt != "manual" && !changedPaths.Any(p => paths.Any(g => Glob.Match(g, p))))
            return (false, $"Không có file thay đổi trong đường dẫn theo dõi ({string.Join(", ", paths)})");
        return (true, null);
    }
}

/// <summary>Webhook intake: HMAC verification, delivery de-duplication, PR sync and trigger evaluation.</summary>
public sealed class WebhookProcessor(ProjectsDbContext db, AccessDbContext access, ISecretStore secrets, PrSyncService sync,
    IEnumerable<IGitHost> hosts, IEnumerable<IReviewScheduler> schedulers, IEnumerable<IPrChangeListener> listeners, Code.CodeIndexService codeIndex, IClock clock, ILogger<WebhookProcessor> log, IEnumerable<IReviewThreadListener> threadListeners)
{
    public static bool VerifySignature(string secret, byte[] body, string? header)
    {
        if (string.IsNullOrEmpty(header) || !header.StartsWith("sha256=")) return false;
        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(header));
    }

    public async Task<(int Status, string Outcome)> HandleHttpAsync(Guid serverId, string? deliveryId, string? evt, string? signature, byte[] body, CancellationToken ct)
    {
        var server = await access.GitServers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId, ct);
        if (server is null) return (404, "unknown_server");
        var secret = secrets.Get(server.WebhookSecretRef);
        if (secret is null || !VerifySignature(secret, body, signature)) return (401, "bad_signature");
        if (string.IsNullOrEmpty(deliveryId) || string.IsNullOrEmpty(evt)) return (400, "missing_headers");
        return (202, await ProcessAsync(server, deliveryId, evt, body, ct));
    }

    public async Task<string> ProcessAsync(GitServer server, string deliveryId, string evt, byte[] body, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
        var repoName = root.TryGetProperty("repository", out var r) ? r.GetProperty("full_name").GetString() : null;

        // A claim survives a process crash. A later delivery can reclaim abandoned processing,
        // and an old request cannot overwrite the outcome of the new claim.
        var claim = Guid.NewGuid();
        var now = clock.UtcNow;
        var retry = await db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE projects.webhook_deliveries
SET ""Outcome""='processing', ""Detail""=NULL, ""ClaimId""={claim}, ""ClaimedAt""={now}
WHERE ""GitServerId""={server.Id} AND ""DeliveryId""={deliveryId}
  AND (""Outcome""='error' OR (""Outcome""='processing' AND COALESCE(""ClaimedAt"",""ReceivedAt"") < {now.AddMinutes(-15)}))", ct) != 0;
        if (!retry)
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO projects.webhook_deliveries
(""GitServerId"",""DeliveryId"",""Event"",""Action"",""RepoFullName"",""Outcome"",""ReceivedAt"",""ClaimId"",""ClaimedAt"")
VALUES ({server.Id},{deliveryId},{evt},{action},{repoName},'processing',{now},{claim},{now}) ON CONFLICT DO NOTHING", ct);
            if (inserted == 0) return "duplicate";
        }

        string outcome;
        try { outcome = await RouteAsync(server, deliveryId, evt, action, repoName, root, retry, ct); }
        catch (Exception ex)
        {
            log.LogError(ex, "Webhook {Delivery} failed", deliveryId);
            await SetOutcome(server.Id, deliveryId, claim, "error", ex.Message[..Math.Min(ex.Message.Length, 512)]);
            throw;
        }
        await SetOutcome(server.Id, deliveryId, claim, outcome, null);
        return outcome;
    }

    private Task SetOutcome(Guid serverId, string deliveryId, Guid claim, string outcome, string? detail) =>
        db.Database.ExecuteSqlInterpolatedAsync($@"UPDATE projects.webhook_deliveries SET ""Outcome""={outcome}, ""Detail""={detail}, ""ClaimId""=NULL, ""ClaimedAt""=NULL
WHERE ""GitServerId""={serverId} AND ""DeliveryId""={deliveryId} AND ""ClaimId""={claim}", CancellationToken.None);

    private async Task<string> RouteAsync(GitServer server, string deliveryId, string evt, string? action, string? repoName, JsonElement root, bool retry, CancellationToken ct)
    {
        if (repoName is null) return "ignored";
        var parts = repoName.Split('/');
        var repo = await db.Repos.FirstOrDefaultAsync(x => x.GitServerId == server.Id && x.Owner == parts[0] && x.Name == parts[1], ct);
        if (repo is null || !repo.Enabled) return "repo_not_connected";
        var host = hosts.First(h => h.Kind == server.Kind);
        var gref = new GitRepoRef(repo.Owner, repo.Name);

        if (evt == "check_run" || evt == "check_suite" || evt == "status")
        {
            var sha = root.TryGetProperty("check_run", out var cr) ? cr.GetProperty("head_sha").GetString() : root.TryGetProperty("sha", out var s) ? s.GetString() : null;
            if (sha is not null) foreach (var l in listeners) await l.OnChecksUpdatedAsync(repo, sha, ct);
            return "checks_updated";
        }
        // Someone resolved or reopened a review thread on Git: the findings it belongs to follow.
        if (evt == "pull_request_review_thread")
        {
            var resolvedAction = action switch { "resolved" => true, "unresolved" => false, _ => (bool?)null };
            var prNumber = root.TryGetProperty("pull_request", out var prNode) && prNode.TryGetProperty("number", out var num) ? num.GetInt32() : 0;
            if (resolvedAction is null || prNumber == 0) return "ignored";
            var ids = root.TryGetProperty("thread", out var thread) && thread.TryGetProperty("comments", out var comments) && comments.ValueKind == JsonValueKind.Array
                ? comments.EnumerateArray().Select(c => c.GetProperty("id").ToString()).ToList() : [];
            foreach (var l in threadListeners) await l.OnThreadChangedAsync(repo, prNumber, ids, resolvedAction.Value, ct);
            return resolvedAction.Value ? "thread_resolved" : "thread_reopened";
        }
        // A push to the default branch keeps the code index current (only the changed files are processed).
        if (evt == "push")
        {
            var pushedRef = root.TryGetProperty("ref", out var rf) ? rf.GetString() : null;
            var after = root.TryGetProperty("after", out var af) ? af.GetString() : null;
            if (pushedRef != $"refs/heads/{repo.DefaultBranch}" || string.IsNullOrEmpty(after) || after.All(c => c == '0')) return "ignored";
            await codeIndex.EnsureAsync(repo, after, ct);
            // The repository scan entry follows the default branch, so its solutions are checked against the current commit.
            await db.Pulls.Where(p => p.RepoId == repo.Id && p.Kind == "repo_scan").ExecuteUpdateAsync(u => u.SetProperty(p => p.HeadSha, after).SetProperty(p => p.BaseSha, after), ct);
            return "code_index_queued";
        }
        if (evt != "pull_request") return "ignored";

        var number = root.GetProperty("number").GetInt32();
        var info = await host.GetPullAsync(server, gref, number, ct);
        if (info is null) return "pull_not_found";
        var triggers = await db.Triggers.Where(t => t.RepoId == repo.Id).ToListAsync(ct);
        var cancelOld = triggers.Any(t => t.Enabled && t.CancelOnNewCommit);
        var synced = await sync.UpsertAsync(repo, info, cancelOld, ct);
        var mapped = action switch { "opened" or "reopened" or "ready_for_review" => "opened", "synchronize" => "synchronize", "edited" => "edited", "labeled" => "labeled", _ => null };
        if (mapped is null || info.State != "open") return "synced";
        if (!synced.Pr.Tracked) return "untracked";
        if (mapped == "edited" && !synced.DescriptionChanged && !synced.BaseChanged && !retry) return "synced";
        string? label = root.TryGetProperty("label", out var lb) ? lb.GetProperty("name").GetString() : null;
        var sender = root.TryGetProperty("sender", out var snd) ? snd.GetProperty("login").GetString() ?? "" : "";
        var files = (await host.GetPullFilesAsync(server, gref, number, ct)).Select(f => f.Path).ToArray();
        return await EvaluateAndQueueAsync(repo, synced.Pr, mapped, sender, files, label, deliveryId, ct);
    }

    public async Task<string> EvaluateAndQueueAsync(Repository repo, PullRequest pr, string evt, string actor, string[] files, string? label, string? deliveryId, CancellationToken ct)
    {
        var triggers = await db.Triggers.Where(t => t.RepoId == repo.Id).ToListAsync(ct);
        var reasons = new List<string>();
        Trigger? matched = null;
        // A merged or closed pull request is not reviewed again by itself, whatever changed: only the manual button does.
        if (evt != "manual" && pr.State != "open") { triggers = []; reasons.Add($"PR đã {(pr.State == "merged" ? "merge" : "đóng")}; chỉ review lại khi bấm chạy thủ công"); }
        foreach (var t in triggers)
        {
            var (ok, reason) = TriggerEvaluator.Evaluate(t, evt, pr, files, label);
            if (ok) { matched = t; break; }
            reasons.Add(reason!);
        }
        if (triggers.Count == 0 && reasons.Count == 0) reasons.Add("Repository chưa có trigger nào");
        var run = new TriggerRun { Id = Guid.NewGuid(), RepoId = repo.Id, PrId = pr.Id, PrNumber = pr.Number, Event = evt, Actor = actor, HeadSha = pr.HeadSha, DeliveryId = deliveryId, CreatedAt = clock.UtcNow };
        if (matched is null) { run.Outcome = "skipped"; run.Reason = string.Join("; ", reasons); }
        else
        {
            var scheduler = schedulers.FirstOrDefault() ?? throw new InvalidOperationException("No review scheduler");
            var (jobId, created) = await scheduler.ScheduleAsync(pr, repo, evt, actor, ct);
            run.Outcome = created ? "queued" : "skipped";
            run.Reason = created ? $"Khớp trigger \"{matched.Name}\"" : "Đã có lượt review cho commit và mô tả này";
            run.JobId = jobId;
        }
        db.TriggerRuns.Add(run);
        await db.SaveChangesAsync(ct);
        return run.Outcome;
    }
}

/// <summary>Outcome of pointing one repository's webhook at the app with the current secret.</summary>
public sealed record WebhookSyncResult(Guid RepoId, string Repo, string Outcome, string? Error);

/// <summary>
/// Keeps each repository's Git webhook in step with the app: the callback URL and the current webhook secret (portal value first,
/// then configuration). Used after the secret changes, so nobody has to edit webhooks on Git by hand.
/// </summary>
public sealed class WebhookInstaller(ProjectsDbContext db, AccessDbContext access, IEnumerable<IGitHost> hosts, ISecretStore secrets, IConfiguration config,
    Microsoft.Extensions.Logging.ILogger<WebhookInstaller> log)
{
    public string CallbackUrl(GitServer server) => $"{(config["App:WebhookBaseUrl"] ?? config["App:PublicApiUrl"])?.TrimEnd('/')}/v1/webhooks/{server.Id}";

    public async Task<WebhookSyncResult> SyncAsync(Repository repo, CancellationToken ct)
    {
        var name = $"{repo.Owner}/{repo.Name}";
        var server = await access.GitServers.AsNoTracking().FirstAsync(s => s.Id == repo.GitServerId, ct);
        var secret = secrets.Get(server.WebhookSecretRef);
        if (string.IsNullOrEmpty(secret)) return new(repo.Id, name, "failed", $"Chưa có khóa webhook ({server.WebhookSecretRef}). Đặt khóa trong Quản trị → Khóa bí mật.");
        try
        {
            var outcome = await hosts.First(h => h.Kind == server.Kind).SyncWebhookAsync(server, new GitRepoRef(repo.Owner, repo.Name), CallbackUrl(server), secret, ct);
            await db.Repos.Where(r => r.Id == repo.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.WebhookInstalled, true), ct);
            return new(repo.Id, name, outcome, null);
        }
        catch (AppException ex)
        {
            log.LogWarning("Webhook sync for {Repo} failed: {Error} {Detail}", name, ex.Message, ex.Details);
            var noAdmin = ex.Code == "git_error" && (ex.Details?.ToString() ?? "").Contains("Not Found", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("403") || ex.Message.Contains("404");
            return new(repo.Id, name, "failed", noAdmin
                ? "Tài khoản Git dùng để cập nhật không có quyền admin trên repository (cần quyền admin để sửa webhook). Người có quyền admin đăng nhập bằng Git rồi bấm cài lại."
                : ex.Message);
        }
    }

    /// <summary>Every repository whose server uses the secret <paramref name="secretName"/>.</summary>
    public async Task<List<WebhookSyncResult>> SyncForSecretAsync(string secretName, CancellationToken ct)
    {
        var servers = await access.GitServers.AsNoTracking().Where(s => s.WebhookSecretRef == secretName).Select(s => s.Id).ToListAsync(ct);
        if (servers.Count == 0) return [];
        var repos = await db.Repos.AsNoTracking().Where(r => servers.Contains(r.GitServerId)).ToListAsync(ct);
        var results = new List<WebhookSyncResult>();
        foreach (var r in repos) results.Add(await SyncAsync(r, ct));
        return results;
    }
}
