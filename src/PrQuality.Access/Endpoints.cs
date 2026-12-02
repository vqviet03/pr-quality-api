using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PrQuality.Shared;

namespace PrQuality.Access;

public static class AccessEndpoints
{
    private static string OAuthCookie(string state) => $"prq_oauth_{state}";
    private static CookieOptions OAuthCookieOptions(IConfiguration config) => new()
    {
        HttpOnly = true, Secure = config.GetValue("Security:SecureCookies", true), SameSite = SameSiteMode.Lax,
        Path = "/v1/auth/github/callback", MaxAge = TimeSpan.FromMinutes(10),
    };

    public static object Ok(object? data) => new { data };

    public static object ServerDto(GitServer s) => new
    {
        s.Id, s.Name, s.Kind, s.WebUrl, s.IsDefault, s.Enabled, s.AutoJoin, s.LastProbeAt, s.LastProbeError,
        capabilities = Json.Deserialize(s.CapabilitiesJson, new Dictionary<string, bool>()),
        oauthConfigured = s.Kind == "fake" || !string.IsNullOrEmpty(s.OAuthClientId),
    };

    public static void MapAccess(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1");

        // Public: server picker on /login and /login/manager.
        g.MapGet("/auth/servers", async (AccessDbContext db) =>
            Ok((await db.GitServers.AsNoTracking().Where(s => s.Enabled).OrderByDescending(s => s.IsDefault).ThenBy(s => s.Name).ToListAsync()).Select(ServerDto)));

        g.MapGet("/auth/github/start", async (Guid serverId, string? mode, string? returnUrl, AccessDbContext db, IEnumerable<IGitOAuthClient> clients,
            IClock clock, ICurrentUser user, HttpContext http, IConfiguration config) =>
        {
            var server = await db.GitServers.FirstOrDefaultAsync(s => s.Id == serverId && s.Enabled) ?? throw AppException.BadRequest("unknown_server", "Máy chủ Git không tồn tại hoặc đã tắt.");
            var caps = Json.Deserialize(server.CapabilitiesJson, new Dictionary<string, bool>());
            if (!caps.GetValueOrDefault("login", server.Kind == "fake")) throw AppException.BadRequest("login_unsupported", "Máy chủ này chưa hỗ trợ đăng nhập. Quản trị cần kiểm tra cấu hình OAuth.");
            var m = mode == "link" ? "link" : "login";
            if (m == "link" && !user.IsAuthenticated) throw AppException.Unauthorized();
            var correlation = Hashing.NewToken(32);
            var state = Hashing.Sha256Hex(correlation);
            http.Response.Cookies.Append(OAuthCookie(state), correlation, OAuthCookieOptions(config));
            db.OAuthStates.Add(new OAuthState { State = state, GitServerId = serverId, Mode = m, UserId = m == "link" ? user.UserId : null, ReturnUrl = SafeReturn(returnUrl), ExpiresAt = clock.UtcNow.AddMinutes(10) });
            await db.SaveChangesAsync();
            var client = clients.First(c => c.Kind == server.Kind);
            return Results.Redirect(client.AuthorizeUrl(server, state, CallbackUrl(http, config)));
        });

        g.MapGet("/auth/github/callback", async (string? code, string? state, string? error, AccessDbContext db, IEnumerable<IGitOAuthClient> clients,
            IClock clock, SessionService sessions, GitIdentityTokens tokens, IConfiguration config, HttpContext http, ICurrentUser user, IAuditSink audit) =>
        {
            var frontend = config["App:FrontendUrl"]?.TrimEnd('/') ?? "";
            if (state is not { Length: 64 } || !state.All(char.IsAsciiHexDigit)
                || !http.Request.Cookies.TryGetValue(OAuthCookie(state), out var correlation)
                || !string.Equals(Hashing.Sha256Hex(correlation), state, StringComparison.Ordinal))
                return Results.Redirect($"{frontend}/login?error=state_invalid");

            var st = await db.OAuthStates.AsNoTracking().FirstOrDefaultAsync(s => s.State == state);
            if (st is null || st.ExpiresAt < clock.UtcNow || (st.Mode == "link" && (!user.IsAuthenticated || user.UserId != st.UserId)))
                return Results.Redirect($"{frontend}/login?error=state_invalid");

            var consumed = await db.OAuthStates.Where(s => s.State == state).ExecuteDeleteAsync(http.RequestAborted);
            http.Response.Cookies.Delete(OAuthCookie(state), OAuthCookieOptions(config));
            if (consumed == 0 || string.IsNullOrEmpty(code))
                return Results.Redirect($"{frontend}/login?error={Uri.EscapeDataString(error ?? "state_invalid")}");
            var server = await db.GitServers.FirstAsync(s => s.Id == st.GitServerId);
            var client = clients.First(c => c.Kind == server.Kind);
            var grant = await client.ExchangeCodeAsync(server, code, CallbackUrl(http, config), http.RequestAborted);
            var info = await client.GetUserAsync(server, grant.AccessToken, http.RequestAborted);

            var identity = await db.Identities.FirstOrDefaultAsync(i => i.GitServerId == server.Id && i.GitUserId == info.Id);
            Guid userId;
            if (st.Mode == "link")
            {
                if (identity is not null && identity.UserId != st.UserId)
                    return Results.Redirect($"{frontend}/account/github?error=identity_in_use");
                userId = st.UserId!.Value;
            }
            else if (identity is not null) userId = identity.UserId;
            else
            {
                var u = new User { Id = Guid.NewGuid(), DisplayName = info.Name ?? info.Login, Email = info.Email, CreatedAt = clock.UtcNow };
                db.Users.Add(u);
                userId = u.Id;
            }
            identity ??= new GitIdentity { Id = Guid.NewGuid(), GitServerId = server.Id, GitUserId = info.Id, LinkedAt = clock.UtcNow };
            if (db.Entry(identity).State == EntityState.Detached) db.Identities.Add(identity);
            identity.UserId = userId; identity.Login = info.Login; identity.Name = info.Name; identity.AvatarUrl = info.AvatarUrl;
            tokens.Store(identity, grant);
            await db.SaveChangesAsync();

            if (st.Mode == "login")
            {
                var org = await db.Memberships.Where(m => m.UserId == userId).OrderBy(m => m.JoinedAt).Select(m => m.OrgId).FirstOrDefaultAsync();
                // Internal company Git: whoever can sign in is an employee and joins without an invitation.
                if (org == Guid.Empty && server.AutoJoin && await db.Orgs.OrderBy(o => o.CreatedAt).FirstOrDefaultAsync() is { } company)
                {
                    db.Memberships.Add(new Membership { OrgId = company.Id, UserId = userId, Role = company.DefaultRole, JoinedAt = clock.UtcNow });
                    await db.SaveChangesAsync();
                    await audit.WriteAsync("member.auto_joined", "user", userId.ToString(), new { login = info.Login, server = server.Name, role = company.DefaultRole });
                    org = company.Id;
                }
                await sessions.CreateAsync(userId, org, AuthKind.GitHub, server.Id, http.Response, http.RequestAborted);
            }
            return Results.Redirect(frontend + st.ReturnUrl);
        });

        g.MapPost("/auth/manager/login", async (ManagerLoginRequest req, AccessDbContext db, ManagerPasswords pw, SessionService sessions, IClock clock, HttpContext http) =>
        {
            var generic = new AppException(401, "invalid_credentials", "Tài khoản hoặc mật khẩu không đúng.");
            var acc = await db.ManagerAccounts.FirstOrDefaultAsync(a => a.Username == req.Username.Trim().ToLower());
            if (acc is null || acc.Disabled) throw generic;
            if (acc.LockedUntil > clock.UtcNow) throw new AppException(429, "account_locked", "Tạm khóa sau nhiều lần sai mật khẩu. Thử lại sau ít phút.");
            if (!pw.Verify(acc, req.Password))
            {
                acc.FailedCount++;
                if (acc.FailedCount >= 5) { acc.LockedUntil = clock.UtcNow.AddMinutes(15); acc.FailedCount = 0; }
                await db.SaveChangesAsync();
                throw generic;
            }
            acc.FailedCount = 0; acc.LockedUntil = null;
            await db.SaveChangesAsync();
            var org = await db.Memberships.Where(m => m.UserId == acc.UserId).OrderBy(m => m.JoinedAt).Select(m => m.OrgId).FirstOrDefaultAsync();
            await sessions.CreateAsync(acc.UserId, org, AuthKind.Password, null, http.Response, http.RequestAborted);
            return Ok(new { ok = true });
        });

        g.MapPost("/auth/logout", async (ICurrentUser user, SessionService sessions, HttpContext http) =>
        {
            if (user.IsAuthenticated) await sessions.RevokeAsync(user.SessionId, http.Response);
            return Ok(new { ok = true });
        });

        g.MapGet("/me", async (ICurrentUser user, AccessDbContext db, AccessPolicy policy) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var u = await db.Users.AsNoTracking().FirstAsync(x => x.Id == user.UserId);
            var identities = await db.Identities.AsNoTracking().Where(i => i.UserId == user.UserId)
                .Join(db.GitServers, i => i.GitServerId, s => s.Id, (i, s) => new { i.Id, i.Login, i.Name, i.AvatarUrl, i.LinkedAt, serverId = s.Id, serverName = s.Name }).ToListAsync();
            var orgs = await db.Memberships.AsNoTracking().Where(m => m.UserId == user.UserId)
                .Join(db.Orgs, m => m.OrgId, o => o.Id, (m, o) => new { o.Id, o.Name, o.Slug, m.Role }).ToListAsync();
            var manager = await db.ManagerAccounts.AsNoTracking().Where(a => a.UserId == user.UserId).Select(a => a.Username).FirstOrDefaultAsync();
            return Ok(new
            {
                id = u.Id, u.DisplayName, u.Email, u.TimeZone, u.Theme, authKind = user.AuthKind.ToString().ToLower(),
                orgId = user.OrgId == Guid.Empty ? (Guid?)null : user.OrgId, role = user.Roles.FirstOrDefault(),
                permissions = await policy.PermissionsAsync(), identities, orgs, managerUsername = manager,
                gitLinked = identities.Count > 0,
            });
        });

