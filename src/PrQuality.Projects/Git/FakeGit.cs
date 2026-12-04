using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Shared;
using PrQuality.Shared.Data;
using PrQuality.Shared.Text;

namespace PrQuality.Projects.Git;

// Dev/test stand-in for a GitHub-compatible server. Same IGitHost contract as GitHub; enabled with FakeGit:Enabled.

public sealed class FakeUser { public Guid ServerId { get; set; } public string Id { get; set; } = ""; public string Login { get; set; } = ""; public string Name { get; set; } = ""; }
public sealed class FakeRepo { public Guid Id { get; set; } public Guid ServerId { get; set; } public string FullName { get; set; } = ""; public string DefaultBranch { get; set; } = "main"; }
public sealed class FakeCommit { public string Sha { get; set; } = ""; public Guid RepoId { get; set; } public string? ParentSha { get; set; } public string Message { get; set; } = ""; public string FilesJson { get; set; } = "{}"; public string Author { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } }
public sealed class FakeRef { public Guid RepoId { get; set; } public string Branch { get; set; } = ""; public string Sha { get; set; } = ""; public bool Protected { get; set; } public bool AllowForcePush { get; set; } = true; }
public sealed class FakePull { public Guid RepoId { get; set; } public int Number { get; set; } public string Title { get; set; } = ""; public string Body { get; set; } = ""; public string AuthorLogin { get; set; } = ""; public string HeadBranch { get; set; } = ""; public string BaseBranch { get; set; } = ""; public string State { get; set; } = "open"; public bool Draft { get; set; } public string LabelsJson { get; set; } = "[]"; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset UpdatedAt { get; set; } }
public sealed class FakeComment { public long Id { get; set; } public Guid RepoId { get; set; } public int Number { get; set; } public string Body { get; set; } = ""; public string? Path { get; set; } public int? Line { get; set; } public string CommitSha { get; set; } = ""; public string Author { get; set; } = ""; public string Kind { get; set; } = "issue"; public DateTimeOffset CreatedAt { get; set; } public bool Resolved { get; set; } public long? ReplyTo { get; set; } }
public sealed class FakeCheck { public long Id { get; set; } public Guid RepoId { get; set; } public string Sha { get; set; } = ""; public string Name { get; set; } = ""; public string Status { get; set; } = "completed"; public string? Conclusion { get; set; } public string? ConfigHash { get; set; } public string? Summary { get; set; } public DateTimeOffset CompletedAt { get; set; } }
public sealed class FakeGrant { public Guid RepoId { get; set; } public string UserId { get; set; } = ""; public string Permission { get; set; } = "read"; }
public sealed class FakeOAuthCode { public string Code { get; set; } = ""; public Guid ServerId { get; set; } public string UserId { get; set; } = ""; public DateTimeOffset ExpiresAt { get; set; } }

public sealed class FakeGitDbContext(DbContextOptions<FakeGitDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "fakegit";
    public DbSet<FakeUser> Users => Set<FakeUser>();
    public DbSet<FakeRepo> Repos => Set<FakeRepo>();
    public DbSet<FakeCommit> Commits => Set<FakeCommit>();
    public DbSet<FakeRef> Refs => Set<FakeRef>();
    public DbSet<FakePull> Pulls => Set<FakePull>();
    public DbSet<FakeComment> Comments => Set<FakeComment>();
    public DbSet<FakeCheck> Checks => Set<FakeCheck>();
    public DbSet<FakeGrant> Grants => Set<FakeGrant>();
    public DbSet<FakeOAuthCode> Codes => Set<FakeOAuthCode>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<FakeUser>(e => { e.ToTable("users"); e.HasKey(x => new { x.ServerId, x.Id }); });
        b.Entity<FakeRepo>(e => { e.ToTable("repos"); e.HasIndex(x => new { x.ServerId, x.FullName }).IsUnique(); });
        b.Entity<FakeCommit>(e => { e.ToTable("commits"); e.HasKey(x => x.Sha); e.Property(x => x.FilesJson).HasColumnType("jsonb"); });
        b.Entity<FakeRef>(e => { e.ToTable("refs"); e.HasKey(x => new { x.RepoId, x.Branch }); });
        b.Entity<FakePull>(e => { e.ToTable("pulls"); e.HasKey(x => new { x.RepoId, x.Number }); });
        b.Entity<FakeComment>(e => { e.ToTable("comments"); e.Property(x => x.Id).UseIdentityAlwaysColumn(); });
        b.Entity<FakeCheck>(e => { e.ToTable("checks"); e.Property(x => x.Id).UseIdentityAlwaysColumn(); });
        b.Entity<FakeGrant>(e => { e.ToTable("grants"); e.HasKey(x => new { x.RepoId, x.UserId }); });
        b.Entity<FakeOAuthCode>(e => { e.ToTable("oauth_codes"); e.HasKey(x => x.Code); });
        base.OnModelCreating(b);
    }
}

