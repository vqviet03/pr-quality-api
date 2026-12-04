using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrQuality.Access;
using PrQuality.Shared;
using PrQuality.Shared.Text;

namespace PrQuality.Projects.Git;

/// <summary>GitHub.com / GitHub Enterprise Server REST adapter. Calls run with the acting user's own token (see <see cref="GitTokenResolver"/>).</summary>
public sealed class GitHubHost(IHttpClientFactory http, GitIdentityTokens identityTokens, GitTokenResolver tokens) : IGitHost
{
    public string Kind => "github";

    private HttpClient Client => http.CreateClient("git");

    private HttpRequestMessage Req(HttpMethod m, GitServer s, string path, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, $"{s.ApiUrl.TrimEnd('/')}/{path.TrimStart('/')}");
        r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        r.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (token is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private async Task<string> Token(GitServer s, GitRepoRef r, CancellationToken ct) => (await tokens.ResolveAsync(s, r, ct)).Token;

    private async Task<JsonNode?> Send(HttpRequestMessage req, CancellationToken ct, bool allow404 = false)
    {
        using var res = await Client.SendAsync(req, ct);
        if (allow404 && res.StatusCode == HttpStatusCode.NotFound) return null;
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new AppException(502, "git_error", $"Máy chủ Git trả lỗi {(int)res.StatusCode}.", text.Length > 300 ? text[..300] : text);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    public async Task<GitCapabilities> ProbeAsync(GitServer s, CancellationToken ct)
    {
        var meta = await Send(Req(HttpMethod.Get, s, "meta", (await tokens.TryResolveAsync(s, null, ct))?.Token), ct, allow404: true);
        var api = meta is not null;
        // GHES < 3.x may lack inline review comments on outdated diffs or draft PRs; meta exposes installed_version.
        var version = meta?["installed_version"]?.GetValue<string>();
        var major = version is null ? 99 : int.TryParse(version.Split('.')[0], out var v) ? v : 0;
        return new GitCapabilities(Login: api && !string.IsNullOrEmpty(s.OAuthClientId), Api: api, Webhook: api, Review: api,
            InlineComments: api && major >= 3, Checks: api && major >= 3, DraftPullRequests: api && major >= 3);
    }

    public async Task<string?> GetPermissionAsync(GitServer s, GitIdentity identity, GitRepoRef r, CancellationToken ct)
    {
        var token = await identityTokens.GetAsync(s, identity, ct);
        if (token is null) return null;
        var repo = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}", token), ct, allow404: true);
        var p = repo?["permissions"];
        if (p is null) return null;
        bool B(string k) => p[k]?.GetValue<bool>() == true;
        var perm = B("admin") ? "admin" : B("maintain") || B("push") ? "write" : B("pull") ? "read" : null;
        // A public repository is readable by everyone: read access alone does not relate the user to it. Only its owner,
        // collaborators and members of the organization or teams given access count; others do not see the project.
        if (perm == "read" && repo?["private"]?.GetValue<bool>() == false && !await RelatedAsync(s, identity, token, r, ct)) return null;
        return perm;
    }

    public async Task<Dictionary<string, string>?> ListCollaboratorsAsync(GitServer s, GitIdentity viewer, GitRepoRef r, CancellationToken ct)
    {
        var token = await identityTokens.GetAsync(s, viewer, ct);
        if (token is null) return null;
        var result = new Dictionary<string, string>();
        for (var page = 1; page <= 20; page++)
        {
            JsonNode? node;
            try { node = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/collaborators?affiliation=all&per_page=100&page={page}", token), ct, allow404: true); }
            catch (AppException) { return null; } // the viewer may not list collaborators
            if (node is not JsonArray arr) return page == 1 ? null : result;
            foreach (var x in arr)
            {
                var id = x?["id"]?.ToString(); var p = x?["permissions"];
                if (id is null || p is null) continue;
                bool B(string k) => p[k]?.GetValue<bool>() == true;
                var perm = B("admin") ? "admin" : B("maintain") || B("push") ? "write" : B("pull") ? "read" : null;
                if (perm is not null) result[id] = perm;
            }
            if (arr.Count < 100) break;
        }
        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (DateTimeOffset At, HashSet<string> Repos)> Related = new();

    /// <summary>Repositories the user owns, collaborates on, or reaches through an organization or team (cached for 5 minutes).</summary>
    private async Task<bool> RelatedAsync(GitServer s, GitIdentity identity, string token, GitRepoRef r, CancellationToken ct)
    {
        if (!Related.TryGetValue(identity.Id, out var c) || DateTimeOffset.UtcNow - c.At > TimeSpan.FromMinutes(5))
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var page = 1; page <= 10; page++)
            {
                var arr = (await Send(Req(HttpMethod.Get, s, $"user/repos?affiliation=owner,collaborator,organization_member&per_page=100&page={page}", token), ct))?.AsArray();
                if (arr is null || arr.Count == 0) break;
                foreach (var x in arr) if (x?["full_name"]?.GetValue<string>() is { } n) set.Add(n);
                if (arr.Count < 100) break;
            }
            Related[identity.Id] = c = (DateTimeOffset.UtcNow, set);
        }
        return c.Repos.Contains(r.FullName);
    }

    public async Task<List<GitRepoSummary>> ListUserReposAsync(GitServer s, GitIdentity identity, CancellationToken ct)
    {
        var token = await identityTokens.GetAsync(s, identity, ct) ?? throw AppException.Forbidden("git_identity_required", "Cần liên kết lại tài khoản GitHub.");
        var arr = (await Send(Req(HttpMethod.Get, s, "user/repos?per_page=100&sort=updated", token), ct))!.AsArray();
        return arr.Select(x => new GitRepoSummary(x!["owner"]!["login"]!.GetValue<string>(), x["name"]!.GetValue<string>(), x["default_branch"]!.GetValue<string>(),
            x["permissions"]?["admin"]?.GetValue<bool>() == true ? "admin" : x["permissions"]?["push"]?.GetValue<bool>() == true ? "write" : "read")).ToList();
    }

    private static GitPullInfo MapPull(JsonNode p) => new(
        p["number"]!.GetValue<int>(), p["title"]!.GetValue<string>(), p["body"]?.GetValue<string>() ?? "",
        p["user"]!["id"]!.ToJsonString(), p["user"]!["login"]!.GetValue<string>(), null,
        p["head"]!["ref"]!.GetValue<string>(), p["base"]!["ref"]!.GetValue<string>(), p["head"]!["sha"]!.GetValue<string>(), p["base"]!["sha"]!.GetValue<string>(),
        p["merged_at"] is not null ? "merged" : p["state"]!.GetValue<string>(), p["draft"]?.GetValue<bool>() ?? false,
        DateTimeOffset.Parse(p["created_at"]!.GetValue<string>()), DateTimeOffset.Parse(p["updated_at"]!.GetValue<string>()),
        p["html_url"]!.GetValue<string>(), p["labels"]?.AsArray().Select(l => l!["name"]!.GetValue<string>()).ToArray() ?? [], p["changed_files"]?.GetValue<int>());

    public async Task<List<GitPullInfo>> ListOpenPullsAsync(GitServer s, GitRepoRef r, CancellationToken ct) =>
        (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/pulls?state=open&per_page=50", await Token(s, r, ct)), ct))!.AsArray().Select(p => MapPull(p!)).ToList();

    public async Task<List<GitPullInfo>> ListAllPullsAsync(GitServer s, GitRepoRef r, int max, CancellationToken ct)
    {
        var token = await Token(s, r, ct);
        var list = new List<GitPullInfo>();
        for (var page = 1; list.Count < max; page++)
        {
            var arr = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/pulls?state=all&sort=updated&direction=desc&per_page=100&page={page}", token), ct))!.AsArray();
            list.AddRange(arr.Select(p => MapPull(p!)));
            if (arr.Count < 100) break;
        }
        return list.Take(max).ToList();
    }

    public async Task<GitPullInfo?> GetPullAsync(GitServer s, GitRepoRef r, int n, CancellationToken ct)
    {
        var p = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/pulls/{n}", await Token(s, r, ct)), ct, allow404: true);
        return p is null ? null : MapPull(p);
    }

    public async Task<List<GitChangedFile>> GetPullFilesAsync(GitServer s, GitRepoRef r, int n, CancellationToken ct)
    {
        var token = await Token(s, r, ct);
        var files = new List<GitChangedFile>();
        // GitHub returns at most 3,000 files per pull request.
        for (var page = 1; page <= 30; page++)
        {
            var batch = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/pulls/{n}/files?per_page=100&page={page}", token), ct))!.AsArray();
            files.AddRange(batch.Select(f => new GitChangedFile(f!["filename"]!.GetValue<string>(),
                f["status"]!.GetValue<string>(), f["additions"]!.GetValue<int>(), f["deletions"]!.GetValue<int>(),
                f["patch"]?.GetValue<string>(), f["previous_filename"]?.GetValue<string>())));
            if (batch.Count < 100) break;
        }
        return files;
    }

    public async Task<string?> GetFileAsync(GitServer s, GitRepoRef r, string sha, string path, CancellationToken ct)
    {
        var f = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/contents/{Uri.EscapeDataString(path).Replace("%2F", "/")}?ref={sha}", await Token(s, r, ct)), ct, allow404: true);
        var content = f?["content"]?.GetValue<string>();
        return content is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(content.Replace("\n", "")));
    }

    public async Task<List<GitTreeEntry>> GetWorkspaceTreeAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct)
    {
        var tree = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/trees/{sha}?recursive=1", await Token(s, r, ct)), ct);
        if (tree?["truncated"]?.GetValue<bool>() == true)
            throw AppException.Conflict("workspace_tree_incomplete", "GitHub trả về cây tập tin bị cắt. Hãy chọn workspace nhỏ hơn.");
        var entries = tree!["tree"]!.AsArray();
        if (entries.Any(t => t?["mode"]?.GetValue<string>() is "120000" or "160000"))
            throw AppException.Conflict("workspace_git_entries", "Commit chứa symlink hoặc submodule mà workspace runner chưa hỗ trợ.");
        return entries.Where(t => t!["type"]!.GetValue<string>() == "blob")
            .Select(t => new GitTreeEntry(t!["path"]!.GetValue<string>(), t["sha"]!.GetValue<string>(), t["size"]?.GetValue<long>() ?? 0) { Executable = t["mode"]?.GetValue<string>() == "100755" }).ToList();
    }

