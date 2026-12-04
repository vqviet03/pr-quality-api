using PrQuality.Access;
using PrQuality.Shared.Text;

namespace PrQuality.Projects.Git;

public sealed record GitCapabilities(bool Login, bool Api, bool Webhook, bool Review, bool InlineComments, bool Checks, bool DraftPullRequests)
{
    public Dictionary<string, bool> ToMap() => new()
    {
        ["login"] = Login, ["api"] = Api, ["webhook"] = Webhook, ["review"] = Review,
        ["inlineComments"] = InlineComments, ["checks"] = Checks, ["draftPullRequests"] = DraftPullRequests,
    };
}

public sealed record GitRepoRef(string Owner, string Name)
{
    public string FullName => $"{Owner}/{Name}";
}

public sealed record GitPullInfo(int Number, string Title, string Body, string AuthorId, string AuthorLogin, string? AuthorName,
    string HeadBranch, string BaseBranch, string HeadSha, string BaseSha, string State, bool Draft,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string HtmlUrl, string[] Labels, int? ChangedFiles = null);

public sealed record GitChangedFile(string Path, string Status, int Additions, int Deletions, string? Patch, string? PreviousPath = null);
/// <summary>A file in a commit's tree. <see cref="Sha"/> identifies the content: same sha, same bytes.</summary>
public sealed record GitTreeEntry(string Path, string Sha, long Size)
{
    public bool Executable { get; init; }
}
public sealed record GitCheckRun(string Name, string Status, string? Conclusion, string? DetailsUrl, string? ConfigHash, DateTimeOffset? CompletedAt, string? Summary, string? HeadSha = null);
public sealed record GitInlineComment(string Path, int Line, string Body);
public sealed record GitPostedComment(string Id, string Url, string? Path, int? Line, string? Body = null);
public sealed record GitReviewResult(string? ReviewId, string? ReviewUrl, List<GitPostedComment> Comments, bool InlineFellBackToSummary);
public sealed record GitBranchPolicy(bool Exists, bool Protected, bool AllowForcePush, string? HeadSha);
public sealed record GitWriteResult(string Sha, string Url, int? PullNumber);
public sealed record GitRepoSummary(string Owner, string Name, string DefaultBranch, string Permission);