/// <summary>
/// Dev/test OAuth. FakeGit:TokenLifetimeSeconds &gt; 0 issues expiring tokens with single-use refresh tokens, like GitHub with
/// "Expire user access tokens" on.
/// </summary>
public sealed class FakeGitOAuthClient(FakeGitDbContext db, IClock clock, Microsoft.Extensions.Configuration.IConfiguration config) : IGitOAuthClient
{
    public string Kind => "fake";
    public string AuthorizeUrl(GitServer s, string state, string redirectUri) =>
        $"{s.WebUrl.TrimEnd('/')}/login/oauth/authorize?state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirectUri)}";

    public async Task<GitTokenGrant> ExchangeCodeAsync(GitServer s, string code, string redirectUri, CancellationToken ct)
    {
        var c = await db.Codes.FirstOrDefaultAsync(x => x.Code == code && x.ServerId == s.Id && !x.Code.StartsWith("refresh:"), ct);
        if (c is null || c.ExpiresAt < clock.UtcNow) throw AppException.BadRequest("oauth_failed", "Mã đăng nhập không hợp lệ.");
        db.Codes.Remove(c);
        return await GrantAsync(s, c.UserId, ct);
    }

    public async Task<GitTokenGrant?> RefreshAsync(GitServer s, string refreshToken, CancellationToken ct)
    {
        var c = await db.Codes.FirstOrDefaultAsync(x => x.Code == refreshToken && x.ServerId == s.Id, ct);
        if (c is null || c.ExpiresAt < clock.UtcNow) return null;
        db.Codes.Remove(c);   // single use
        return await GrantAsync(s, c.UserId, ct);
    }

    private async Task<GitTokenGrant> GrantAsync(GitServer s, string userId, CancellationToken ct)
    {
        var access = $"fake:{s.Id}:{userId}:{Hashing.NewToken(8)}";
        var lifetime = int.TryParse(config["FakeGit:TokenLifetimeSeconds"], out var l) ? l : 0;
        if (lifetime <= 0) { await db.SaveChangesAsync(ct); return new GitTokenGrant(access, null, null, null); }
        var refresh = new FakeOAuthCode { Code = $"refresh:{Hashing.NewToken(16)}", ServerId = s.Id, UserId = userId, ExpiresAt = clock.UtcNow.AddDays(180) };
        db.Codes.Add(refresh);
        await db.SaveChangesAsync(ct);
        return new GitTokenGrant(access, refresh.Code, clock.UtcNow.AddSeconds(lifetime), refresh.ExpiresAt);
    }

    public async Task<GitUserInfo> GetUserAsync(GitServer s, string token, CancellationToken ct)
    {
        var id = token.Split(':')[2];
        var u = await db.Users.FirstAsync(x => x.ServerId == s.Id && x.Id == id, ct);
        return new GitUserInfo(u.Id, u.Login, u.Name, null, null);
    }
}

public sealed class FakeGitHost(FakeGitDbContext db, GitIdentityTokens identityTokens, IClock clock, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopes, GitTokenResolver tokens) : IGitHost
{
    public string Kind => "fake";

