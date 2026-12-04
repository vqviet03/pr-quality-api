using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared;

namespace PrQuality.Access;

public sealed record GitUserInfo(string Id, string Login, string? Name, string? AvatarUrl, string? Email);

/// <summary>OAuth login against a Git server kind. GitHub.com and GitHub Enterprise share one implementation.</summary>
/// <summary>Tokens from a Git server. Expiry fields are null when the server issues tokens that do not expire.</summary>
public sealed record GitTokenGrant(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, DateTimeOffset? RefreshExpiresAt);

public interface IGitOAuthClient
{
    string Kind { get; }
    string AuthorizeUrl(GitServer server, string state, string redirectUri);
    Task<GitTokenGrant> ExchangeCodeAsync(GitServer server, string code, string redirectUri, CancellationToken ct);
    /// <summary>Renews an expiring user token. Null when the server refuses (refresh token expired, revoked or already used).</summary>
    Task<GitTokenGrant?> RefreshAsync(GitServer server, string refreshToken, CancellationToken ct);
    Task<GitUserInfo> GetUserAsync(GitServer server, string accessToken, CancellationToken ct);
}

public sealed class GitHubOAuthClient(IHttpClientFactory http, ISecretStore secrets, IClock clock) : IGitOAuthClient
{
    public string Kind => "github";

    public string AuthorizeUrl(GitServer s, string state, string redirectUri) =>
        $"{s.WebUrl.TrimEnd('/')}/login/oauth/authorize?client_id={Uri.EscapeDataString(s.OAuthClientId ?? "")}&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}&scope={Uri.EscapeDataString("repo read:user")}";

    public async Task<GitTokenGrant> ExchangeCodeAsync(GitServer s, string code, string redirectUri, CancellationToken ct) =>
        await TokenAsync(s, new() { ["code"] = code, ["redirect_uri"] = redirectUri }, ct)
        ?? throw AppException.BadRequest("oauth_failed", "Máy chủ Git từ chối mã đăng nhập.");

    public Task<GitTokenGrant?> RefreshAsync(GitServer s, string refreshToken, CancellationToken ct) =>
        TokenAsync(s, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }, ct);

    /// <summary>
    /// POST /login/oauth/access_token. With "Expire user access tokens" on, GitHub also returns expires_in, refresh_token and
    /// refresh_token_expires_in (seconds); a refresh token works once and the response carries the next one.
    /// </summary>
    private async Task<GitTokenGrant?> TokenAsync(GitServer s, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = s.OAuthClientId ?? "";
        form["client_secret"] = secrets.Get(s.OAuthClientSecretRef) ?? "";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{s.WebUrl.TrimEnd('/')}/login/oauth/access_token") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await http.CreateClient("git").SendAsync(req, ct);
        var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
        if (!root.TryGetProperty("access_token", out var t) || t.GetString() is not { Length: > 0 } access) return null;
        var now = clock.UtcNow;
        DateTimeOffset? In(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt64(out var secs) && secs > 0 ? now.AddSeconds(secs) : null;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        return new GitTokenGrant(access, string.IsNullOrEmpty(refresh) ? null : refresh, In("expires_in"), In("refresh_token_expires_in"));
    }

    public async Task<GitUserInfo> GetUserAsync(GitServer s, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{s.ApiUrl.TrimEnd('/')}/user");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.UserAgent.ParseAdd("pr-quality");
        using var res = await http.CreateClient("git").SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var u = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)).RootElement;
        string? Str(string n) => u.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new GitUserInfo(u.GetProperty("id").GetRawText(), Str("login")!, Str("name"), Str("avatar_url"), Str("email"));
    }
}

