using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Projects;

public enum RepoAction { Read, Operate, EditCode, Publish, Configure }

public sealed record RepoAccess(Repository Repo, GitServer Server, GitIdentity? Identity, string? GitPermission, HashSet<string> AppPermissions)
{
    public bool CanRead => GitPermission is "read" or "write" or "admin";
    public bool CanWriteGit => GitPermission is "write" or "admin";
    public string State => Identity is null ? "git_unlinked" : !CanRead ? "denied" : CanWriteGit ? "operate" : "read_only";
    public GitRepoRef Ref => new(Repo.Owner, Repo.Name);

    public IEnumerable<string> Actions()
    {
        if (!CanRead) yield break;
        yield return "read";
        if (CanWriteGit && AppPermissions.Contains(Permissions.RunboxOpen)) yield return "runbox";
        if (CanWriteGit && AppPermissions.Contains(Permissions.ReviewTrigger)) yield return "trigger";
        // Editing a solution's code (by hand or with AI). A solution is always limited to its repository, so there is no scope step.
        if (CanWriteGit && AppPermissions.Contains(Permissions.FixScope)) yield return "edit_code";
        if (CanWriteGit && AppPermissions.Contains(Permissions.FixPublish)) yield return "publish";
        if (GitPermission == "admin" && AppPermissions.Contains(Permissions.ProjectSettings)) yield return "configure";
    }
}

/// <summary>
/// Backend permission check per org → Git server → repository → action. The Git permission is read live from
/// the server with the user's own token, so revocation takes effect on the next request (lists and deep links).
/// </summary>
public sealed class RepoAuthorizer(ProjectsDbContext db, AccessDbContext access, AccessPolicy policy, ICurrentUser user, IEnumerable<IGitHost> hosts)
{
    private readonly Dictionary<Guid, RepoAccess> _cache = new();

    public IGitHost HostFor(GitServer s) => hosts.First(h => h.Kind == s.Kind);

    public async Task<RepoAccess?> GetAsync(Guid repoId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(repoId, out var cached)) return cached;
        policy.RequireMember();
        var repo = await db.Repos.AsNoTracking().FirstOrDefaultAsync(r => r.Id == repoId && r.OrgId == user.OrgId, ct);
        if (repo is null) return null;
        var server = await access.GitServers.AsNoTracking().FirstAsync(s => s.Id == repo.GitServerId, ct);
        var identity = await access.Identities.AsNoTracking().FirstOrDefaultAsync(i => i.UserId == user.UserId && i.GitServerId == server.Id, ct);
        string? perm = null;
        if (identity is not null)
        {
            try { perm = await HostFor(server).GetPermissionAsync(server, identity, new GitRepoRef(repo.Owner, repo.Name), ct); }
            catch (AppException) { perm = null; }
        }
        return _cache[repoId] = new RepoAccess(repo, server, identity, perm, await policy.PermissionsAsync(ct));
    }

    /// <summary>Throws the same "not found or forbidden" for missing and denied, and git_identity_required without any repo detail.</summary>
    public async Task<RepoAccess> RequireAsync(Guid repoId, RepoAction action, CancellationToken ct = default)
    {
        var a = await GetAsync(repoId, ct) ?? throw AppException.NotFoundOrForbidden("pull request");
        if (a.Identity is null)
            throw AppException.Forbidden("git_identity_required", "Cần liên kết tài khoản GitHub trên máy chủ của repository này để xem nội dung.");
        if (!a.CanRead) throw AppException.NotFoundOrForbidden("pull request");
        var needed = action switch
        {
            RepoAction.Read => null,
            RepoAction.Operate => "runbox",
            RepoAction.EditCode => "edit_code",
            RepoAction.Publish => "publish",
            RepoAction.Configure => "configure",
            _ => "x",
        };
        if (needed is not null && !a.Actions().Contains(needed))
            throw AppException.Forbidden("action_denied", action switch
            {
                RepoAction.Configure => "Cần quyền admin trên repository và quyền cấu hình dự án.",
                RepoAction.Publish => "Cần quyền ghi Git hiện hành và quyền duyệt ghi Git.",
                RepoAction.EditCode => "Cần quyền ghi Git và quyền sửa code.",
                _ => "Cần quyền ghi Git và quyền mở Runbox.",
            });
        return a;
    }

    /// <summary>Repositories in the org that the current user can read right now.</summary>
    public async Task<List<RepoAccess>> ReadableAsync(CancellationToken ct = default)
    {
        policy.RequireMember();
        var ids = await db.Repos.AsNoTracking().Where(r => r.OrgId == user.OrgId).Select(r => r.Id).ToListAsync(ct);
        var list = new List<RepoAccess>();
        foreach (var id in ids) { var a = await GetAsync(id, ct); if (a is { CanRead: true }) list.Add(a); }
        return list;
    }
}
