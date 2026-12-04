using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Shared;

namespace PrQuality.Projects;

public sealed record RoleRequest(string? Name, string? Description, string[]? Actions);
public sealed record GroupRequest(string? Name, Guid[]? Members);
public sealed record AssignmentItem(string SubjectKind, Guid SubjectId, Guid RoleId);
public sealed record AssignmentsRequest(AssignmentItem[]? Items);
public sealed record ProjectRoleTemplateRequest(string[]? Actions, string[]? Locked);

/// <summary>
/// Access control of one repository, managed by its Git admins: roles (built-in ones editable, custom ones added), groups of
/// members, and who has which role. People with no role keep the defaults of their Git permission.
/// </summary>
public static class RepoRolesEndpoints
{
    private static object Ok(object? data) => new { data };

    private static string[] Developer => [.. RepoActions.ReadLevel, RepoActions.Trigger, RepoActions.Findings, RepoActions.RunTests, RepoActions.Runbox,
        RepoActions.AiEdit, RepoActions.EditCode, RepoActions.Check, RepoActions.Accept, .. ExtraFor("developer")];

    /// <summary>Built-in repository roles and their actions when the organization has no template for them.</summary>
    public static (string Key, string Name, string[] Actions)[] Builtins =>
    [
        ("viewer", "Người xem", [.. RepoActions.ReadLevel, .. ExtraFor("viewer")]),
        ("developer", "Nhà phát triển", Developer),
        ("approver", "Người duyệt", [.. Developer, RepoActions.Publish, .. ExtraFor("approver")]),
        ("admin", "Quản trị", RepoActions.Every),
    ];

    /// <summary>Actions other modules give to built-in repository roles by default (e.g. viewing project skills).</summary>
    private static readonly Dictionary<string, List<string>> ExtraDefaults = [];
    public static void RegisterDefault(string builtin, string action) { lock (ExtraDefaults) { if (!ExtraDefaults.TryGetValue(builtin, out var l)) ExtraDefaults[builtin] = l = []; if (!l.Contains(action)) l.Add(action); } }
    private static string[] ExtraFor(string builtin) { lock (ExtraDefaults) return [.. ExtraDefaults.GetValueOrDefault(builtin) ?? []]; }

    public sealed record Template(string Builtin, string[] Actions, string[] Locked);

    /// <summary>The organization's templates of the built-in roles, and "custom" (what custom roles may hold).</summary>
    public static async Task<Dictionary<string, Template>> TemplatesAsync(ProjectsDbContext db, Guid orgId)
    {
        var rows = await db.ProjectRoleTemplates.AsNoTracking().Where(t => t.OrgId == orgId).ToListAsync();
        var result = new Dictionary<string, Template>();
        foreach (var b in Builtins.Select(b => (Key: b.Key, Actions: b.Actions)).Append((Key: "custom", Actions: RepoActions.Every)))
        {
            var row = rows.FirstOrDefault(r => r.Builtin == b.Key);
            result[b.Key] = row is null ? new(b.Key, b.Actions, [])
                : new(b.Key, Json.Deserialize(row.ActionsJson, Array.Empty<string>()).Where(RepoActions.Every.Contains).ToArray(), Json.Deserialize(row.LockedJson, Array.Empty<string>()).Where(RepoActions.Every.Contains).ToArray());
        }
        return result;
    }

    private static async Task EnsureBuiltinsAsync(ProjectsDbContext db, Guid repoId, Guid orgId, IClock clock)
    {
        var have = await db.RepoRoles.Where(r => r.RepoId == repoId && r.Builtin != null).Select(r => r.Builtin).ToListAsync();
        var templates = await TemplatesAsync(db, orgId);
        foreach (var b in Builtins.Where(b => !have.Contains(b.Key)))
            db.RepoRoles.Add(new RepoRole { Id = Guid.NewGuid(), RepoId = repoId, Name = b.Name, Builtin = b.Key, ActionsJson = Json.Serialize(templates[b.Key].Actions), CreatedAt = clock.UtcNow });
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { db.ChangeTracker.Clear(); } // a concurrent first view created them
    }

