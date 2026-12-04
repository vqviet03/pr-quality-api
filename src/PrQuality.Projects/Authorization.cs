using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Projects;

public enum RepoAction { Read, Operate, EditCode, Publish, Configure, Comment, AiChat, AiEdit, Accept, ManageRoles, Trigger, Findings, Check, RunTests, RunboxEnv, AiSkills }

/// <summary>What someone may do in one repository. Repository admins give these through roles; nobody exceeds their Git permission.</summary>
public static class RepoActions
{
    public const string Read = "read", Comment = "comment", AiChat = "ai_chat", Trigger = "trigger", Findings = "findings", RunTests = "run_tests",
        Runbox = "runbox", RunboxEnv = "runbox_env", AiEdit = "ai_edit", EditCode = "edit_code", Check = "check", Accept = "accept", Publish = "publish",
        Configure = "configure", ManageRoles = "manage_roles", AiSkills = "ai_skills";
    public static readonly string[] All = [Read, Comment, AiChat, Trigger, Findings, RunTests, Runbox, RunboxEnv, AiEdit, EditCode, Check, Accept, Publish, AiSkills, Configure, ManageRoles];
    /// <summary>Groups of the actions, for the role editors.</summary>
    public static readonly (string Group, string[] Actions)[] Groups =
    [
        ("view", [Read, Comment, AiChat]), ("review", [Trigger, Findings, RunTests]), ("runbox", [Runbox, RunboxEnv]),
        ("fixes", [AiEdit, EditCode, Check, Accept, Publish]), ("ai", [AiSkills]), ("settings", [Configure, ManageRoles]),
    ];
    /// <summary>Actions other modules add (e.g. project skills for AI agents), with their group.</summary>
    private static readonly List<(string Group, string Action, string Level)> Extra = [];
    public static void Register(string group, string action, string level) { lock (Extra) if (!Extra.Any(x => x.Action == action)) Extra.Add((group, action, level)); }
    public static string[] Every { get { lock (Extra) return [.. All, .. Extra.Select(x => x.Action)]; } }
    public static (string Group, string[] Actions)[] EveryGroup
    {
        get { lock (Extra) return [.. Groups, .. Extra.GroupBy(x => x.Group).Select(g => (g.Key, g.Select(x => x.Action).ToArray()))]; }
    }
    /// <summary>Allowed with Git read access only: following and discussing.</summary>
    public static readonly string[] ReadLevel = [Read, Comment, AiChat];
    /// <summary>Need Git admin on the repository.</summary>
    public static string[] AdminLevel { get { lock (Extra) return [Configure, ManageRoles, RunboxEnv, AiSkills, .. Extra.Where(x => x.Level == "admin").Select(x => x.Action)]; } }

    /// <summary>The most a Git permission allows, whatever role is assigned.</summary>
    public static HashSet<string> Ceiling(string? git) => git switch
    {
        "admin" => [.. Every],
        "write" => [.. Every.Except(AdminLevel)],
        "read" => [.. ReadLevel],
        _ => [],
    };
}

/// <param name="Assigned">Actions from repository roles given to this user (directly or through a group); null when none is given,
/// then the defaults of the user's Git permission apply.</param>
/// <param name="Defaults">Extra actions people with no role get from their Git permission (registered by other modules).</param>
public sealed record RepoAccess(Repository Repo, GitServer Server, GitIdentity? Identity, string? GitPermission, HashSet<string> AppPermissions, HashSet<string>? Assigned = null, Func<string?, IEnumerable<string>>? Defaults = null)
{
    public bool CanRead => GitPermission is "read" or "write" or "admin";
    public bool CanWriteGit => GitPermission is "write" or "admin";
    public string State => Identity is null ? "git_unlinked" : !CanRead ? "denied" : CanWriteGit ? "operate" : "read_only";
    public GitRepoRef Ref => new(Repo.Owner, Repo.Name);
    /// <summary>"roles" when repository roles decide, "git" when the defaults of the Git permission do.</summary>
    public string Source => Assigned is null ? "git" : "roles";

