using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;

namespace PrQuality.Api;

public sealed record AgentUpdateRequest(string Name, string Avatar, string? Description, string? Persona, Guid? ProviderId, string? Model, bool Enabled, Guid? GroupId);
public sealed record AgentPresetRequest(Guid ProviderId, string Preset);
public sealed record AgentGroupRequest(string Name, string? Description, int Sort = 0);
public sealed record SkillRequest(string Name, string Kind, string? Description, string Content, string? Note, string[]? Roles);
public sealed record SkillRestoreRequest(int Version);
public sealed record SkillMandatoryRequest(bool Mandatory);
public sealed record AgentSkillsRequest(Guid[] SkillIds);
public sealed record ProjectSkillOffRequest(string Role, Guid SkillId, bool Off);

/// <summary>
/// Agents and skills in the staff portal. Each part of an agent has its own permission (profile, persona, model, on/off, groups);
/// skills are versioned and every edit is kept. What an agent may read and do, its core instructions and its output format stay in code
/// and are shown read-only.
/// </summary>
public static class AgentEndpoints
{
    private static object Ok(object? data) => new { data };

    private static readonly Regex DataUrl = new(@"^data:image/(png|jpeg|webp|gif);base64,[A-Za-z0-9+/=]+$", RegexOptions.Compiled);

    public static void MapAgents(this IEndpointRouteBuilder app)
    {
        // Names and avatars of the agents, for everyone signed in (trace panels, chat).
        app.MapGet("/v1/agents", async (AiDbContext db, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await AgentProfiles.EnsureAsync(db, user.OrgId, clock.UtcNow, ct);
            var list = await db.Agents.AsNoTracking().Where(a => a.OrgId == user.OrgId).ToListAsync(ct);
            return Ok(list.Select(a => new { a.Role, a.Name, a.Avatar, a.Enabled }));
        });

        var a = app.MapGroup("/v1/admin");

        a.MapGet("/agents", async (AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsView, ct);
            await AgentProfiles.EnsureAsync(db, user.OrgId, clock.UtcNow, ct);
            var mine = await policy.PermissionsAsync(ct);
            var agents = await db.Agents.AsNoTracking().Where(x => x.OrgId == user.OrgId).ToListAsync(ct);
            var groups = await db.AgentGroups.AsNoTracking().Where(x => x.OrgId == user.OrgId).OrderBy(x => x.Sort).ThenBy(x => x.Name).ToListAsync(ct);
            var providers = await db.Providers.AsNoTracking().Where(x => x.OrgId == user.OrgId).OrderBy(x => x.Priority).ToListAsync(ct);
            var links = await db.AgentSkills.AsNoTracking().Where(x => x.OrgId == user.OrgId && x.RepoId == null).OrderBy(x => x.Sort).ToListAsync(ct);
            var skills = mine.Contains(Permissions.SkillsView)
                ? await db.Skills.AsNoTracking().Where(x => x.OrgId == user.OrgId && x.RepoId == null && !x.Archived).ToDictionaryAsync(x => x.Id, ct)
                : [];
            var since = clock.UtcNow.AddDays(-30);
            var usage = await db.AgentRuns.AsNoTracking().Where(r => r.OrgId == user.OrgId && r.CreatedAt >= since && r.Status == "Succeeded")
                .GroupBy(r => r.Role).Select(g => new { role = g.Key, calls = g.Count(), cost = g.Sum(x => x.CostUsd) }).ToDictionaryAsync(x => x.role, ct);
            return Ok(new
            {
                agents = AgentRole.All.Select(role =>
                {
                    var p = agents.FirstOrDefault(x => x.Role == role.Name);
                    var provider = providers.FirstOrDefault(x => x.Id == p?.ProviderId) ?? providers.FirstOrDefault(x => x.Enabled && role.DataClasses.All(Json.Deserialize(x.DataClassesJson, Array.Empty<string>()).Contains));
                    return new
                    {
                        role = role.Name, name = p?.Name ?? role.Name, avatar = p?.Avatar ?? "preset:robot", description = p?.Description, persona = p?.Persona,
                        providerId = p?.ProviderId, model = p?.Model, enabled = p?.Enabled ?? true, groupId = p?.GroupId,
                        // What the agent will use right now: its own choice, else the first allowed provider and its default model.
                        effective = provider is null ? null : new { providerId = provider.Id, providerName = provider.Name, model = provider.Id == p?.ProviderId && !string.IsNullOrWhiteSpace(p?.Model) ? p!.Model : provider.DefaultModel },
                        locked = new
                        {
                            role.PromptVersion, role.DataClasses, role.Tools, role.MaxTokens, role.MaxToolCalls, timeoutSeconds = role.Timeout.TotalSeconds,
                            outputContract = AgentContracts.For(role.Name),
                        },
                        skills = links.Where(l => l.Role == role.Name && skills.ContainsKey(l.SkillId)).Select(l => skills[l.SkillId]).Select(s => new { s.Id, s.Name, s.Kind, s.CurrentVersion, s.Mandatory }),
                        usage = usage.TryGetValue(role.Name, out var u) ? new { u.calls, costUsd = mine.Contains(Permissions.CostsView) ? u.cost : (decimal?)null } : null,
                    };
                }),
                groups = groups.Select(g => new { g.Id, g.Name, g.Description, g.Sort }),
                providers = providers.Select(p => new { p.Id, p.Name, p.Kind, p.DefaultModel, p.Enabled, dataClasses = Json.Deserialize(p.DataClassesJson, Array.Empty<string>()) }),
                models = ModelCatalog.Models,
                presets = ModelCatalog.Presets,
                avatarPresets = AgentProfiles.AvatarPresets,
                demoMonth = ModelCatalog.DemoMonth,
                can = new
                {
                    profile = mine.Contains(Permissions.AgentsProfile), persona = mine.Contains(Permissions.AgentsPersona), model = mine.Contains(Permissions.AgentsModel),
                    toggle = mine.Contains(Permissions.AgentsToggle), groups = mine.Contains(Permissions.AgentsGroups),
                    skillsView = mine.Contains(Permissions.SkillsView), skillsAttach = mine.Contains(Permissions.SkillsAttach),
                },
            });
        });

