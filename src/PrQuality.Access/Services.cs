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
public interface IGitOAuthClient
{
    string Kind { get; }
    string AuthorizeUrl(GitServer server, string state, string redirectUri);
    Task<string> ExchangeCodeAsync(GitServer server, string code, string redirectUri, CancellationToken ct);
    Task<GitUserInfo> GetUserAsync(GitServer server, string accessToken, CancellationToken ct);
}

public sealed class GitHubOAuthClient(IHttpClientFactory http, ISecretStore secrets) : IGitOAuthClient
{
    public string Kind => "github";

    public string AuthorizeUrl(GitServer s, string state, string redirectUri) =>
        $"{s.WebUrl.TrimEnd('/')}/login/oauth/authorize?client_id={Uri.EscapeDataString(s.OAuthClientId ?? "")}&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}&scope={Uri.EscapeDataString("repo read:user")}";

    public async Task<string> ExchangeCodeAsync(GitServer s, string code, string redirectUri, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{s.WebUrl.TrimEnd('/')}/login/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = s.OAuthClientId ?? "", ["client_secret"] = secrets.Get(s.OAuthClientSecretRef) ?? "",
                ["code"] = code, ["redirect_uri"] = redirectUri,
            }),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await http.CreateClient("git").SendAsync(req, ct);
        var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("access_token", out var t) ? t.GetString()! : throw AppException.BadRequest("oauth_failed", "Máy chủ Git từ chối mã đăng nhập.");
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
        if (s is null) return;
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
        var role = user.Roles.FirstOrDefault() ?? "";
        var rows = await db.RolePermissions.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.Role == role).Select(r => r.Permission).ToListAsync(ct);
        return _cache = rows.ToHashSet();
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
        foreach (var (role, perms) in Permissions.Defaults)
            foreach (var p in perms)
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
        s.AddSingleton<TokenProtector>();
        s.AddSingleton<ManagerPasswords>();
        s.AddScoped<SessionService>();
        s.AddScoped<AccessPolicy>();
        return s;
    }
}