    /// <summary>Like GitHub: a write runs as the token's user, needs that user's permission and carries their login.</summary>
    private async Task<string> Actor(GitServer s, GitRepoRef r, FakeRepo repo, string needed, CancellationToken ct)
    {
        var actor = await tokens.ResolveAsync(s, r, ct);
        if (actor.Source == GitActor.AppToken) return "pr-quality[bot]";
        var userId = actor.Token.Split(':') is { Length: > 2 } parts ? parts[2] : "";
        var login = (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ServerId == s.Id && u.Id == userId, ct))?.Login
            ?? throw new AppException(502, "git_error", "Máy chủ Git trả lỗi 401.");
        var perm = (await db.Grants.AsNoTracking().FirstOrDefaultAsync(g => g.RepoId == repo.Id && g.UserId == userId, ct))?.Permission;
        var ok = needed == "write" ? perm is "write" or "admin" : perm is "read" or "write" or "admin";
        if (!ok) throw new AppException(502, "git_error", "Máy chủ Git trả lỗi 403.", $"{login} lacks {needed} on {repo.FullName}");
        return login;
    }

    private async Task<FakeRepo> Repo(GitServer s, GitRepoRef r, CancellationToken ct) =>
        await db.Repos.FirstOrDefaultAsync(x => x.ServerId == s.Id && x.FullName == r.FullName, ct) ?? throw new AppException(502, "git_error", "Repository không tồn tại trên máy chủ Git.");

    public async Task<Dictionary<string, string>> Snapshot(string sha, CancellationToken ct) =>
        Json.Deserialize((await db.Commits.AsNoTracking().FirstAsync(c => c.Sha == sha, ct)).FilesJson, new Dictionary<string, string>());

    public Task<GitCapabilities> ProbeAsync(GitServer s, CancellationToken ct) =>
        Task.FromResult(s.Name.Contains("Legacy", StringComparison.OrdinalIgnoreCase)
            ? new GitCapabilities(true, true, true, true, false, false, false)
            : new GitCapabilities(true, true, true, true, true, true, true));

    public async Task<string?> GetPermissionAsync(GitServer s, GitIdentity identity, GitRepoRef r, CancellationToken ct)
    {
        if (await identityTokens.GetAsync(s, identity, ct) is null) return null;
        var repo = await db.Repos.AsNoTracking().FirstOrDefaultAsync(x => x.ServerId == s.Id && x.FullName == r.FullName, ct);
        if (repo is null) return null;
        return (await db.Grants.AsNoTracking().FirstOrDefaultAsync(g => g.RepoId == repo.Id && g.UserId == identity.GitUserId, ct))?.Permission;
    }

    public async Task<Dictionary<string, string>?> ListCollaboratorsAsync(GitServer s, GitIdentity viewer, GitRepoRef r, CancellationToken ct)
    {
        if (await identityTokens.GetAsync(s, viewer, ct) is null) return null;
        var repo = await db.Repos.AsNoTracking().FirstOrDefaultAsync(x => x.ServerId == s.Id && x.FullName == r.FullName, ct);
        if (repo is null) return null;
        return await db.Grants.AsNoTracking().Where(g => g.RepoId == repo.Id).ToDictionaryAsync(g => g.UserId, g => g.Permission, ct);
    }

    public async Task<List<GitRepoSummary>> ListUserReposAsync(GitServer s, GitIdentity identity, CancellationToken ct) =>
        (await identityTokens.GetAsync(s, identity, ct)) is null ? throw AppException.Forbidden("git_identity_required", "Cần liên kết lại tài khoản Git.") :
        await db.Grants.AsNoTracking().Where(g => g.UserId == identity.GitUserId)
            .Join(db.Repos.Where(r => r.ServerId == s.Id), g => g.RepoId, r => r.Id, (g, r) => new { r.FullName, r.DefaultBranch, g.Permission })
            .ToListAsync(ct) is var rows
            // Split owner/name in memory: EF cannot translate IndexOf with a char literal.
            ? rows.Select(x => new GitRepoSummary(x.FullName[..x.FullName.IndexOf('/')], x.FullName[(x.FullName.IndexOf('/') + 1)..], x.DefaultBranch, x.Permission)).ToList()
            : [];

    private async Task<GitPullInfo> MapPull(GitServer s, FakeRepo repo, FakePull p, CancellationToken ct)
    {
        var head = (await db.Refs.AsNoTracking().FirstAsync(x => x.RepoId == repo.Id && x.Branch == p.HeadBranch, ct)).Sha;
        var baseSha = (await db.Refs.AsNoTracking().FirstAsync(x => x.RepoId == repo.Id && x.Branch == p.BaseBranch, ct)).Sha;
        var author = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ServerId == s.Id && u.Login == p.AuthorLogin, ct);
        return new GitPullInfo(p.Number, p.Title, p.Body, author?.Id ?? p.AuthorLogin, p.AuthorLogin, author?.Name, p.HeadBranch, p.BaseBranch, head, baseSha,
            p.State, p.Draft, p.CreatedAt, p.UpdatedAt, $"{s.WebUrl.TrimEnd('/')}/{repo.FullName}/pull/{p.Number}", Json.Deserialize(p.LabelsJson, Array.Empty<string>()));
    }

    public async Task<List<GitPullInfo>> ListOpenPullsAsync(GitServer s, GitRepoRef r, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var list = new List<GitPullInfo>();
        foreach (var p in await db.Pulls.AsNoTracking().Where(p => p.RepoId == repo.Id && p.State == "open").ToListAsync(ct)) list.Add(await MapPull(s, repo, p, ct));
        return list;
    }

    public async Task<List<GitPullInfo>> ListAllPullsAsync(GitServer s, GitRepoRef r, int max, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var list = new List<GitPullInfo>();
        foreach (var p in await db.Pulls.AsNoTracking().Where(p => p.RepoId == repo.Id).OrderByDescending(p => p.UpdatedAt).Take(max).ToListAsync(ct)) list.Add(await MapPull(s, repo, p, ct));
        return list;
    }

    public async Task<GitPullInfo?> GetPullAsync(GitServer s, GitRepoRef r, int n, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var p = await db.Pulls.AsNoTracking().FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.Number == n, ct);
        return p is null ? null : await MapPull(s, repo, p, ct);
    }

    public async Task<List<GitChangedFile>> GetPullFilesAsync(GitServer s, GitRepoRef r, int n, CancellationToken ct)
    {
        var info = await GetPullAsync(s, r, n, ct) ?? throw new AppException(502, "git_error", "PR không tồn tại.");
        var before = await Snapshot(info.BaseSha, ct); var after = await Snapshot(info.HeadSha, ct);
        return before.Keys.Union(after.Keys).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k)).OrderBy(k => k).Select(k =>
        {
            var b = before.GetValueOrDefault(k); var a = after.GetValueOrDefault(k);
            var d = LineDiff.Diff(b, a);
            return new GitChangedFile(k, b is null ? "added" : a is null ? "removed" : "modified", d.Count(x => x.Kind == "add"), d.Count(x => x.Kind == "del"), LineDiff.UnifiedPatch([new FileChange(k, b, a)]));
        }).ToList();
    }

    public async Task<string?> GetFileAsync(GitServer s, GitRepoRef r, string sha, string path, CancellationToken ct) =>
        (await db.Commits.AsNoTracking().AnyAsync(c => c.Sha == sha, ct)) ? (await Snapshot(sha, ct)).GetValueOrDefault(path) : null;

    public async Task<List<string>> GetTreeAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct) => (await Snapshot(sha, ct)).Keys.OrderBy(k => k).ToList();

    public async Task<List<GitTreeEntry>> GetTreeEntriesAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct) =>
        (await Snapshot(sha, ct)).OrderBy(k => k.Key)
            .Select(kv => new GitTreeEntry(kv.Key, PrQuality.Shared.Hashing.Sha256Hex(kv.Value)[..40], System.Text.Encoding.UTF8.GetByteCount(kv.Value))).ToList();

    public async Task<string?> GetBranchHeadAsync(GitServer s, GitRepoRef r, string branch, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        return (await db.Refs.AsNoTracking().FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.Branch == branch, ct))?.Sha;
    }

    public async Task<List<GitCheckRun>> GetCheckRunsAsync(GitServer s, GitRepoRef r, string sha, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        return await db.Checks.AsNoTracking().Where(c => c.RepoId == repo.Id && c.Sha == sha)
            .Select(c => new GitCheckRun(c.Name, c.Status, c.Conclusion, $"{s.WebUrl}/{repo.FullName}/checks/{c.Id}", c.ConfigHash, c.CompletedAt, c.Summary, sha)).ToListAsync(ct);
    }

    private static string CommentUrl(GitServer s, FakeRepo repo, FakeComment c) =>
        $"{s.WebUrl.TrimEnd('/')}/{repo.FullName}/pull/{c.Number}#{(c.Path is null ? "issuecomment" : "discussion_r")}{(c.Path is null ? "-" : "")}{c.Id}";

    public async Task<List<GitPostedComment>> FindCommentsByMarkerAsync(GitServer s, GitRepoRef r, int n, string marker, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var list = await db.Comments.AsNoTracking().Where(c => c.RepoId == repo.Id && c.Number == n && c.Body.Contains(marker)).ToListAsync(ct);
        return list.Select(c => new GitPostedComment(c.Id.ToString(), CommentUrl(s, repo, c), c.Path, c.Line, c.Body)).ToList();
    }

    public async Task<GitReviewResult> PostReviewAsync(GitServer s, GitRepoRef r, int n, string sha, string summary, IReadOnlyList<GitInlineComment> inline, string marker, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var author = await Actor(s, r, repo, "read", ct);
        var caps = await ProbeAsync(s, ct);
        var head = await GetPullAsync(s, r, n, ct);
        var files = await Snapshot(sha, ct);
        var valid = caps.InlineComments && head?.HeadSha == sha && inline.All(c => files.TryGetValue(c.Path, out var f) && LineDiff.Lines(f).Length >= c.Line);
        var now = clock.UtcNow;
        var result = new List<FakeComment>();
        if (valid)
        {
            result.Add(new FakeComment { RepoId = repo.Id, Number = n, Body = $"{summary}\n\n<!-- {marker} -->", CommitSha = sha, Author = author, Kind = "review", CreatedAt = now });
            result.AddRange(inline.Select(c => new FakeComment { RepoId = repo.Id, Number = n, Body = $"{c.Body}\n\n<!-- {marker} -->", Path = c.Path, Line = c.Line, CommitSha = sha, Author = author, Kind = "inline", CreatedAt = now }));
        }
        else
        {
            var body = $"{summary}\n\n" + string.Join("\n", inline.Select(c => $"- `{c.Path}:{c.Line}` — {c.Body}")) + $"\n\n<!-- {marker} -->";
            result.Add(new FakeComment { RepoId = repo.Id, Number = n, Body = body, CommitSha = sha, Author = author, Kind = "issue", CreatedAt = now });
        }
        db.Comments.AddRange(result);
        await db.SaveChangesAsync(ct);
        var review = result[0];
        return new GitReviewResult(review.Id.ToString(), CommentUrl(s, repo, review),
            result.Where(c => c.Path is not null).Select(c => new GitPostedComment(c.Id.ToString(), CommentUrl(s, repo, c), c.Path, c.Line, c.Body)).ToList(), !valid && inline.Count > 0);
    }

    public async Task<GitBranchPolicy> GetBranchPolicyAsync(GitServer s, GitRepoRef r, string branch, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var rf = await db.Refs.AsNoTracking().FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.Branch == branch, ct);
        return rf is null ? new GitBranchPolicy(false, false, false, null) : new GitBranchPolicy(true, rf.Protected, rf.AllowForcePush, rf.Sha);
    }

    private async Task<string> NewCommit(FakeRepo repo, string? parent, Dictionary<string, string> files, string message, string author, CancellationToken ct)
    {
        var sha = Hashing.Sha256Hex($"{parent}|{message}|{Json.Serialize(files)}|{clock.UtcNow.Ticks}")[..40];
        db.Commits.Add(new FakeCommit { Sha = sha, RepoId = repo.Id, ParentSha = parent, Message = message, FilesJson = Json.Serialize(files), Author = author, CreatedAt = clock.UtcNow });
        await db.SaveChangesAsync(ct);
        return sha;
    }

    private static Dictionary<string, string> Apply(Dictionary<string, string> files, IEnumerable<FileChange> changes)
    {
        var copy = new Dictionary<string, string>(files);
        foreach (var c in changes) { if (c.After is null) copy.Remove(c.Path); else copy[c.Path] = c.After; }
        return copy;
    }

    public async Task<GitWriteResult> CommitAsync(GitServer s, GitRepoRef r, string branch, string expectedHeadSha, IReadOnlyList<FileChange> changes, string message, bool amend, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var author = await Actor(s, r, repo, "write", ct);
        var rf = await db.Refs.FirstAsync(x => x.RepoId == repo.Id && x.Branch == branch, ct);
        if (rf.Sha != expectedHeadSha) throw new AppException(409, "branch_moved", "Nhánh đã có commit mới trên máy chủ Git.");
        var head = await db.Commits.AsNoTracking().FirstAsync(c => c.Sha == rf.Sha, ct);
        var files = Apply(Json.Deserialize(head.FilesJson, new Dictionary<string, string>()), changes);
        var sha = await NewCommit(repo, amend ? head.ParentSha : head.Sha, files, message, author, ct);
        rf.Sha = sha;
        var pull = await db.Pulls.FirstOrDefaultAsync(p => p.RepoId == repo.Id && p.HeadBranch == branch && p.State == "open", ct);
        if (pull is not null) pull.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        if (pull is not null) EmitWebhook(s.Id, "pull_request", new { action = "synchronize", number = pull.Number, repository = new { full_name = repo.FullName }, sender = new { login = author } });
        return new GitWriteResult(sha, GitLinks.Commit(s, r, sha), pull?.Number);
    }

    public async Task<GitWriteResult?> FindPullByHeadAsync(GitServer s, GitRepoRef r, string headBranch, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var p = await db.Pulls.AsNoTracking().FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.HeadBranch == headBranch, ct);
        if (p is null) return null;
        var sha = (await db.Refs.AsNoTracking().FirstAsync(x => x.RepoId == repo.Id && x.Branch == headBranch, ct)).Sha;
        return new GitWriteResult(sha, $"{s.WebUrl.TrimEnd('/')}/{repo.FullName}/pull/{p.Number}", p.Number);
    }

    public async Task<GitWriteResult> CreateDraftPullAsync(GitServer s, GitRepoRef r, string baseBranch, string baseSha, string newBranch, IReadOnlyList<FileChange> changes, string title, string body, CancellationToken ct, string? commitMessage = null)
    {
        var repo = await Repo(s, r, ct);
        var author = await Actor(s, r, repo, "write", ct);
        var files = Apply(await Snapshot(baseSha, ct), changes);
        var sha = await NewCommit(repo, baseSha, files, commitMessage ?? title, author, ct);
        db.Refs.Add(new FakeRef { RepoId = repo.Id, Branch = newBranch, Sha = sha });
        var number = (await db.Pulls.Where(p => p.RepoId == repo.Id).MaxAsync(p => (int?)p.Number, ct) ?? 0) + 1;
        db.Pulls.Add(new FakePull { RepoId = repo.Id, Number = number, Title = title, Body = body, AuthorLogin = author, HeadBranch = newBranch, BaseBranch = baseBranch, Draft = true, CreatedAt = clock.UtcNow, UpdatedAt = clock.UtcNow });
        await db.SaveChangesAsync(ct);
        EmitWebhook(s.Id, "pull_request", new { action = "opened", number, repository = new { full_name = repo.FullName }, sender = new { login = author } });
        return new GitWriteResult(sha, $"{s.WebUrl.TrimEnd('/')}/{repo.FullName}/pull/{number}", number);
    }

    public Task<bool> EnsureWebhookAsync(GitServer s, GitRepoRef r, string callbackUrl, string secret, CancellationToken ct) => Task.FromResult(true);
    public Task<string> SyncWebhookAsync(GitServer s, GitRepoRef r, string callbackUrl, string secret, CancellationToken ct) => Task.FromResult("updated");
    public Task EnsureWebhookEventsAsync(GitServer s, GitRepoRef r, string callbackUrl, CancellationToken ct) => Task.CompletedTask;

    public async Task ReplyToCommentAsync(GitServer s, GitRepoRef r, int n, string commentId, string body, CancellationToken ct)
    {
        var repo = await Repo(s, r, ct);
        var parent = await db.Comments.FirstAsync(c => c.RepoId == repo.Id && c.Number == n && c.Id == long.Parse(commentId), ct);
        db.Comments.Add(new FakeComment { RepoId = repo.Id, Number = n, Body = body, Path = parent.Path, Line = parent.Line, CommitSha = parent.CommitSha,
            Author = await Actor(s, r, repo, "read", ct), Kind = "reply", ReplyTo = parent.Id, CreatedAt = clock.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> SetThreadResolvedAsync(GitServer s, GitRepoRef r, int n, string commentId, bool resolved, CancellationToken ct)
    {
        if (!(await ProbeAsync(s, ct)).InlineComments || !long.TryParse(commentId, out var id)) return false;
        var repo = await Repo(s, r, ct);
        var c = await db.Comments.FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.Number == n && x.Id == id && x.Kind == "inline", ct);
        if (c is null) return false;
        c.Resolved = resolved;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public Task<bool> HasCommitMessageAsync(string sha, string marker) => db.Commits.AsNoTracking().AnyAsync(c => c.Sha == sha && c.Message.Contains(marker));

    /// <summary>Like GitHub, a write to the server produces a signed webhook delivery (sent asynchronously).</summary>
    private void EmitWebhook(Guid serverId, string evt, object payload) => _ = Task.Run(async () =>
    {
        await Task.Delay(200);
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        await FakeGitEndpoints.Deliver(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<WebhookProcessor>(sp),
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AccessDbContext>(sp), serverId, evt, payload);
    });

    // ---- simulation helpers used by dev endpoints & tests ----
    public async Task<string> PushAsync(Guid serverId, string fullName, string branch, Dictionary<string, string?> changes, string message, string author, CancellationToken ct)
    {
        var repo = await db.Repos.FirstAsync(x => x.ServerId == serverId && x.FullName == fullName, ct);
        var rf = await db.Refs.FirstAsync(x => x.RepoId == repo.Id && x.Branch == branch, ct);
        var files = Apply(await Snapshot(rf.Sha, ct), changes.Select(kv => new FileChange(kv.Key, null, kv.Value)));
        rf.Sha = await NewCommit(repo, rf.Sha, files, message, author, ct);
        foreach (var p in db.Pulls.Where(p => p.RepoId == repo.Id && p.HeadBranch == branch)) p.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        return rf.Sha;
    }

    public static string RenderPullPage(GitServer s, FakeRepo repo, FakePull p, IEnumerable<FakeComment> comments, string headSha)
    {
        var sb = new StringBuilder($"<!doctype html><meta charset=utf-8><title>{WebUtility.HtmlEncode(p.Title)} · #{p.Number}</title><body style='font-family:system-ui;max-width:900px;margin:24px auto'>");
        sb.Append($"<p><b>{WebUtility.HtmlEncode(s.Name)}</b> · {repo.FullName}</p><h1>{WebUtility.HtmlEncode(p.Title)} <small>#{p.Number}</small></h1>");
        sb.Append($"<p>{p.AuthorLogin} muốn merge <code>{p.HeadBranch}</code> → <code>{p.BaseBranch}</code> · head <code>{headSha[..7]}</code></p><pre style='white-space:pre-wrap;background:#f6f8fa;padding:12px'>{WebUtility.HtmlEncode(p.Body)}</pre>");
        foreach (var c in comments.OrderBy(c => c.Id))
        {
            var anchor = c.Path is null ? $"issuecomment-{c.Id}" : $"discussion_r{c.Id}";
            sb.Append($"<div id='{anchor}' style='border:1px solid #d0d7de;border-radius:6px;padding:12px;margin:12px 0'><b>{c.Author}</b> · {c.Kind}{(c.Path is null ? "" : $" · <code>{c.Path}:{c.Line}</code>")}<pre style='white-space:pre-wrap'>{LinkUrls(WebUtility.HtmlEncode(c.Body))}</pre></div>");
        }
        return sb.Append("</body>").ToString();
    }

    private static string LinkUrls(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"https?://[^\s)&]+(&amp;[^\s)]+)*", m => $"<a href='{m.Value}'>{m.Value}</a>");
}

public static class FakeGitHostExtensions
{
    public static async Task<bool> CommitMessageContainsAsync(this FakeGitHost host, string sha, string marker) => await host.HasCommitMessageAsync(sha, marker);
}