        a.MapPut("/agents/{role}", async (string role, AgentUpdateRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsView, ct);
            var def = AgentRole.All.FirstOrDefault(r => r.Name == role) ?? throw AppException.NotFoundOrForbidden("agent");
            await AgentProfiles.EnsureAsync(db, user.OrgId, clock.UtcNow, ct);
            var p = await db.Agents.FirstAsync(x => x.OrgId == user.OrgId && x.Role == role, ct);
            var before = new { p.Name, avatar = Short(p.Avatar), p.Description, p.Persona, p.ProviderId, p.Model, p.Enabled, p.GroupId };
            var name = (req.Name ?? "").Trim();
            var description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
            var persona = string.IsNullOrWhiteSpace(req.Persona) ? null : req.Persona.Trim();
            var model = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model.Trim();

            // Each part needs its own permission; parts that did not change need none.
            if (name != p.Name || req.Avatar != p.Avatar || description != p.Description)
            {
                await policy.RequireAsync(Permissions.AgentsProfile, ct);
                if (name.Length is 0 or > 80) throw AppException.BadRequest("invalid_name", "Tên agent từ 1 đến 80 ký tự.");
                if (description?.Length > 500) throw AppException.BadRequest("invalid_description", "Mô tả tối đa 500 ký tự.");
                if (!ValidAvatar(req.Avatar)) throw AppException.BadRequest("invalid_avatar", $"Ảnh đại diện phải là ảnh có sẵn hoặc ảnh PNG/JPEG/WebP/GIF dưới {AgentProfiles.MaxAvatarBytes / 1000} KB.");
            }
            if (persona != p.Persona)
            {
                await policy.RequireAsync(Permissions.AgentsPersona, ct);
                if (persona?.Length > AgentProfiles.MaxPersona) throw AppException.BadRequest("invalid_persona", $"Tính cách tối đa {AgentProfiles.MaxPersona} ký tự.");
            }
            if (req.ProviderId != p.ProviderId || model != p.Model)
            {
                await policy.RequireAsync(Permissions.AgentsModel, ct);
                if (req.ProviderId is { } pid)
                {
                    var provider = await db.Providers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == pid && x.OrgId == user.OrgId, ct)
                        ?? throw AppException.BadRequest("unknown_provider", "Không tìm thấy nhà cung cấp AI này.");
                    var allowed = Json.Deserialize(provider.DataClassesJson, Array.Empty<string>());
                    if (!def.DataClasses.All(allowed.Contains))
                        throw AppException.BadRequest("provider_not_allowed", $"Nhà cung cấp {provider.Name} chưa được phép nhận dữ liệu agent này cần.", def.DataClasses.Except(allowed).ToArray());
                    if (model is null) throw AppException.BadRequest("invalid_model", "Chọn model cho agent.");
                    if (ModelCatalog.Find(model) is { } m && provider.Kind != "fixture" && m.Kind != provider.Kind)
                        throw AppException.BadRequest("model_kind_mismatch", $"Model {model} không thuộc nhà cung cấp {provider.Name}.");
                }
                else model = null;
            }
            if (req.Enabled != p.Enabled) await policy.RequireAsync(Permissions.AgentsToggle, ct);
            if (req.GroupId != p.GroupId)
            {
                await policy.RequireAsync(Permissions.AgentsGroups, ct);
                if (req.GroupId is { } gid && !await db.AgentGroups.AnyAsync(g => g.Id == gid && g.OrgId == user.OrgId, ct))
                    throw AppException.BadRequest("unknown_group", "Không tìm thấy nhóm này.");
            }