    private static string[] CleanActions(string[]? actions)
    {
        var unknown = (actions ?? []).Where(a => !RepoActions.Every.Contains(a)).ToList();
        if (unknown.Count > 0) throw AppException.BadRequest("invalid_action", "Quyền không hợp lệ.", unknown);
        return RepoActions.Every.Where(a => a == RepoActions.Read || (actions ?? []).Contains(a)).ToArray();
    }

    /// <summary>
    /// What the organization's template allows: a built-in role keeps its locked actions as the template says; a custom role
    /// holds only actions custom roles may have.
    /// </summary>
    public static string[] ApplyTemplate(string[] actions, string? builtin, Dictionary<string, Template> templates)
    {
        if (builtin is null)
        {
            var allowed = templates["custom"].Actions.Append(RepoActions.Read).ToHashSet();
            var denied = actions.Where(a => !allowed.Contains(a)).ToList();
            if (denied.Count > 0) throw AppException.Forbidden("action_locked", "Tổ chức không cho vai trò tự tạo có các quyền này.", denied);
            return actions;
        }
        var t = templates[builtin];
        var set = actions.ToHashSet();
        foreach (var a in t.Locked) { if (t.Actions.Contains(a)) set.Add(a); else set.Remove(a); }
        return RepoActions.Every.Where(set.Contains).ToArray();
    }

