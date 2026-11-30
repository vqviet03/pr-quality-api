using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Shared;

namespace PrQuality.Projects.Git;

/// <summary>Whose Git credentials an operation runs with, kept for audit.</summary>
public sealed record GitActor(Guid? UserId, string Login, string Token, string Source)
{
    public const string RequestUser = "request_user", Connector = "repo_connector", AppToken = "app_token";
}

/// <summary>
/// Picks the token for a Git call: the signed-in user who makes the request (so writes on Git carry that person's
/// name and permissions); for background work, the user who connected the repository; an optional server app token
/// only as the last resort. Tokens are the ones each user granted to the app when signing in with Git.
/// </summary>
public sealed class GitTokenResolver(AccessDbContext access, ProjectsDbContext projects, ICurrentUser user, GitIdentityTokens tokens, ISecretStore secrets)
{
    public GitActor? Last { get; private set; }

    public async Task<GitActor> ResolveAsync(GitServer server, GitRepoRef? repo, CancellationToken ct)
    {
        var actor = await TryResolveAsync(server, repo, ct)
            ?? throw new AppException(503, "git_token_missing",
                "Không có tài khoản Git nào để thực hiện thao tác này. Người kết nối repository cần đăng nhập lại bằng Git để cấp quyền cho ứng dụng.");
        return Last = actor;
    }

    public async Task<GitActor?> TryResolveAsync(GitServer server, GitRepoRef? repo, CancellationToken ct)
    {
        if (user.IsAuthenticated && await FromUserAsync(server, user.UserId, GitActor.RequestUser, ct) is { } own) return own;
        if (repo is not null)
        {
            var connectedBy = await projects.Repos.AsNoTracking()
                .Where(r => r.GitServerId == server.Id && r.Owner == repo.Owner && r.Name == repo.Name).Select(r => (Guid?)r.ConnectedBy).FirstOrDefaultAsync(ct);
            if (connectedBy is { } uid && await FromUserAsync(server, uid, GitActor.Connector, ct) is { } connector) return connector;
        }
        return secrets.Get(server.AppTokenSecretRef) is { Length: > 0 } app ? new GitActor(null, "app", app, GitActor.AppToken) : null;
    }

    private async Task<GitActor?> FromUserAsync(GitServer server, Guid userId, string source, CancellationToken ct)
    {
        var identity = await access.Identities.AsNoTracking().FirstOrDefaultAsync(i => i.UserId == userId && i.GitServerId == server.Id, ct);
        return identity is not null && await tokens.GetAsync(server, identity, ct) is { } token ? new GitActor(userId, identity.Login, token, source) : null;
    }
}