            p.Name = name; p.Avatar = req.Avatar; p.Description = description; p.Persona = persona;
            p.ProviderId = req.ProviderId; p.Model = model; p.Enabled = req.Enabled; p.GroupId = req.GroupId; p.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent.updated", "agent", role, new { before, after = new { p.Name, avatar = Short(p.Avatar), p.Description, p.Persona, p.ProviderId, p.Model, p.Enabled, p.GroupId } });
            return Ok(new { role });
        });

        // One click: the models of a preset for every agent, on one provider (the old per-task presets of the providers page).
        a.MapPost("/agents/preset", async (AgentPresetRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsModel, ct);
            var provider = await db.Providers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == req.ProviderId && x.OrgId == user.OrgId, ct)
                ?? throw AppException.BadRequest("unknown_provider", "Không tìm thấy nhà cung cấp AI này.");
            var kind = provider.Kind == "fixture" ? "anthropic" : provider.Kind;
            var preset = ModelCatalog.Presets.FirstOrDefault(x => x.Id == req.Preset && x.Kind == kind)
                ?? throw AppException.BadRequest("unknown_preset", "Không có bộ model này cho nhà cung cấp đã chọn.");
            await AgentProfiles.EnsureAsync(db, user.OrgId, clock.UtcNow, ct);
            var allowed = Json.Deserialize(provider.DataClassesJson, Array.Empty<string>());
            var skipped = new List<string>();
            foreach (var p in await db.Agents.Where(x => x.OrgId == user.OrgId).ToListAsync(ct))
            {
                var def = AgentRole.All.FirstOrDefault(r => r.Name == p.Role);
                if (def is null || !def.DataClasses.All(allowed.Contains)) { skipped.Add(p.Role); continue; }
                p.ProviderId = provider.Id; p.Model = preset.TaskModels.GetValueOrDefault(p.Role, preset.DefaultModel); p.UpdatedAt = clock.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent.preset_applied", "ai_provider", provider.Id.ToString(), new { req.Preset, skipped });
            return Ok(new { skipped });
        });

        a.MapPost("/agent-groups", async (AgentGroupRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsGroups, ct);
            var g = new AgentGroup { Id = Guid.NewGuid(), OrgId = user.OrgId, Name = GroupName(req.Name), Description = Clean(req.Description, 500), Sort = req.Sort };
            db.AgentGroups.Add(g);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent_group.created", "agent_group", g.Id.ToString(), new { g.Name });
            return Ok(new { g.Id });
        });

        a.MapPut("/agent-groups/{id:guid}", async (Guid id, AgentGroupRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsGroups, ct);
            var g = await db.AgentGroups.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("nhóm");
            var before = new { g.Name, g.Description, g.Sort };
            g.Name = GroupName(req.Name); g.Description = Clean(req.Description, 500); g.Sort = req.Sort;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent_group.updated", "agent_group", g.Id.ToString(), new { before, after = new { g.Name, g.Description, g.Sort } });
            return Ok(new { g.Id });
        });

        a.MapDelete("/agent-groups/{id:guid}", async (Guid id, AiDbContext db, AccessPolicy policy, ICurrentUser user, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.AgentsGroups, ct);
            var g = await db.AgentGroups.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId, ct) ?? throw AppException.NotFoundOrForbidden("nhóm");
            foreach (var p in await db.Agents.Where(x => x.OrgId == user.OrgId && x.GroupId == id).ToListAsync(ct)) p.GroupId = null;
            db.AgentGroups.Remove(g);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent_group.deleted", "agent_group", id.ToString(), new { g.Name });
            return Ok(new { id });
        });

        // ---- Skills of the organization (project skills are under /v1/repos/{id}/skills) ----

        a.MapGet("/skills", async (AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsView, ct);
            await AgentProfiles.EnsureAsync(db, user.OrgId, clock.UtcNow, ct);
            var mine = await policy.PermissionsAsync(ct);
            return Ok(new
            {
                skills = await SkillsAsync(db, user.OrgId, null, ct),
                kinds = AgentProfiles.SkillKinds,
                roles = AgentRole.All.Select(r => r.Name),
                can = new
                {
                    create = mine.Contains(Permissions.SkillsCreate), edit = mine.Contains(Permissions.SkillsEdit), delete = mine.Contains(Permissions.SkillsDelete),
                    attach = mine.Contains(Permissions.SkillsAttach), restore = mine.Contains(Permissions.SkillsRestore), mandatory = mine.Contains(Permissions.SkillsMandatory),
                },
            });
        });

        a.MapGet("/skills/{id:guid}/versions", async (Guid id, AiDbContext db, AccessPolicy policy, ICurrentUser user, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsView, ct);
            var s = await db.Skills.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId && x.RepoId == null, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var versions = await db.SkillVersions.AsNoTracking().Where(v => v.SkillId == id).OrderByDescending(v => v.Version).ToListAsync(ct);
            return Ok(new { s.CurrentVersion, versions = versions.Select(v => new { v.Version, v.Content, v.Note, v.AuthorName, v.CreatedAt }) });
        });

        a.MapPost("/skills", async (SkillRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsCreate, ct);
            if (req.Roles is { Length: > 0 }) await policy.RequireAsync(Permissions.SkillsAttach, ct);
            var s = await CreateSkillAsync(db, user, clock, req, null, ct);
            await audit.WriteAsync("skill.created", "skill", s.Id.ToString(), new { s.Name, s.Kind, roles = req.Roles });
            return Ok(new { s.Id });
        });

        a.MapPut("/skills/{id:guid}", async (Guid id, SkillRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsEdit, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId && x.RepoId == null && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var version = await UpdateSkillAsync(db, user, clock, s, req, ct);
            await audit.WriteAsync("skill.updated", "skill", s.Id.ToString(), new { s.Name, version, req.Note });
            return Ok(new { s.Id, version });
        });

        a.MapPost("/skills/{id:guid}/restore", async (Guid id, SkillRestoreRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsRestore, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId && x.RepoId == null && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var version = await RestoreSkillAsync(db, user, clock, s, req.Version, ct);
            await audit.WriteAsync("skill.restored", "skill", s.Id.ToString(), new { s.Name, from = req.Version, version });
            return Ok(new { s.Id, version });
        });

        a.MapPut("/skills/{id:guid}/mandatory", async (Guid id, SkillMandatoryRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsMandatory, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId && x.RepoId == null && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            s.Mandatory = req.Mandatory; s.UpdatedAt = clock.UtcNow;
            // A mandatory skill applies in every project again.
            if (req.Mandatory) db.ProjectSkillsOff.RemoveRange(await db.ProjectSkillsOff.Where(o => o.SkillId == id).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("skill.mandatory", "skill", s.Id.ToString(), new { s.Name, req.Mandatory });
            return Ok(new { s.Id, s.Mandatory });
        });

        a.MapDelete("/skills/{id:guid}", async (Guid id, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsDelete, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == id && x.OrgId == user.OrgId && x.RepoId == null && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            await ArchiveSkillAsync(db, clock, s, ct);
            await audit.WriteAsync("skill.deleted", "skill", s.Id.ToString(), new { s.Name });
            return Ok(new { s.Id });
        });

        // The organization's skills of one agent, in order.
        a.MapPut("/agents/{role}/skills", async (string role, AgentSkillsRequest req, AiDbContext db, AccessPolicy policy, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await policy.RequireAsync(Permissions.SkillsAttach, ct);
            if (AgentRole.All.All(r => r.Name != role)) throw AppException.NotFoundOrForbidden("agent");
            var ids = req.SkillIds.Distinct().ToList();
            var known = await db.Skills.AsNoTracking().Where(s => ids.Contains(s.Id) && s.OrgId == user.OrgId && s.RepoId == null && !s.Archived).Select(s => s.Id).ToListAsync(ct);
            if (known.Count != ids.Count) throw AppException.BadRequest("unknown_skill", "Có skill không tồn tại hoặc đã bị xoá.");
            var current = await db.AgentSkills.Where(l => l.OrgId == user.OrgId && l.Role == role && l.RepoId == null).ToListAsync(ct);
            db.AgentSkills.RemoveRange(current);
            db.AgentSkills.AddRange(ids.Select((sid, i) => new AgentSkill { Id = Guid.NewGuid(), OrgId = user.OrgId, Role = role, SkillId = sid, Sort = i }));
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("agent.skills_updated", "agent", role, new { before = current.OrderBy(l => l.Sort).Select(l => l.SkillId), after = ids });
            return Ok(new { role, skills = ids });
        });
    }

    /// <summary>
    /// Skills of one project: added to its agents only in this project. The organization's skills apply too; a project may switch off
    /// those that are not mandatory. Managing them is the repository action ai_skills (repository admins by default).
    /// </summary>
    public static void MapProjectSkills(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/repos/{id:guid}/skills");

        g.MapGet("", async (Guid id, RepoAuthorizer auth, AiDbContext db, ICurrentUser user, IClock clock, CancellationToken ct) =>
        {
            var access = await auth.RequireAsync(id, RepoAction.Read, ct);
            var orgId = access.Repo.OrgId;
            await AgentProfiles.EnsureAsync(db, orgId, clock.UtcNow, ct);
            var agents = await db.Agents.AsNoTracking().Where(a => a.OrgId == orgId).ToListAsync(ct);
            var links = await db.AgentSkills.AsNoTracking().Where(l => l.OrgId == orgId && (l.RepoId == null || l.RepoId == id)).OrderBy(l => l.Sort).ToListAsync(ct);
            var ids = links.Select(l => l.SkillId).Distinct().ToList();
            var skills = await db.Skills.AsNoTracking().Where(s => ids.Contains(s.Id) && !s.Archived).ToDictionaryAsync(s => s.Id, ct);
            var off = await db.ProjectSkillsOff.AsNoTracking().Where(o => o.RepoId == id).ToListAsync(ct);
            return Ok(new
            {
                skills = await SkillsAsync(db, orgId, id, ct),
                agents = AgentRole.All.Select(r =>
                {
                    var p = agents.FirstOrDefault(a => a.Role == r.Name);
                    return new
                    {
                        role = r.Name, name = p?.Name ?? r.Name, avatar = p?.Avatar ?? "preset:robot", enabled = p?.Enabled ?? true,
                        orgSkills = links.Where(l => l.Role == r.Name && l.RepoId == null && skills.ContainsKey(l.SkillId)).Select(l => skills[l.SkillId])
                            .Select(s => new { s.Id, s.Name, s.Kind, s.CurrentVersion, s.Mandatory, off = !s.Mandatory && off.Any(o => o.Role == r.Name && o.SkillId == s.Id) }),
                        projectSkills = links.Where(l => l.Role == r.Name && l.RepoId == id && skills.ContainsKey(l.SkillId)).Select(l => l.SkillId),
                    };
                }),
                kinds = AgentProfiles.SkillKinds,
                roles = AgentRole.All.Select(r => r.Name),
                canManage = access.Actions().Contains(RepoActions.AiSkills),
            });
        });

        g.MapGet("/{sid:guid}/versions", async (Guid id, Guid sid, RepoAuthorizer auth, AiDbContext db, CancellationToken ct) =>
        {
            await auth.RequireAsync(id, RepoAction.Read, ct);
            var s = await db.Skills.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid && x.RepoId == id, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var versions = await db.SkillVersions.AsNoTracking().Where(v => v.SkillId == sid).OrderByDescending(v => v.Version).ToListAsync(ct);
            return Ok(new { s.CurrentVersion, versions = versions.Select(v => new { v.Version, v.Content, v.Note, v.AuthorName, v.CreatedAt }) });
        });

        g.MapPost("", async (Guid id, SkillRequest req, RepoAuthorizer auth, AiDbContext db, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await auth.RequireAsync(id, RepoAction.AiSkills, ct);
            var s = await CreateSkillAsync(db, user, clock, req, id, ct);
            await audit.WriteAsync("project_skill.created", "skill", s.Id.ToString(), new { repoId = id, s.Name, s.Kind, roles = req.Roles });
            return Ok(new { s.Id });
        });

        g.MapPut("/{sid:guid}", async (Guid id, Guid sid, SkillRequest req, RepoAuthorizer auth, AiDbContext db, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await auth.RequireAsync(id, RepoAction.AiSkills, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == sid && x.RepoId == id && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var version = await UpdateSkillAsync(db, user, clock, s, req, ct);
            if (req.Roles is { } roles)
            {
                if (roles.Any(r => AgentRole.All.All(x => x.Name != r))) throw AppException.BadRequest("unknown_agent", "Có agent không tồn tại.");
                db.AgentSkills.RemoveRange(await db.AgentSkills.Where(l => l.SkillId == sid && l.RepoId == id).ToListAsync(ct));
                db.AgentSkills.AddRange(roles.Distinct().Select(r => new AgentSkill { Id = Guid.NewGuid(), OrgId = s.OrgId, Role = r, SkillId = sid, RepoId = id, Sort = 100 }));
                await db.SaveChangesAsync(ct);
            }
            await audit.WriteAsync("project_skill.updated", "skill", s.Id.ToString(), new { repoId = id, s.Name, version, req.Note, roles = req.Roles });
            return Ok(new { s.Id, version });
        });

        g.MapPost("/{sid:guid}/restore", async (Guid id, Guid sid, SkillRestoreRequest req, RepoAuthorizer auth, AiDbContext db, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await auth.RequireAsync(id, RepoAction.AiSkills, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == sid && x.RepoId == id && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            var version = await RestoreSkillAsync(db, user, clock, s, req.Version, ct);
            await audit.WriteAsync("project_skill.restored", "skill", s.Id.ToString(), new { repoId = id, from = req.Version, version });
            return Ok(new { s.Id, version });
        });

        g.MapDelete("/{sid:guid}", async (Guid id, Guid sid, RepoAuthorizer auth, AiDbContext db, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            await auth.RequireAsync(id, RepoAction.AiSkills, ct);
            var s = await db.Skills.FirstOrDefaultAsync(x => x.Id == sid && x.RepoId == id && !x.Archived, ct) ?? throw AppException.NotFoundOrForbidden("skill");
            await ArchiveSkillAsync(db, clock, s, ct);
            await audit.WriteAsync("project_skill.deleted", "skill", s.Id.ToString(), new { repoId = id, s.Name });
            return Ok(new { s.Id });
        });

        // Switch an organization skill off (or on again) for one agent in this project; mandatory skills stay on.
        g.MapPut("/off", async (Guid id, ProjectSkillOffRequest req, RepoAuthorizer auth, AiDbContext db, IAuditSink audit, CancellationToken ct) =>
        {
            var access = await auth.RequireAsync(id, RepoAction.AiSkills, ct);
            var s = await db.Skills.AsNoTracking().FirstOrDefaultAsync(x => x.Id == req.SkillId && x.OrgId == access.Repo.OrgId && x.RepoId == null && !x.Archived, ct)
                ?? throw AppException.NotFoundOrForbidden("skill");
            if (s.Mandatory) throw AppException.Conflict("skill_mandatory", "Skill này là bắt buộc của tổ chức, dự án không tắt được.");
            var row = await db.ProjectSkillsOff.FirstOrDefaultAsync(o => o.RepoId == id && o.Role == req.Role && o.SkillId == req.SkillId, ct);
            if (req.Off && row is null) db.ProjectSkillsOff.Add(new ProjectSkillOff { RepoId = id, Role = req.Role, SkillId = req.SkillId, OrgId = access.Repo.OrgId });
            if (!req.Off && row is not null) db.ProjectSkillsOff.Remove(row);
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync("project_skill.org_skill_toggled", "skill", s.Id.ToString(), new { repoId = id, req.Role, req.Off });
            return Ok(new { req.Role, req.SkillId, req.Off });
        });
    }

    // ---- Shared with project skills ----

    public static async Task<IEnumerable<object>> SkillsAsync(AiDbContext db, Guid orgId, Guid? repoId, CancellationToken ct)
    {
        var skills = await db.Skills.AsNoTracking().Where(x => x.OrgId == orgId && x.RepoId == repoId && !x.Archived).OrderBy(x => x.Name).ToListAsync(ct);
        var ids = skills.Select(s => s.Id).ToList();
        var links = await db.AgentSkills.AsNoTracking().Where(l => ids.Contains(l.SkillId)).ToListAsync(ct);
        var current = await db.SkillVersions.AsNoTracking().Where(v => ids.Contains(v.SkillId)).ToListAsync(ct);
        return skills.Select(s =>
        {
            var v = current.FirstOrDefault(x => x.SkillId == s.Id && x.Version == s.CurrentVersion);
            return (object)new
            {
                s.Id, s.Name, s.Kind, s.Description, s.CurrentVersion, s.Mandatory, s.Builtin, s.UpdatedAt,
                content = v?.Content ?? "", authorName = v?.AuthorName, versions = current.Count(x => x.SkillId == s.Id),
                roles = links.Where(l => l.SkillId == s.Id).Select(l => l.Role).Distinct(),
            };
        });
    }

    public static async Task<Skill> CreateSkillAsync(AiDbContext db, ICurrentUser user, IClock clock, SkillRequest req, Guid? repoId, CancellationToken ct)
    {
        Validate(req);
        var roles = (req.Roles ?? []).Distinct().ToArray();
        if (roles.Any(r => AgentRole.All.All(x => x.Name != r))) throw AppException.BadRequest("unknown_agent", "Có agent không tồn tại.");
        var now = clock.UtcNow;
        var s = new Skill { Id = Guid.NewGuid(), OrgId = user.OrgId, RepoId = repoId, Kind = req.Kind, Name = req.Name.Trim(), Description = Clean(req.Description, 500), CurrentVersion = 1, CreatedAt = now, UpdatedAt = now };
        db.Skills.Add(s);
        db.SkillVersions.Add(new SkillVersion { SkillId = s.Id, Version = 1, Content = req.Content.Trim(), Note = Clean(req.Note, 300), AuthorId = user.UserId, AuthorName = user.DisplayName, CreatedAt = now });
        var sort = await db.AgentSkills.Where(l => l.OrgId == user.OrgId && l.RepoId == repoId).Select(l => (int?)l.Sort).MaxAsync(ct) ?? 0;
        db.AgentSkills.AddRange(roles.Select(r => new AgentSkill { Id = Guid.NewGuid(), OrgId = user.OrgId, Role = r, SkillId = s.Id, RepoId = repoId, Sort = sort + 1 }));
        await db.SaveChangesAsync(ct);
        return s;
    }

    /// <summary>Saves name, kind and description; new content becomes a new version (the old one is kept). Returns the current version.</summary>
    public static async Task<int> UpdateSkillAsync(AiDbContext db, ICurrentUser user, IClock clock, Skill s, SkillRequest req, CancellationToken ct)
    {
        Validate(req);
        var now = clock.UtcNow;
        var current = await db.SkillVersions.AsNoTracking().FirstOrDefaultAsync(v => v.SkillId == s.Id && v.Version == s.CurrentVersion, ct);
        s.Name = req.Name.Trim(); s.Kind = req.Kind; s.Description = Clean(req.Description, 500); s.UpdatedAt = now;
        if (current?.Content != req.Content.Trim())
        {
            var next = await db.SkillVersions.Where(v => v.SkillId == s.Id).MaxAsync(v => (int?)v.Version, ct) ?? 0;
            db.SkillVersions.Add(new SkillVersion { SkillId = s.Id, Version = next + 1, Content = req.Content.Trim(), Note = Clean(req.Note, 300), AuthorId = user.UserId, AuthorName = user.DisplayName, CreatedAt = now });
            s.CurrentVersion = next + 1;
        }
        await db.SaveChangesAsync(ct);
        return s.CurrentVersion;
    }

    /// <summary>Makes an older version current again, as a new version (history is never rewritten).</summary>
    public static async Task<int> RestoreSkillAsync(AiDbContext db, ICurrentUser user, IClock clock, Skill s, int version, CancellationToken ct)
    {
        var old = await db.SkillVersions.AsNoTracking().FirstOrDefaultAsync(v => v.SkillId == s.Id && v.Version == version, ct)
            ?? throw AppException.BadRequest("unknown_version", "Không có phiên bản này.");
        if (version == s.CurrentVersion) return s.CurrentVersion;
        var next = await db.SkillVersions.Where(v => v.SkillId == s.Id).MaxAsync(v => v.Version, ct) + 1;
        db.SkillVersions.Add(new SkillVersion { SkillId = s.Id, Version = next, Content = old.Content, Note = $"Khôi phục từ phiên bản {version}", AuthorId = user.UserId, AuthorName = user.DisplayName, CreatedAt = clock.UtcNow });
        s.CurrentVersion = next; s.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        return next;
    }

    /// <summary>Removes a skill from use; its versions stay for the audit trail. The app's default skills can only be detached.</summary>
    public static async Task ArchiveSkillAsync(AiDbContext db, IClock clock, Skill s, CancellationToken ct)
    {
        if (s.Builtin is not null) throw AppException.Conflict("builtin_skill", "Skill mặc định của ứng dụng không xoá được; hãy gỡ nó khỏi agent hoặc sửa nội dung.");
        s.Archived = true; s.UpdatedAt = clock.UtcNow;
        db.AgentSkills.RemoveRange(await db.AgentSkills.Where(l => l.SkillId == s.Id).ToListAsync(ct));
        db.ProjectSkillsOff.RemoveRange(await db.ProjectSkillsOff.Where(o => o.SkillId == s.Id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    private static void Validate(SkillRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Trim().Length > 80) throw AppException.BadRequest("invalid_name", "Tên skill từ 1 đến 80 ký tự.");
        if (!AgentProfiles.SkillKinds.Contains(req.Kind)) throw AppException.BadRequest("invalid_kind", "Loại skill không hợp lệ.");
        if (string.IsNullOrWhiteSpace(req.Content) || req.Content.Length > AgentProfiles.MaxSkill)
            throw AppException.BadRequest("invalid_content", $"Nội dung skill từ 1 đến {AgentProfiles.MaxSkill} ký tự.");
    }

    private static bool ValidAvatar(string? avatar) =>
        avatar is not null && (avatar.StartsWith("preset:") ? AgentProfiles.AvatarPresets.Contains(avatar[7..]) :
            DataUrl.IsMatch(avatar) && avatar.Length - avatar.IndexOf(',') - 1 <= AgentProfiles.MaxAvatarBytes * 4 / 3 + 4);

    private static string Short(string avatar) => avatar.StartsWith("preset:") ? avatar : "upload";
    private static string GroupName(string? name) => string.IsNullOrWhiteSpace(name) || name.Trim().Length > 80 ? throw AppException.BadRequest("invalid_name", "Tên nhóm từ 1 đến 80 ký tự.") : name.Trim();
    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();
}

/// <summary>The answer formats each agent must follow (locked in code, shown read-only on the agents page).</summary>
public static class AgentContracts
{
    private static readonly Dictionary<string, (string Name, Func<System.Text.Json.Nodes.JsonObject> Schema)[]> Map = new()
    {
        [AgentRole.PrReader.Name] = [C<PrQuality.Review.ReaderAnswer>()],
        [AgentRole.Reviewer.Name] = [C<PrQuality.Review.ReviewAnswer>()],
        [AgentRole.VerificationPlanner.Name] = [C<PrQuality.Review.PlannerAnswer>()],
        [AgentRole.Explainer.Name] = [C<PrQuality.Review.AgentAnswerHandler.AnswerDetails>(), C<PrQuality.Review.FindingDiagramAnswer>(), C<PrQuality.Review.SolutionDiagramAnswer>(), C<PrQuality.Fixes.CheckAskAnswer>()],
        [AgentRole.FixProposer.Name] = [C<PrQuality.Fixes.FixProposalAnswer>(), C<PrQuality.Execution.ChatTail>()],
        [AgentRole.ProjectMapper.Name] = [C<PrQuality.Projects.MapContent>()],
        [AgentRole.RunboxEnv.Name] = [C<PrQuality.Execution.EnvProposalAnswer>(), C<PrQuality.Execution.EnvCause>(), C<PrQuality.Execution.EnvPatchAnswer>(), C<PrQuality.Execution.GuideAnswer>(), C<PrQuality.Execution.RetryAdvice>()],
        [AgentRole.SecurityReviewer.Name] = [C<PrQuality.Review.SecurityAnswer>()],
        [AgentRole.SecurityRefuter.Name] = [C<PrQuality.Review.RefuterAnswer>()],
        [AgentRole.FindingRefuter.Name] = [C<PrQuality.Review.RefuterAnswer>()],
        [AgentRole.SolutionChecker.Name] = [C<PrQuality.Fixes.CheckPlan>(), C<PrQuality.Fixes.CheckJudgement>(), C<PrQuality.Fixes.LatentReview>()],
        [AgentRole.VisualInspector.Name] = [C<PrQuality.Execution.VisualAnswer>()],
    };

    private static (string, Func<System.Text.Json.Nodes.JsonObject>) C<T>() => (typeof(T).Name, AiSchema.For<T>);

    public static object[] For(string role) =>
        Map.TryGetValue(role, out var list) ? list.Select(x => (object)new { name = x.Name, schema = x.Schema() }).ToArray() : [];
}