/// <summary>
/// The current Git token of a user. Expiring tokens are renewed shortly before they expire with the refresh token. Refresh
/// tokens work once, so a renewal only replaces the row that still holds the refresh token it used: when two requests renew
/// at the same time, the second one takes the token the first one stored instead of spending the refresh token again.
/// </summary>
public sealed class GitIdentityTokens(AccessDbContext db, TokenProtector protector, IEnumerable<IGitOAuthClient> clients, IClock clock,
    Microsoft.Extensions.Logging.ILogger<GitIdentityTokens> log)
{
    /// <summary>Renew this long before expiry, so a token never runs out in the middle of a job.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>A usable token, or null when the user has to sign in with Git again.</summary>
    public async Task<string?> GetAsync(GitServer server, GitIdentity identity, CancellationToken ct)
    {
        var token = protector.Unprotect(identity.AccessTokenProtected);
        if (token is null) return null;
        if (identity.TokenExpiresAt is null || identity.TokenExpiresAt > clock.UtcNow + Margin) return token;

        var gate = Gates.GetOrAdd(identity.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = await db.Identities.AsNoTracking().FirstOrDefaultAsync(i => i.Id == identity.Id, ct);
            if (current is null) return null;
            if (current.TokenExpiresAt is null || current.TokenExpiresAt > clock.UtcNow + Margin) return protector.Unprotect(current.AccessTokenProtected);
            var refresh = protector.Unprotect(current.RefreshTokenProtected);
            if (refresh is null || current.RefreshTokenExpiresAt <= clock.UtcNow)
                return current.TokenExpiresAt > clock.UtcNow ? protector.Unprotect(current.AccessTokenProtected) : null;

            var client = clients.FirstOrDefault(c => c.Kind == server.Kind);
            var grant = client is null ? null : await client.RefreshAsync(server, refresh, ct);
            if (grant is null)
            {
                log.LogWarning("Git token renewal refused for {Login} on {Server}; the user has to sign in again", current.Login, server.Name);
                return current.TokenExpiresAt > clock.UtcNow ? protector.Unprotect(current.AccessTokenProtected) : null;
            }
            var used = current.RefreshTokenProtected;
            var updated = await db.Identities.Where(i => i.Id == current.Id && i.RefreshTokenProtected == used).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.AccessTokenProtected, protector.Protect(grant.AccessToken))
                .SetProperty(i => i.TokenExpiresAt, grant.ExpiresAt)
                .SetProperty(i => i.RefreshTokenProtected, grant.RefreshToken == null ? null : protector.Protect(grant.RefreshToken))
                .SetProperty(i => i.RefreshTokenExpiresAt, grant.RefreshExpiresAt), ct);
            if (updated == 0)   // another process renewed first: use what it stored
                return protector.Unprotect((await db.Identities.AsNoTracking().FirstAsync(i => i.Id == current.Id, ct)).AccessTokenProtected);
            log.LogInformation("Renewed Git token for {Login} on {Server}", current.Login, server.Name);
            return grant.AccessToken;
        }
        finally { gate.Release(); }
    }

    /// <summary>Stores a new grant on the identity (sign-in, linking).</summary>
    public void Store(GitIdentity identity, GitTokenGrant grant)
    {
        identity.AccessTokenProtected = protector.Protect(grant.AccessToken);
        identity.TokenExpiresAt = grant.ExpiresAt;
        identity.RefreshTokenProtected = grant.RefreshToken is null ? null : protector.Protect(grant.RefreshToken);
        identity.RefreshTokenExpiresAt = grant.RefreshExpiresAt;
    }
}

public sealed class TokenProtector(IDataProtectionProvider dp)
{
    private readonly IDataProtector _p = dp.CreateProtector("prq.git-token.v1");
    public string Protect(string token) => _p.Protect(token);
    public string? Unprotect(string? value) { if (value is null) return null; try { return _p.Unprotect(value); } catch { return null; } }
}

public sealed class SessionService(AccessDbContext db, IClock clock, IConfiguration config)
{
    public const string CookieName = "prq_session";

    public async Task<string> CreateAsync(Guid userId, Guid orgId, AuthKind kind, Guid? serverId, HttpResponse response, CancellationToken ct)
    {
        var token = Hashing.NewToken();
        var hours = config.GetValue("Security:SessionHours", 12);
        db.Sessions.Add(new Session { Id = Guid.NewGuid(), TokenHash = Hashing.Sha256Hex(token), UserId = userId, OrgId = orgId, AuthKind = kind.ToString(), GitServerId = serverId, CreatedAt = clock.UtcNow, ExpiresAt = clock.UtcNow.AddHours(hours) });
        await db.SaveChangesAsync(ct);
        response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true, Secure = config.GetValue("Security:SecureCookies", true), SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromHours(hours),
        });
        return token;
    }

    /// <summary>Resolves the cookie into the request's current user. Membership is re-read on every request so removal takes effect immediately.</summary>
    public async Task ResolveAsync(HttpContext ctx, CurrentUserAccessor current)
    {
        var token = ctx.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(token)) return;
        var hash = Hashing.Sha256Hex(token);
        var now = clock.UtcNow;
        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash && x.RevokedAt == null && x.ExpiresAt > now);
        if (s is not null) await PopulateAsync(s, current);
    }

    // Only trusted server-side callers may resolve an ID, after verifying a purpose-bound signature.
    public async Task ResolveSignedSessionAsync(Guid id, CurrentUserAccessor current, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.RevokedAt == null && x.ExpiresAt > now, ct);
        if (s is not null) await PopulateAsync(s, current);
    }

    private async Task PopulateAsync(Session s, CurrentUserAccessor current)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == s.UserId);
        if (user is null) return;
        var m = await db.Memberships.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == s.UserId && x.OrgId == s.OrgId);
        current.IsAuthenticated = true;
        current.UserId = user.Id;
        current.SessionId = s.Id;
        current.DisplayName = user.DisplayName;
        current.AuthKind = Enum.Parse<AuthKind>(s.AuthKind);
        current.OrgId = m?.OrgId ?? Guid.Empty;
        current.Roles = m is null ? [] : [m.Role];
    }

    public async Task RevokeAsync(Guid sessionId, HttpResponse response)
    {
        var s = await db.Sessions.FindAsync(sessionId);
        if (s is not null) { s.RevokedAt = clock.UtcNow; await db.SaveChangesAsync(); }
        response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
    }
}