        g.MapPatch("/me/settings", async (UserSettingsRequest req, ICurrentUser user, AccessDbContext db) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var u = await db.Users.FirstAsync(x => x.Id == user.UserId);
            if (req.TimeZone is not null) { try { TimeZoneInfo.FindSystemTimeZoneById(req.TimeZone); } catch { throw AppException.BadRequest("invalid_timezone", "Múi giờ không hợp lệ."); } u.TimeZone = req.TimeZone; }
            if (req.Theme is "light" or "dark" or "system") u.Theme = req.Theme;
            if (req.DisplayName is { Length: > 0 and <= 120 }) u.DisplayName = req.DisplayName;
            await db.SaveChangesAsync();
            return Ok(new { u.TimeZone, u.Theme, u.DisplayName });
        });

        g.MapPost("/me/org", async (SwitchOrgRequest req, ICurrentUser user, AccessDbContext db) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            if (!await db.Memberships.AnyAsync(m => m.UserId == user.UserId && m.OrgId == req.OrgId)) throw AppException.NotFoundOrForbidden("tổ chức");
            var s = await db.Sessions.FirstAsync(x => x.Id == user.SessionId);
            s.OrgId = req.OrgId;
            await db.SaveChangesAsync();
            return Ok(new { ok = true });
        });

        g.MapDelete("/me/identities/{id:guid}", async (Guid id, ICurrentUser user, AccessDbContext db, IAuditSink audit) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var i = await db.Identities.FirstOrDefaultAsync(x => x.Id == id && x.UserId == user.UserId) ?? throw AppException.NotFoundOrForbidden("liên kết");
            var hasPassword = await db.ManagerAccounts.AnyAsync(a => a.UserId == user.UserId);
            var others = await db.Identities.CountAsync(x => x.UserId == user.UserId);
            if (!hasPassword && others <= 1) throw AppException.Conflict("last_identity", "Không thể gỡ liên kết GitHub duy nhất của tài khoản đăng nhập bằng GitHub.");
            db.Identities.Remove(i);
            await db.SaveChangesAsync();
            await audit.WriteAsync("identity.unlinked", "git_identity", id.ToString());
            return Ok(new { ok = true });
        });

        // Invitations (ACC-02 /invite/:token)
        g.MapGet("/invitations/{token}", async (string token, AccessDbContext db, IClock clock, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var inv = await db.Invitations.AsNoTracking().FirstOrDefaultAsync(i => i.TokenHash == Hashing.Sha256Hex(token)) ?? throw AppException.NotFoundOrForbidden("lời mời");
            var org = await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == inv.OrgId);
            var status = inv.AcceptedAt is not null ? "accepted" : inv.ExpiresAt < clock.UtcNow ? "expired" : "valid";
            return Ok(new { orgName = org.Name, inv.Role, inv.Invitee, inv.ExpiresAt, status });
        });

        g.MapPost("/invitations/{token}/accept", async (string token, AccessDbContext db, IClock clock, ICurrentUser user, IAuditSink audit) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var inv = await db.Invitations.FirstOrDefaultAsync(i => i.TokenHash == Hashing.Sha256Hex(token)) ?? throw AppException.NotFoundOrForbidden("lời mời");
            if (inv.AcceptedAt is not null || inv.ExpiresAt < clock.UtcNow) throw AppException.Conflict("invitation_invalid", "Lời mời đã dùng hoặc hết hạn.");
            var logins = await db.Identities.Where(i => i.UserId == user.UserId).Select(i => i.Login.ToLower()).ToListAsync();
            var email = await db.Users.Where(u => u.Id == user.UserId).Select(u => u.Email).FirstOrDefaultAsync();
            if (!logins.Contains(inv.Invitee.ToLower()) && !string.Equals(email, inv.Invitee, StringComparison.OrdinalIgnoreCase))
                throw AppException.Forbidden("invitation_mismatch", "Lời mời dành cho tài khoản khác. Đăng nhập bằng đúng tài khoản được mời.");
            if (!await db.Memberships.AnyAsync(m => m.OrgId == inv.OrgId && m.UserId == user.UserId))
                db.Memberships.Add(new Membership { OrgId = inv.OrgId, UserId = user.UserId, Role = inv.Role, JoinedAt = clock.UtcNow });
            inv.AcceptedAt = clock.UtcNow; inv.AcceptedBy = user.UserId;
            var s = await db.Sessions.FirstAsync(x => x.Id == user.SessionId);
            s.OrgId = inv.OrgId;
            await db.SaveChangesAsync();
            return Ok(new { orgId = inv.OrgId });
        });

        MapAdmin(g.MapGroup("/admin"));
    }

    private static void MapAdmin(RouteGroupBuilder a)
    {
        a.MapGet("/organization", async (AccessDbContext db, ICurrentUser user, AccessPolicy policy) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            var org = await db.Orgs.AsNoTracking().FirstAsync(o => o.Id == user.OrgId);
            var members = await db.Memberships.AsNoTracking().Where(m => m.OrgId == user.OrgId)
                .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { userId = u.Id, u.DisplayName, u.Email, m.Role, m.JoinedAt }).ToListAsync();
            var ids = members.Select(m => m.userId).ToList();
            var identities = await db.Identities.AsNoTracking().Where(i => ids.Contains(i.UserId)).Select(i => new { i.UserId, i.Login, i.GitServerId }).ToListAsync();
            var managers = await db.ManagerAccounts.AsNoTracking().Where(x => ids.Contains(x.UserId)).Select(x => new { x.UserId, x.Username, x.Disabled }).ToListAsync();
            var invites = await db.Invitations.AsNoTracking().Where(i => i.OrgId == user.OrgId && i.AcceptedAt == null).Select(i => new { i.Id, i.Invitee, i.Role, i.ExpiresAt }).ToListAsync();
            return Ok(new
            {
                org.Id, org.Name, org.Slug, org.MaxConcurrentJobs, org.DefaultRole,
                members = members.Select(m => new
                {
                    m.userId, m.DisplayName, m.Email, m.Role, m.JoinedAt,
                    gitLogins = identities.Where(i => i.UserId == m.userId).Select(i => i.Login),
                    manager = managers.FirstOrDefault(x => x.UserId == m.userId),
                }),
                invitations = invites,
            });
        });

        a.MapPost("/invitations", async (InviteRequest req, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IClock clock, IAuditSink audit, IConfiguration config) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            if (!Roles.All.Contains(req.Role) || req.Role == Roles.Owner) throw AppException.BadRequest("invalid_role", "Vai trò không hợp lệ.");
            var token = Hashing.NewToken();
            db.Invitations.Add(new Invitation { Id = Guid.NewGuid(), OrgId = user.OrgId, TokenHash = Hashing.Sha256Hex(token), Role = req.Role, Invitee = req.Invitee.Trim(), InvitedBy = user.UserId, ExpiresAt = clock.UtcNow.AddDays(7) });
            await db.SaveChangesAsync();
            await audit.WriteAsync("member.invited", "invitation", req.Invitee, new { req.Role });
            return Ok(new { url = $"{config["App:FrontendUrl"]?.TrimEnd('/')}/invite/{token}", expiresInDays = 7 });
        });

        a.MapPatch("/organization", async (OrgSettingsRequest req, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            var org = await db.Orgs.FirstAsync(o => o.Id == user.OrgId);
            if (req.DefaultRole is { } role)
            {
                if (role == Roles.Owner || !Permissions.Defaults.ContainsKey(role)) throw AppException.BadRequest("invalid_role", "Vai trò mặc định không hợp lệ.");
                org.DefaultRole = role;
            }
            await db.SaveChangesAsync();
            await audit.WriteAsync("organization.updated", "organization", org.Id.ToString(), new { org.DefaultRole });
            return Ok(new { org.DefaultRole });
        });

        a.MapPatch("/members/{userId:guid}", async (Guid userId, RoleChangeRequest req, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            var m = await db.Memberships.FirstOrDefaultAsync(x => x.OrgId == user.OrgId && x.UserId == userId) ?? throw AppException.NotFoundOrForbidden("thành viên");
            if (!Roles.All.Contains(req.Role)) throw AppException.BadRequest("invalid_role", "Vai trò không hợp lệ.");
            if (m.Role == Roles.Owner && req.Role != Roles.Owner && await db.Memberships.CountAsync(x => x.OrgId == user.OrgId && x.Role == Roles.Owner) == 1)
                throw AppException.Conflict("last_owner", "Tổ chức cần ít nhất một chủ sở hữu.");
            var old = m.Role; m.Role = req.Role;
            await db.SaveChangesAsync();
            await audit.WriteAsync("member.role_changed", "user", userId.ToString(), new { from = old, to = req.Role });
            return Ok(new { ok = true });
        });

        a.MapDelete("/members/{userId:guid}", async (Guid userId, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IAuditSink audit, IClock clock) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            var m = await db.Memberships.FirstOrDefaultAsync(x => x.OrgId == user.OrgId && x.UserId == userId) ?? throw AppException.NotFoundOrForbidden("thành viên");
            if (m.Role == Roles.Owner) throw AppException.Conflict("owner_protected", "Chuyển quyền chủ sở hữu trước khi gỡ.");
            db.Memberships.Remove(m);
            foreach (var s in db.Sessions.Where(s => s.UserId == userId && s.OrgId == user.OrgId && s.RevokedAt == null)) s.RevokedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync("member.removed", "user", userId.ToString());
            return Ok(new { ok = true });
        });

        a.MapGet("/roles", async (AccessDbContext db, ICurrentUser user, AccessPolicy policy) =>
        {
            await policy.RequireAsync(Permissions.RolesManage);
            var rows = await db.RolePermissions.AsNoTracking().Where(r => r.OrgId == user.OrgId).ToListAsync();
            return Ok(new { roles = Roles.All, permissions = Permissions.All, matrix = Roles.All.ToDictionary(r => r, r => rows.Where(x => x.Role == r).Select(x => x.Permission)) });
        });

        a.MapPut("/roles/{role}", async (string role, RolePermissionsRequest req, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.RolesManage);
            if (!Roles.All.Contains(role) || role == Roles.Owner) throw AppException.BadRequest("invalid_role", "Không thể sửa vai trò này.");
            var invalid = req.Permissions.Except(Permissions.All).ToList();
            if (invalid.Count > 0) throw AppException.BadRequest("invalid_permission", "Quyền không hợp lệ.", invalid);
            db.RolePermissions.RemoveRange(db.RolePermissions.Where(r => r.OrgId == user.OrgId && r.Role == role));
            db.RolePermissions.AddRange(req.Permissions.Distinct().Select(p => new RolePermission { OrgId = user.OrgId, Role = role, Permission = p }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("role.updated", "role", role, new { req.Permissions });
            return Ok(new { ok = true });
        });

        a.MapPost("/manager-accounts", async (ManagerAccountRequest req, AccessDbContext db, ICurrentUser user, AccessPolicy policy, ManagerPasswords pw, IClock clock, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            if (req.Password.Length < 12) throw AppException.BadRequest("weak_password", "Mật khẩu cần ít nhất 12 ký tự.");
            var username = req.Username.Trim().ToLower();
            if (await db.ManagerAccounts.AnyAsync(x => x.Username == username)) throw AppException.Conflict("username_taken", "Tên tài khoản đã tồn tại.");
            var u = new User { Id = Guid.NewGuid(), DisplayName = req.DisplayName, Email = req.Email, CreatedAt = clock.UtcNow };
            var acc = new ManagerAccount { Id = Guid.NewGuid(), UserId = u.Id, Username = username, CreatedAt = clock.UtcNow };
            acc.PasswordHash = pw.Hash(acc, req.Password);
            db.Users.Add(u); db.ManagerAccounts.Add(acc);
            db.Memberships.Add(new Membership { OrgId = user.OrgId, UserId = u.Id, Role = Roles.All.Contains(req.Role) ? req.Role : Roles.Admin, JoinedAt = clock.UtcNow });
            await db.SaveChangesAsync();
            await audit.WriteAsync("manager_account.created", "user", u.Id.ToString(), new { username });
            return Ok(new { userId = u.Id });
        });

        a.MapPost("/manager-accounts/{userId:guid}/disable", async (Guid userId, AccessDbContext db, ICurrentUser user, AccessPolicy policy, IAuditSink audit, IClock clock) =>
        {
            await policy.RequireAsync(Permissions.MembersManage);
            if (!await db.Memberships.AnyAsync(m => m.OrgId == user.OrgId && m.UserId == userId)) throw AppException.NotFoundOrForbidden("tài khoản");
            var acc = await db.ManagerAccounts.FirstOrDefaultAsync(x => x.UserId == userId) ?? throw AppException.NotFoundOrForbidden("tài khoản");
            acc.Disabled = true;
            foreach (var s in db.Sessions.Where(s => s.UserId == userId && s.RevokedAt == null)) s.RevokedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync("manager_account.disabled", "user", userId.ToString());
            return Ok(new { ok = true });
        });
    }

    private static string CallbackUrl(HttpContext http, IConfiguration config) =>
        (config["App:PublicApiUrl"]?.TrimEnd('/') ?? $"{http.Request.Scheme}://{http.Request.Host}") + "/v1/auth/github/callback";

    private static string SafeReturn(string? url) => url is { Length: > 0 } && url.StartsWith('/') && !url.StartsWith("//") ? url : "/";
}

public sealed record ManagerLoginRequest(string Username, string Password);
public sealed record UserSettingsRequest(string? TimeZone, string? Theme, string? DisplayName);
public sealed record SwitchOrgRequest(Guid OrgId);
public sealed record InviteRequest(string Invitee, string Role);
public sealed record RoleChangeRequest(string Role);
public sealed record RolePermissionsRequest(string[] Permissions);
public sealed record ManagerAccountRequest(string Username, string Password, string DisplayName, string? Email, string Role);

public sealed record OrgSettingsRequest(string? DefaultRole);