    private static string CleanName(string? name)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 80) throw AppException.BadRequest("invalid_name", "Tên trống hoặc quá dài (tối đa 80 ký tự).");
        return n;
    }

    /// <summary>
    /// Members of the organization who have access to this repository on Git (read, write or admin), with their Git login.
    /// Nobody else is listed or can be given a role here: people with no relation to the repository stay invisible.
    /// When the Git server does not tell who has access, nobody is listed (fail closed).
    /// </summary>
    private static async Task<Dictionary<Guid, string>> RepoMembersAsync(RepoAuthorizer auth, RepoAccess a, AccessDbContext access)
    {
        if (a.Identity is null) return [];
        var people = await auth.HostFor(a.Server).ListCollaboratorsAsync(a.Server, a.Identity, a.Ref, default);
        if (people is null || people.Count == 0) return [];
        var orgMembers = await access.Memberships.AsNoTracking().Where(m => m.OrgId == a.Repo.OrgId).Select(m => m.UserId).ToListAsync();
        var ids = people.Keys.ToList();
        return await access.Identities.AsNoTracking()
            .Where(i => i.GitServerId == a.Server.Id && ids.Contains(i.GitUserId) && orgMembers.Contains(i.UserId))
            .ToDictionaryAsync(i => i.UserId, i => i.Login);
    }

    public static void MapRepoRoles(this IEndpointRouteBuilder app)
    {
        // The organization's templates of repository roles: everyone with roles.view sees them, only the owner changes them.
        app.MapGet("/v1/admin/project-roles", async (ProjectsDbContext db, ICurrentUser user, AccessPolicy policy) =>
        {
            await policy.RequireAsync(Permissions.RolesView);
            var templates = await TemplatesAsync(db, user.OrgId);
            return Ok(new
            {
                actions = RepoActions.Every, readLevel = RepoActions.ReadLevel, adminLevel = RepoActions.AdminLevel,
                actionGroups = RepoActions.EveryGroup.Select(g => new { group = g.Group, actions = g.Actions }),
                canEdit = await policy.HasAsync(Permissions.ProjectRoleTemplates),
                templates = Builtins.Select(b => new { builtin = b.Key, name = b.Name }).Append(new { builtin = "custom", name = "Vai trò tự tạo" })
                    .Select(b => new { b.builtin, b.name, actions = templates[b.builtin].Actions, locked = templates[b.builtin].Locked }),
            });
        });

        app.MapPut("/v1/admin/project-roles/{builtin}", async (string builtin, ProjectRoleTemplateRequest req, ProjectsDbContext db, ICurrentUser user, AccessPolicy policy, IClock clock, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.ProjectRoleTemplates);
            if (!Builtins.Any(b => b.Key == builtin) && builtin != "custom") throw AppException.BadRequest("invalid_role", "Vai trò không hợp lệ.");
            var actions = CleanActions(req.Actions);
            var locked = builtin == "custom" ? [] : (req.Locked ?? []).Where(RepoActions.Every.Contains).Distinct().ToArray();
            var row = await db.ProjectRoleTemplates.FirstOrDefaultAsync(t => t.OrgId == user.OrgId && t.Builtin == builtin);
            if (row is null) db.ProjectRoleTemplates.Add(row = new ProjectRoleTemplate { OrgId = user.OrgId, Builtin = builtin });
            var before = new { row.ActionsJson, row.LockedJson };
            row.ActionsJson = Json.Serialize(actions); row.LockedJson = Json.Serialize(locked); row.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            // Every repository of the organization follows it at once: locked actions of the built-in role, and custom roles
            // lose actions they may no longer hold.
            var templates = await TemplatesAsync(db, user.OrgId);
            var repoIds = await db.Repos.Where(r => r.OrgId == user.OrgId).Select(r => r.Id).ToListAsync();
            var roles = await db.RepoRoles.Where(r => repoIds.Contains(r.RepoId) && (builtin == "custom" ? r.Builtin == null : r.Builtin == builtin)).ToListAsync();
            var allowed = templates["custom"].Actions.Append(RepoActions.Read).ToHashSet();
            foreach (var r in roles)
            {
                var current = Json.Deserialize(r.ActionsJson, Array.Empty<string>());
                r.ActionsJson = Json.Serialize(builtin == "custom" ? current.Where(allowed.Contains).ToArray() : ApplyTemplate(current, builtin, templates));
            }
            await db.SaveChangesAsync();
            await audit.WriteAsync("project_role_template.updated", "project_role_template", builtin, new { before, actions, locked, repositories = repoIds.Count });
            return Ok(new { ok = true, roles = roles.Count });
        });

        var g = app.MapGroup("/v1/repos/{id:guid}");

        // What the current user may do here and why (any reader); the full setup only for those who manage roles.
        g.MapGet("/access-control", async (Guid id, RepoAuthorizer auth, ProjectsDbContext db, AccessDbContext access, IClock clock) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var me = new { actions = a.Actions(), source = a.Source, gitPermission = a.GitPermission, ceiling = RepoActions.All.Where(RepoActions.Ceiling(a.GitPermission).Contains) };
            if (!a.Actions().Contains(RepoActions.ManageRoles)) return Ok(new { me, canManage = false });
            await EnsureBuiltinsAsync(db, id, a.Repo.OrgId, clock);
            var templates = await TemplatesAsync(db, a.Repo.OrgId);
            var roles = await db.RepoRoles.AsNoTracking().Where(r => r.RepoId == id).OrderBy(r => r.Builtin == null).ThenBy(r => r.CreatedAt).ToListAsync();
            var groups = await db.RepoGroups.AsNoTracking().Where(x => x.RepoId == id).OrderBy(x => x.Name).ToListAsync();
            var assignments = await db.RoleAssignments.AsNoTracking().Where(x => x.RepoId == id).ToListAsync();
            var logins = await RepoMembersAsync(auth, a, access);
            var memberIds = logins.Keys.ToList();
            var users = await access.Users.AsNoTracking().Where(u => memberIds.Contains(u.Id)).ToListAsync();
            return Ok(new
            {
                me, canManage = true, actions = RepoActions.Every, readLevel = RepoActions.ReadLevel, adminLevel = RepoActions.AdminLevel,
                actionGroups = RepoActions.EveryGroup.Select(g => new { group = g.Group, actions = g.Actions }),
                customAllowed = templates["custom"].Actions,
                roles = roles.Select(r => new
                {
                    r.Id, r.Name, r.Description, r.Builtin, actions = Json.Deserialize(r.ActionsJson, Array.Empty<string>()), assigned = assignments.Count(x => x.RoleId == r.Id),
                    locked = r.Builtin is null ? [] : templates[r.Builtin].Locked,
                }),
                groups = groups.Select(x => new { x.Id, x.Name, members = Json.Deserialize(x.MembersJson, new List<Guid>()).Where(logins.ContainsKey) }),
                assignments = assignments.Where(x => x.SubjectKind != "user" || logins.ContainsKey(x.SubjectId)).Select(x => new { x.SubjectKind, x.SubjectId, x.RoleId }),
                members = users.OrderBy(u => u.DisplayName).Select(u => new { u.Id, u.DisplayName, login = logins.GetValueOrDefault(u.Id) }),
            });
        });

        g.MapPost("/roles", async (Guid id, RoleRequest req, RepoAuthorizer auth, ProjectsDbContext db, IClock clock, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.ManageRoles);
            var actions = ApplyTemplate(CleanActions(req.Actions), null, await TemplatesAsync(db, a.Repo.OrgId));
            var role = new RepoRole { Id = Guid.NewGuid(), RepoId = id, Name = CleanName(req.Name), Description = req.Description?.Trim(), ActionsJson = Json.Serialize(actions), CreatedAt = clock.UtcNow };
            if (await db.RepoRoles.AnyAsync(r => r.RepoId == id && r.Name == role.Name)) throw AppException.Conflict("name_taken", "Đã có vai trò cùng tên.");
            db.RepoRoles.Add(role);
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_role.created", "repo_role", role.Id.ToString(), new { role.Name, actions = role.ActionsJson }, id);
            return Ok(new { role.Id });
        });

        g.MapPut("/roles/{roleId:guid}", async (Guid id, Guid roleId, RoleRequest req, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.ManageRoles);
            var role = await db.RepoRoles.FirstOrDefaultAsync(r => r.Id == roleId && r.RepoId == id) ?? throw AppException.NotFoundOrForbidden("vai trò");
            var before = new { role.Name, actions = role.ActionsJson };
            role.Name = CleanName(req.Name ?? role.Name); role.Description = req.Description?.Trim() ?? role.Description;
            if (req.Actions is not null) role.ActionsJson = Json.Serialize(ApplyTemplate(CleanActions(req.Actions), role.Builtin, await TemplatesAsync(db, a.Repo.OrgId)));
            if (await db.RepoRoles.AnyAsync(r => r.RepoId == id && r.Name == role.Name && r.Id != roleId)) throw AppException.Conflict("name_taken", "Đã có vai trò cùng tên.");
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_role.updated", "repo_role", roleId.ToString(), new { before, after = new { role.Name, actions = role.ActionsJson } }, id);
            return Ok(new { ok = true });
        });

        g.MapDelete("/roles/{roleId:guid}", async (Guid id, Guid roleId, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.ManageRoles);
            var role = await db.RepoRoles.FirstOrDefaultAsync(r => r.Id == roleId && r.RepoId == id) ?? throw AppException.NotFoundOrForbidden("vai trò");
            if (role.Builtin is not null) throw AppException.Conflict("builtin_role", "Không xóa được vai trò có sẵn; có thể sửa quyền của nó.");
            db.RoleAssignments.RemoveRange(db.RoleAssignments.Where(x => x.RoleId == roleId));
            db.RepoRoles.Remove(role);
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_role.deleted", "repo_role", roleId.ToString(), new { role.Name }, id);
            return Ok(new { ok = true });
        });

        g.MapPost("/groups", async (Guid id, GroupRequest req, RepoAuthorizer auth, ProjectsDbContext db, AccessDbContext access, IClock clock, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.ManageRoles);
            var members = await ValidMembers(auth, a, access, req.Members);
            var group = new RepoGroup { Id = Guid.NewGuid(), RepoId = id, Name = CleanName(req.Name), MembersJson = Json.Serialize(members), CreatedAt = clock.UtcNow };
            if (await db.RepoGroups.AnyAsync(x => x.RepoId == id && x.Name == group.Name)) throw AppException.Conflict("name_taken", "Đã có nhóm cùng tên.");
            db.RepoGroups.Add(group);
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_group.created", "repo_group", group.Id.ToString(), new { group.Name, members }, id);
            return Ok(new { group.Id });
        });

        g.MapPut("/groups/{groupId:guid}", async (Guid id, Guid groupId, GroupRequest req, RepoAuthorizer auth, ProjectsDbContext db, AccessDbContext access, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.ManageRoles);
            var group = await db.RepoGroups.FirstOrDefaultAsync(x => x.Id == groupId && x.RepoId == id) ?? throw AppException.NotFoundOrForbidden("nhóm");
            group.Name = CleanName(req.Name ?? group.Name);
            if (req.Members is not null) group.MembersJson = Json.Serialize(await ValidMembers(auth, a, access, req.Members));
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_group.updated", "repo_group", groupId.ToString(), new { group.Name, members = group.MembersJson }, id);
            return Ok(new { ok = true });
        });

        g.MapDelete("/groups/{groupId:guid}", async (Guid id, Guid groupId, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.ManageRoles);
            var group = await db.RepoGroups.FirstOrDefaultAsync(x => x.Id == groupId && x.RepoId == id) ?? throw AppException.NotFoundOrForbidden("nhóm");
            db.RoleAssignments.RemoveRange(db.RoleAssignments.Where(x => x.SubjectKind == "group" && x.SubjectId == groupId));
            db.RepoGroups.Remove(group);
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_group.deleted", "repo_group", groupId.ToString(), new { group.Name }, id);
            return Ok(new { ok = true });
        });

        // Replaces who has which role in this repository.
        g.MapPut("/assignments", async (Guid id, AssignmentsRequest req, RepoAuthorizer auth, ProjectsDbContext db, AccessDbContext access, ICurrentUser user, IClock clock, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.ManageRoles);
            var items = (req.Items ?? []).Distinct().ToList();
            if (items.Count > 500) throw AppException.BadRequest("too_many", "Tối đa 500 phân quyền.");
            var roleIds = (await db.RepoRoles.Where(r => r.RepoId == id).Select(r => r.Id).ToListAsync()).ToHashSet();
            var groupIds = (await db.RepoGroups.Where(x => x.RepoId == id).Select(x => x.Id).ToListAsync()).ToHashSet();
            var members = (await RepoMembersAsync(auth, a, access)).Keys.ToHashSet();
            foreach (var i in items)
            {
                if (!roleIds.Contains(i.RoleId)) throw AppException.BadRequest("unknown_role", "Vai trò không thuộc repository này.");
                var ok = i.SubjectKind switch { "user" => members.Contains(i.SubjectId), "group" => groupIds.Contains(i.SubjectId), _ => false };
                if (!ok) throw AppException.BadRequest("unknown_subject", "Người hoặc nhóm không hợp lệ.");
            }
            var before = await db.RoleAssignments.Where(x => x.RepoId == id).ToListAsync();
            db.RoleAssignments.RemoveRange(before);
            db.RoleAssignments.AddRange(items.Select(i => new RepoRoleAssignment { Id = Guid.NewGuid(), RepoId = id, RoleId = i.RoleId, SubjectKind = i.SubjectKind, SubjectId = i.SubjectId, CreatedBy = user.UserId, CreatedAt = clock.UtcNow }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("repo_roles.assigned", "repository", id.ToString(), new { before = before.Select(x => new { x.SubjectKind, x.SubjectId, x.RoleId }), after = items }, id);
            return Ok(new { count = items.Count });
        });
    }

    private static async Task<List<Guid>> ValidMembers(RepoAuthorizer auth, RepoAccess a, AccessDbContext access, Guid[]? ids)
    {
        var list = (ids ?? []).Distinct().ToList();
        var members = await RepoMembersAsync(auth, a, access);
        if (list.Any(x => !members.ContainsKey(x))) throw AppException.BadRequest("unknown_member", "Có người không có quyền trên Git với repository này.");
        return list;
    }
}