    public async Task<byte[][]> GetWorkspaceBlobsAsync(GitServer s, GitRepoRef r, IReadOnlyList<GitTreeEntry> entries, CancellationToken ct)
    {
        // Resolving Git credentials uses scoped EF contexts. Share a resolved token across the parallel HTTP downloads.
        var token = await Token(s, r, ct);
        return await Task.WhenAll(entries.Select(async entry =>
        {
            var blob = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/blobs/{entry.Sha}", token), ct);
            if (blob?["encoding"]?.GetValue<string>() != "base64" || blob["content"]?.GetValue<string>() is not { } content)
                throw AppException.Conflict("workspace_blob_unavailable", $"Không tải được tệp {entry.Path} tại commit đã chọn.");
            return Convert.FromBase64String(content);
        }));
    }

    public async Task<List<string>> GetTreeAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct) =>
        (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/trees/{sha}?recursive=1", await Token(s, r, ct)), ct))!["tree"]!.AsArray()
        .Where(t => t!["type"]!.GetValue<string>() == "blob").Select(t => t!["path"]!.GetValue<string>()).ToList();

    public async Task<List<GitTreeEntry>> GetTreeEntriesAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct) =>
        (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/trees/{sha}?recursive=1", await Token(s, r, ct)), ct))!["tree"]!.AsArray()
        .Where(t => t!["type"]!.GetValue<string>() == "blob")
        .Select(t => new GitTreeEntry(t!["path"]!.GetValue<string>(), t["sha"]!.GetValue<string>(), t["size"]?.GetValue<long>() ?? 0)).ToList();

    public async Task<bool> CommitMessageContainsAsync(GitServer s, GitRepoRef r, string sha, string marker)
    {
        var commit = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/commits/{sha}", await Token(s, r, default)), default, allow404: true);
        return commit?["message"]?.GetValue<string>().Split('\n').Any(line => line.TrimEnd('\r') == marker) == true;
    }

    public async Task<string?> GetBranchHeadAsync(GitServer s, GitRepoRef r, string branch, CancellationToken ct) =>
        (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/ref/heads/{branch}", await Token(s, r, ct)), ct, allow404: true))?["object"]?["sha"]?.GetValue<string>();

    public async Task<List<GitCheckRun>> GetCheckRunsAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct) =>
        (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/commits/{sha}/check-runs?per_page=50", await Token(s, r, ct)), ct))!["check_runs"]!.AsArray()
        .Select(c => new GitCheckRun(c!["name"]!.GetValue<string>(), c["status"]!.GetValue<string>(), c["conclusion"]?.GetValue<string>(), c["details_url"]?.GetValue<string>(),
            c["external_id"]?.GetValue<string>(), c["completed_at"] is null ? null : DateTimeOffset.Parse(c["completed_at"]!.GetValue<string>()), c["output"]?["summary"]?.GetValue<string>(), c["head_sha"]?.GetValue<string>())).ToList();

    public async Task<List<GitPostedComment>> FindCommentsByMarkerAsync(GitServer s, GitRepoRef r, int n, string marker, CancellationToken ct)
    {
        var list = new List<GitPostedComment>();
        foreach (var path in new[] { $"repos/{r.FullName}/issues/{n}/comments?per_page=100", $"repos/{r.FullName}/pulls/{n}/comments?per_page=100", $"repos/{r.FullName}/pulls/{n}/reviews?per_page=100" })
        {
            var arr = (await Send(Req(HttpMethod.Get, s, path, await Token(s, r, ct)), ct))!.AsArray();
            list.AddRange(arr.Where(c => c!["body"]?.GetValue<string>()?.Contains(marker) == true)
                .Select(c => new GitPostedComment(c!["id"]!.ToJsonString(), c["html_url"]!.GetValue<string>(), c["path"]?.GetValue<string>(), c["line"]?.GetValue<int?>(), c["body"]?.GetValue<string>())));
        }
        return list;
    }

    public async Task<GitReviewResult> PostReviewAsync(GitServer s, GitRepoRef r, int n, string sha, string summary, IReadOnlyList<GitInlineComment> inline, string marker, CancellationToken ct)
    {
        var body = $"{summary}\n\n<!-- {marker} -->";
        try
        {
            var review = await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/pulls/{n}/reviews", await Token(s, r, ct), new
            {
                commit_id = sha, body, @event = "COMMENT",
                comments = inline.Select(c => new { path = c.Path, line = c.Line, side = "RIGHT", body = $"{c.Body}\n\n<!-- {marker} -->" }),
            }), ct);
            var reviewId = review!["id"]!.ToJsonString();
            var posted = await FindCommentsByMarkerAsync(s, r, n, marker, ct);
            return new GitReviewResult(reviewId, review["html_url"]?.GetValue<string>(), posted.Where(p => p.Path is not null).ToList(), false);
        }
        catch (AppException ex) when (ex.Code == "git_error" && inline.Count > 0)
        {
            // Position no longer valid on the diff (422): fall back to one summary comment with Portal links.
            var fallback = body + "\n\n" + string.Join("\n", inline.Select(c => $"- `{c.Path}:{c.Line}` — {c.Body}"));
            var c = await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/issues/{n}/comments", await Token(s, r, ct), new { body = fallback }), ct);
            return new GitReviewResult(null, c!["html_url"]!.GetValue<string>(), [new(c["id"]!.ToJsonString(), c["html_url"]!.GetValue<string>(), null, null)], true);
        }
    }

    public async Task<GitBranchPolicy> GetBranchPolicyAsync(GitServer s, GitRepoRef r, string branch, CancellationToken ct)
    {
        var b = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/branches/{branch}", await Token(s, r, ct)), ct, allow404: true);
        if (b is null) return new GitBranchPolicy(false, false, false, null);
        var prot = b["protected"]?.GetValue<bool>() == true;
        var allowForce = false;
        if (prot)
        {
            var p = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/branches/{branch}/protection", await Token(s, r, ct)), ct, allow404: true);
            allowForce = p?["allow_force_pushes"]?["enabled"]?.GetValue<bool>() == true;
        }
        else allowForce = true;
        return new GitBranchPolicy(true, prot, allowForce, b["commit"]!["sha"]!.GetValue<string>());
    }

    private async Task<string> CreateCommitObject(GitServer s, GitRepoRef r, string parentSha, IReadOnlyList<FileChange> changes, string message, CancellationToken ct, string? parentOverride = null)
    {
        var parent = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/commits/{parentSha}", await Token(s, r, ct)), ct);
        var baseTree = parent!["tree"]!["sha"]!.GetValue<string>();
        var tree = await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/git/trees", await Token(s, r, ct), new
        {
            base_tree = baseTree,
            tree = changes.Select(c => c.After is null
                ? (object)new { path = c.Path, mode = "100644", type = "blob", sha = (string?)null }
                : new { path = c.Path, mode = "100644", type = "blob", content = c.After }),
        }), ct);
        var commit = await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/git/commits", await Token(s, r, ct), new
        {
            message, tree = tree!["sha"]!.GetValue<string>(), parents = new[] { parentOverride ?? parentSha },
        }), ct);
        return commit!["sha"]!.GetValue<string>();
    }

    public async Task<GitWriteResult> CommitAsync(GitServer s, GitRepoRef r, string branch, string expectedHeadSha, IReadOnlyList<FileChange> changes, string message, bool amend, CancellationToken ct)
    {
        string newSha;
        if (amend)
        {
            var head = await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/git/commits/{expectedHeadSha}", await Token(s, r, ct)), ct);
            var grandParent = head!["parents"]!.AsArray()[0]!["sha"]!.GetValue<string>();
            newSha = await CreateCommitObject(s, r, expectedHeadSha, changes, message, ct, grandParent);
        }
        else newSha = await CreateCommitObject(s, r, expectedHeadSha, changes, message, ct);
        // force=false makes GitHub reject the update when the branch moved (non fast-forward) for normal commits.
        await Send(Req(HttpMethod.Patch, s, $"repos/{r.FullName}/git/refs/heads/{branch}", await Token(s, r, ct), new { sha = newSha, force = amend }), ct);
        return new GitWriteResult(newSha, GitLinks.Commit(s, r, newSha), null);
    }

    public async Task<GitWriteResult?> FindPullByHeadAsync(GitServer s, GitRepoRef r, string headBranch, CancellationToken ct)
    {
        var arr = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/pulls?state=all&head={r.Owner}:{headBranch}", await Token(s, r, ct)), ct))!.AsArray();
        var p = arr.FirstOrDefault();
        return p is null ? null : new GitWriteResult(p["head"]!["sha"]!.GetValue<string>(), p["html_url"]!.GetValue<string>(), p["number"]!.GetValue<int>());
    }

    public async Task<GitWriteResult> CreateDraftPullAsync(GitServer s, GitRepoRef r, string baseBranch, string baseSha, string newBranch, IReadOnlyList<FileChange> changes, string title, string body, CancellationToken ct, string? commitMessage = null)
    {
        var sha = await GetBranchHeadAsync(s, r, newBranch, ct);
        if (sha is null)
        {
            sha = await CreateCommitObject(s, r, baseSha, changes, commitMessage ?? title, ct);
            await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/git/refs", await Token(s, r, ct), new { @ref = $"refs/heads/{newBranch}", sha }), ct);
        }
        else if (commitMessage is null || !await CommitMessageContainsAsync(s, r, sha, commitMessage.Split('\n')[^1]))
            throw AppException.Conflict("target_branch_exists", "Nhánh đích đã tồn tại.");
        var p = await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/pulls", await Token(s, r, ct), new { title, body, head = newBranch, @base = baseBranch, draft = true }), ct);
        return new GitWriteResult(sha, p!["html_url"]!.GetValue<string>(), p["number"]!.GetValue<int>());
    }

    /// <summary>Webhook events the app listens to: pull requests, CI checks, pushes to the default branch, resolved review threads.</summary>
    private static readonly string[] Events = ["pull_request", "check_run", "push", "pull_request_review_thread"];

    public async Task EnsureWebhookEventsAsync(GitServer s, GitRepoRef r, string callbackUrl, CancellationToken ct)
    {
        var hooks = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/hooks", await Token(s, r, ct)), ct))!.AsArray();
        var hook = hooks.FirstOrDefault(h => h!["config"]?["url"]?.GetValue<string>() == callbackUrl);
        if (hook is null) return;
        var have = hook["events"]?.AsArray().Select(e => e!.GetValue<string>()).ToHashSet() ?? [];
        var missing = Events.Where(e => !have.Contains(e)).ToArray();
        if (missing.Length > 0)
            await Send(Req(HttpMethod.Patch, s, $"repos/{r.FullName}/hooks/{hook["id"]!.ToJsonString()}", await Token(s, r, ct), new { add_events = missing }), ct);
    }

    public async Task ReplyToCommentAsync(GitServer s, GitRepoRef r, int n, string commentId, string body, CancellationToken ct) =>
        await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/pulls/{n}/comments/{commentId}/replies", await Token(s, r, ct), new { body }), ct);

    /// <summary>GraphQL endpoint: api.github.com/graphql, or /api/graphql on GitHub Enterprise Server (REST is /api/v3).</summary>
    private static string GraphQl(GitServer s)
    {
        var api = s.ApiUrl.TrimEnd('/');
        return api.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase) ? api[..^"/v3".Length] + "/graphql" : api + "/graphql";
    }

    private async Task<JsonNode?> Graph(GitServer s, GitRepoRef r, string query, object variables, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, GraphQl(s)) { Content = JsonContent.Create(new { query, variables }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Token(s, r, ct));
        var res = await Send(req, ct);
        if (res?["errors"] is JsonArray { Count: > 0 } errors) throw new AppException(502, "git_error", "Máy chủ Git trả lỗi GraphQL.", errors.ToJsonString());
        return res?["data"];
    }

    private const string ThreadsQuery =
        "query($owner:String!,$name:String!,$number:Int!,$after:String){repository(owner:$owner,name:$name){pullRequest(number:$number){" +
        "reviewThreads(first:100,after:$after){pageInfo{hasNextPage endCursor} nodes{id isResolved comments(first:1){nodes{databaseId}}}}}}}";

    /// <summary>Review threads have no REST API: find the thread whose first comment is this one, then resolve or reopen it.</summary>
    public async Task<bool> SetThreadResolvedAsync(GitServer s, GitRepoRef r, int n, string commentId, bool resolved, CancellationToken ct)
    {
        if (!long.TryParse(commentId, out var id)) return false;
        string? after = null;
        for (var page = 0; page < 10; page++)
        {
            var data = await Graph(s, r, ThreadsQuery, new { owner = r.Owner, name = r.Name, number = n, after }, ct);
            var threads = data?["repository"]?["pullRequest"]?["reviewThreads"];
            var thread = threads?["nodes"]?.AsArray().FirstOrDefault(t => t?["comments"]?["nodes"]?.AsArray().FirstOrDefault()?["databaseId"]?.GetValue<long>() == id);
            if (thread is not null)
            {
                if (thread["isResolved"]?.GetValue<bool>() == resolved) return true;
                var mutation = resolved
                    ? "mutation($id:ID!){resolveReviewThread(input:{threadId:$id}){thread{isResolved}}}"
                    : "mutation($id:ID!){unresolveReviewThread(input:{threadId:$id}){thread{isResolved}}}";
                await Graph(s, r, mutation, new { id = thread["id"]!.GetValue<string>() }, ct);
                return true;
            }
            if (threads?["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != true) return false;
            after = threads["pageInfo"]!["endCursor"]!.GetValue<string>();
        }
        return false;
    }

    public async Task<string> SyncWebhookAsync(GitServer s, GitRepoRef r, string callbackUrl, string secret, CancellationToken ct)
    {
        var token = await Token(s, r, ct);
        var hooks = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/hooks?per_page=100", token), ct))!.AsArray();
        var config = new { url = callbackUrl, content_type = "json", secret, insecure_ssl = "0" };
        if (hooks.FirstOrDefault(h => h!["config"]?["url"]?.GetValue<string>() == callbackUrl) is { } hook)
        {
            await Send(Req(HttpMethod.Patch, s, $"repos/{r.FullName}/hooks/{hook["id"]!.GetValue<long>()}", token, new { active = true, events = Events, config }), ct);
            return "updated";
        }
        await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/hooks", token, new { name = "web", active = true, events = Events, config }), ct);
        return "created";
    }

    public async Task<bool> EnsureWebhookAsync(GitServer s, GitRepoRef r, string callbackUrl, string secret, CancellationToken ct)
    {
        var hooks = (await Send(Req(HttpMethod.Get, s, $"repos/{r.FullName}/hooks", await Token(s, r, ct)), ct))!.AsArray();
        if (hooks.Any(h => h!["config"]?["url"]?.GetValue<string>() == callbackUrl)) return true;
        await Send(Req(HttpMethod.Post, s, $"repos/{r.FullName}/hooks", await Token(s, r, ct), new
        {
            name = "web", active = true, events = Events,
            config = new { url = callbackUrl, content_type = "json", secret, insecure_ssl = "0" },
        }), ct);
        return true;
    }
}