/// <summary>Application-side permissions (role matrix per org). Git permissions are checked separately per repository.</summary>
public sealed class AccessPolicy(AccessDbContext db, ICurrentUser user)
{
    private HashSet<string>? _cache;

    public async Task<HashSet<string>> PermissionsAsync(CancellationToken ct = default)
    {
        if (_cache is not null) return _cache;
        if (!user.IsAuthenticated || user.OrgId == Guid.Empty) return _cache = [];
        return _cache = await RolePermissionsAsync(user.OrgId, user.Roles.FirstOrDefault() ?? "", ct);
    }

    /// <summary>What a role may do: the owner everything (reserved included); any other role its stored, non-reserved permissions.</summary>
    public async Task<HashSet<string>> RolePermissionsAsync(Guid orgId, string role, CancellationToken ct = default)
    {
        if (role == Roles.Owner) return [.. Permissions.All];
        var rows = await db.RolePermissions.AsNoTracking().Where(r => r.OrgId == orgId && r.Role == role).Select(r => r.Permission).ToListAsync(ct);
        var grantable = Permissions.Grantable.ToHashSet();
        return rows.Where(grantable.Contains).ToHashSet();
    }

    /// <summary>
    /// Nobody gives or takes away what they do not have: every permission in <paramref name="keys"/> must be the caller's own,
    /// and reserved permissions are never given.
    /// </summary>
    public async Task RequireCanGrantAsync(IEnumerable<string> keys, CancellationToken ct = default)
    {
        var mine = await PermissionsAsync(ct);
        var reserved = keys.Where(Permissions.IsReserved).Distinct().ToList();
        if (reserved.Count > 0) throw AppException.Forbidden("reserved_permission", "Quyền gốc chỉ chủ sở hữu có, không cấp được cho vai trò khác.", reserved);
        var missing = keys.Where(k => !mine.Contains(k)).Distinct().ToList();
        if (missing.Count > 0) throw AppException.Forbidden("grant_exceeds_own", "Bạn chỉ cấp hoặc gỡ được những quyền mà chính bạn đang có.", missing);
    }

    /// <summary>The caller may act on someone of <paramref name="role"/> only when that role has nothing the caller lacks.</summary>
    public async Task RequireOutranksAsync(Guid orgId, string role, CancellationToken ct = default)
    {
        if (role == Roles.Owner && !(user.Roles.FirstOrDefault() == Roles.Owner))
            throw AppException.Forbidden("owner_protected", "Chỉ chủ sở hữu mới thao tác được với chủ sở hữu.");
        var theirs = await RolePermissionsAsync(orgId, role, ct);
        var mine = await PermissionsAsync(ct);
        if (theirs.Any(p => !mine.Contains(p)))
            throw AppException.Forbidden("grant_exceeds_own", "Vai trò này có quyền bạn không có; bạn không thao tác được với nó.");
    }

    public async Task<bool> HasAsync(string permission, CancellationToken ct = default) => (await PermissionsAsync(ct)).Contains(permission);

    public async Task RequireAsync(string permission, CancellationToken ct = default)
    {
        RequireMember();
        if (!await HasAsync(permission, ct))
            throw AppException.Forbidden("permission_denied", "Bạn không có quyền thực hiện thao tác này. Liên hệ quản trị tổ chức để được cấp quyền.");
    }

    public void RequireMember()
    {
        if (!user.IsAuthenticated) throw AppException.Unauthorized();
        if (user.OrgId == Guid.Empty) throw AppException.Forbidden("no_organization", "Tài khoản chưa thuộc tổ chức. Máy chủ Git này không tự thêm thành viên; liên hệ quản trị để được mời.");
    }

    public static async Task SeedRoleMatrixAsync(AccessDbContext db, Guid orgId)
    {
        foreach (var role in Roles.All.Where(r => r != Roles.Owner))
            foreach (var p in Permissions.DefaultsFor(role))
                if (!await db.RolePermissions.AnyAsync(r => r.OrgId == orgId && r.Role == role && r.Permission == p))
                    db.RolePermissions.Add(new RolePermission { OrgId = orgId, Role = role, Permission = p });
        await db.SaveChangesAsync();
    }
}

public sealed class ManagerPasswords
{
    private readonly PasswordHasher<ManagerAccount> _h = new();
    public string Hash(ManagerAccount a, string password) => _h.HashPassword(a, password);
    public bool Verify(ManagerAccount a, string password) => _h.VerifyHashedPassword(a, a.PasswordHash, password) != PasswordVerificationResult.Failed;
}

public static class AccessRegistration
{
    public static IServiceCollection AddAccess(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<AccessDbContext>(config, "Access");
        s.AddHttpClient("git", c => { c.Timeout = TimeSpan.FromSeconds(20); c.DefaultRequestHeaders.UserAgent.ParseAdd("pr-quality/1.0"); });
        s.AddScoped<IGitOAuthClient, GitHubOAuthClient>();
        s.AddScoped<GitIdentityTokens>();
        s.AddSingleton<TokenProtector>();
        s.AddSingleton<ManagerPasswords>();
        s.AddScoped<SessionService>();
        s.AddScoped<AccessPolicy>();
        return s;
    }
}