    public IEnumerable<string> Actions()
    {
        if (!CanRead) return [];
        var ceiling = RepoActions.Ceiling(GitPermission);
        HashSet<string> result;
        if (Assigned is not null) result = [.. Assigned.Where(ceiling.Contains), RepoActions.Read];
        else
        {
            // Not assigned: what the Git permission (and the organization's role) allows.
            result = [.. RepoActions.ReadLevel];
            if (CanWriteGit && AppPermissions.Contains(Permissions.RunboxOpen))
                foreach (var x in new[] { RepoActions.Runbox, RepoActions.AiEdit, RepoActions.Accept, RepoActions.Check, RepoActions.RunTests, RepoActions.Findings }) result.Add(x);
            if (CanWriteGit && AppPermissions.Contains(Permissions.ReviewTrigger)) result.Add(RepoActions.Trigger);
            if (CanWriteGit && AppPermissions.Contains(Permissions.FixScope)) result.Add(RepoActions.EditCode);
            if (CanWriteGit && AppPermissions.Contains(Permissions.FixPublish)) result.Add(RepoActions.Publish);
            if (GitPermission == "admin" && AppPermissions.Contains(Permissions.ProjectSettings)) { result.Add(RepoActions.Configure); result.Add(RepoActions.RunboxEnv); result.Add(RepoActions.AiSkills); }
            if (Defaults is not null) foreach (var x in Defaults(GitPermission)) result.Add(x);
        }
        // Git admins of the repository always manage its roles (nobody can lock them out).
        if (GitPermission == "admin") result.Add(RepoActions.ManageRoles);
        return RepoActions.Every.Where(result.Contains);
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
        return _cache[repoId] = new RepoAccess(repo, server, identity, perm, await policy.PermissionsAsync(ct), await AssignedAsync(repo.Id, ct));
    }

    /// <summary>Actions of the repository roles given to the current user, directly or through a group; null when none is given.</summary>
    private async Task<HashSet<string>?> AssignedAsync(Guid repoId, CancellationToken ct)
    {
        var assignments = await db.RoleAssignments.AsNoTracking().Where(x => x.RepoId == repoId).ToListAsync(ct);
        if (assignments.Count == 0) return null;
        var groups = (await db.RepoGroups.AsNoTracking().Where(g => g.RepoId == repoId).ToListAsync(ct))
            .Where(g => Json.Deserialize(g.MembersJson, new List<Guid>()).Contains(user.UserId)).Select(g => g.Id).ToHashSet();
        var roleIds = assignments.Where(x => (x.SubjectKind == "user" && x.SubjectId == user.UserId) || (x.SubjectKind == "group" && groups.Contains(x.SubjectId))).Select(x => x.RoleId).ToList();
        if (roleIds.Count == 0) return null;
        var roles = await db.RepoRoles.AsNoTracking().Where(r => roleIds.Contains(r.Id)).ToListAsync(ct);
        return roles.SelectMany(r => Json.Deserialize(r.ActionsJson, Array.Empty<string>())).ToHashSet();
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
            RepoAction.Operate => RepoActions.Runbox,
            RepoAction.EditCode => RepoActions.EditCode,
            RepoAction.Publish => RepoActions.Publish,
            RepoAction.Configure => RepoActions.Configure,
            RepoAction.Comment => RepoActions.Comment,
            RepoAction.AiChat => RepoActions.AiChat,
            RepoAction.AiEdit => RepoActions.AiEdit,
            RepoAction.Accept => RepoActions.Accept,
            RepoAction.ManageRoles => RepoActions.ManageRoles,
            RepoAction.Trigger => RepoActions.Trigger,
            RepoAction.Findings => RepoActions.Findings,
            RepoAction.Check => RepoActions.Check,
            RepoAction.RunTests => RepoActions.RunTests,
            RepoAction.RunboxEnv => RepoActions.RunboxEnv,
            RepoAction.AiSkills => RepoActions.AiSkills,
            _ => "x",
        };
        if (needed is not null && !a.Actions().Contains(needed))
            throw AppException.Forbidden("action_denied", action switch
            {
                RepoAction.Configure => "Cần quyền admin trên repository và quyền cấu hình dự án.",
                RepoAction.Publish => "Cần quyền ghi Git hiện hành và quyền duyệt ghi Git.",
                RepoAction.EditCode => "Cần quyền sửa code trong repository này.",
                RepoAction.Comment => "Cần quyền bình luận trong repository này.",
                RepoAction.AiChat => "Cần quyền hỏi AI trong repository này.",
                RepoAction.AiEdit => "Cần quyền dùng AI để sửa code trong repository này.",
                RepoAction.Accept => "Cần quyền chấp nhận giải pháp trong repository này.",
                RepoAction.ManageRoles => "Chỉ admin của repository mới quản lý được phân quyền.",
                RepoAction.Trigger => "Cần quyền kích hoạt review trong repository này.",
                RepoAction.Findings => "Cần quyền đổi trạng thái lỗi trong repository này.",
                RepoAction.Check => "Cần quyền kiểm tra giải pháp trong repository này.",
                RepoAction.RunTests => "Cần quyền chạy kiểm thử trong repository này.",
                RepoAction.RunboxEnv => "Cần quyền cấu hình môi trường Runbox trong repository này.",
                RepoAction.AiSkills => "Cần quyền quản lý skill AI của dự án này.",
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