/// <summary>
/// Git server adapter boundary. Every write takes a marker/idempotency key so callers can
/// reconcile after an interrupted send instead of posting twice.
/// </summary>
public interface IGitHost
{
    string Kind { get; }
    Task<GitCapabilities> ProbeAsync(GitServer server, CancellationToken ct);
    /// <summary>Current permission of the user (by their own token) on the repo: admin|write|read|null.</summary>
    Task<string?> GetPermissionAsync(GitServer server, GitIdentity identity, GitRepoRef repo, CancellationToken ct);
    /// <summary>People with access to the repository (Git user id → admin|write|read), read with the token of <paramref name="viewer"/>;
    /// null when the server does not tell (no token, not allowed to list them).</summary>
    Task<Dictionary<string, string>?> ListCollaboratorsAsync(GitServer server, GitIdentity viewer, GitRepoRef repo, CancellationToken ct);
    Task<List<GitRepoSummary>> ListUserReposAsync(GitServer server, GitIdentity identity, CancellationToken ct);
    Task<List<GitPullInfo>> ListOpenPullsAsync(GitServer server, GitRepoRef repo, CancellationToken ct);
    /// <summary>Every pull request (open, closed and merged), most recently updated first, at most <paramref name="max"/>.</summary>
    Task<List<GitPullInfo>> ListAllPullsAsync(GitServer server, GitRepoRef repo, int max, CancellationToken ct);
    Task<GitPullInfo?> GetPullAsync(GitServer server, GitRepoRef repo, int number, CancellationToken ct);
    Task<List<GitChangedFile>> GetPullFilesAsync(GitServer server, GitRepoRef repo, int number, CancellationToken ct);
    Task<string?> GetFileAsync(GitServer server, GitRepoRef repo, string sha, string path, CancellationToken ct);
    Task<List<string>> GetTreeAsync(GitServer server, GitRepoRef repo, string sha, CancellationToken ct);
    /// <summary>Files of a commit with their content ids, so unchanged files can be skipped without downloading them.</summary>
    Task<List<GitTreeEntry>> GetTreeEntriesAsync(GitServer server, GitRepoRef repo, string sha, CancellationToken ct);
    Task<string?> GetBranchHeadAsync(GitServer server, GitRepoRef repo, string branch, CancellationToken ct);
    Task<List<GitCheckRun>> GetCheckRunsAsync(GitServer server, GitRepoRef repo, string sha, CancellationToken ct);
    Task<List<GitPostedComment>> FindCommentsByMarkerAsync(GitServer server, GitRepoRef repo, int number, string marker, CancellationToken ct);
    Task<GitReviewResult> PostReviewAsync(GitServer server, GitRepoRef repo, int number, string commitSha, string summary, IReadOnlyList<GitInlineComment> inline, string marker, CancellationToken ct);
    Task<GitBranchPolicy> GetBranchPolicyAsync(GitServer server, GitRepoRef repo, string branch, CancellationToken ct);
    Task<GitWriteResult> CommitAsync(GitServer server, GitRepoRef repo, string branch, string expectedHeadSha, IReadOnlyList<FileChange> changes, string message, bool amend, CancellationToken ct);
    Task<GitWriteResult?> FindPullByHeadAsync(GitServer server, GitRepoRef repo, string headBranch, CancellationToken ct);
    Task<GitWriteResult> CreateDraftPullAsync(GitServer server, GitRepoRef repo, string baseBranch, string baseSha, string newBranch, IReadOnlyList<FileChange> changes, string title, string body, CancellationToken ct, string? commitMessage = null);
    Task<bool> EnsureWebhookAsync(GitServer server, GitRepoRef repo, string callbackUrl, string secret, CancellationToken ct);
    /// <summary>Points the repository's webhook at <paramref name="callbackUrl"/> with <paramref name="secret"/>: updates the existing one
    /// (same URL) or creates it. Returns "updated" or "created". Needs admin rights on the repository.</summary>
    Task<string> SyncWebhookAsync(GitServer server, GitRepoRef repo, string callbackUrl, string secret, CancellationToken ct);
    /// <summary>Adds the events this version listens to (review threads) to an existing webhook; no-op when there is none.</summary>
    Task EnsureWebhookEventsAsync(GitServer server, GitRepoRef repo, string callbackUrl, CancellationToken ct);
    /// <summary>Replies in the thread of an inline review comment.</summary>
    Task ReplyToCommentAsync(GitServer server, GitRepoRef repo, int number, string commentId, string body, CancellationToken ct);
    /// <summary>Resolves (or reopens) the review thread of an inline comment. False when the server cannot.</summary>
    Task<bool> SetThreadResolvedAsync(GitServer server, GitRepoRef repo, int number, string commentId, bool resolved, CancellationToken ct);
}

/// <summary>The lines of the new version a pull request diff shows (added and context lines), i.e. where inline comments may go.</summary>
public static class DiffLines
{
    public static HashSet<int> Right(string? patch)
    {
        var lines = new HashSet<int>();
        if (string.IsNullOrEmpty(patch)) return lines;
        var n = 0;
        foreach (var raw in patch.Split('\n'))
        {
            if (raw.StartsWith("@@"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(raw, @"\+(\d+)");
                n = m.Success ? int.Parse(m.Groups[1].Value) : 0;
                continue;
            }
            if (n == 0 || raw.Length == 0 || raw.StartsWith('-') || raw.StartsWith('\\')) continue;
            lines.Add(n++);
        }
        return lines;
    }
}

public static class GitLinks
{
    public static string Base(GitServer s, GitRepoRef r) => s.Kind == "fake" ? $"{s.WebUrl.TrimEnd('/')}/{r.FullName}" : $"{s.WebUrl.TrimEnd('/')}/{r.FullName}";
    public static string Pull(GitServer s, GitRepoRef r, int n) => $"{Base(s, r)}/pull/{n}";
    public static string File(GitServer s, GitRepoRef r, string sha, string path, int? line = null, int? endLine = null) =>
        $"{Base(s, r)}/blob/{sha}/{path}" + (line is null ? "" : $"#L{line}" + (endLine is > 0 && endLine != line ? $"-L{endLine}" : ""));
    public static string Commit(GitServer s, GitRepoRef r, string sha) => $"{Base(s, r)}/commit/{sha}";
    public static string Tree(GitServer s, GitRepoRef r, string branch) => $"{Base(s, r)}/tree/{branch}";
}
