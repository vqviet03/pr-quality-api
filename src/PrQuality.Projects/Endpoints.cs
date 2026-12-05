using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Projects;

public static class ProjectsEndpoints
{
    private static object Ok(object? data) => new { data };

    public static object RepoDto(RepoAccess a) => new
    {
        a.Repo.Id, a.Repo.Owner, a.Repo.Name, fullName = a.Repo.FullName, a.Repo.DefaultBranch, a.Repo.PostPolicy, a.Repo.InlineComments, a.Repo.Enabled,
        a.Repo.WebhookInstalled, a.Repo.LastSyncAt, server = new { a.Server.Id, a.Server.Name, a.Server.Kind },
        access = a.State, actions = a.Actions(), gitPermission = a.GitPermission, webUrl = GitLinks.Base(a.Server, a.Ref),
    };

    public static void MapProjects(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/projects");

        g.MapGet("", async (RepoAuthorizer auth, ProjectsDbContext db) =>
        {
            var list = await auth.ReadableAsync();
            var ids = list.Select(a => a.Repo.Id).ToList();
            var openPrs = await db.Pulls.AsNoTracking().Where(p => ids.Contains(p.RepoId) && p.State == "open").GroupBy(p => p.RepoId).Select(x => new { x.Key, n = x.Count() }).ToListAsync();
            var lastRuns = await db.TriggerRuns.AsNoTracking().Where(t => ids.Contains(t.RepoId)).GroupBy(t => t.RepoId).Select(x => new { x.Key, at = x.Max(t => t.CreatedAt) }).ToListAsync();
            return Ok(list.Select(a => new
            {
                repo = RepoDto(a), openPulls = openPrs.FirstOrDefault(x => x.Key == a.Repo.Id)?.n ?? 0,
                lastActivityAt = lastRuns.FirstOrDefault(x => x.Key == a.Repo.Id)?.at,
            }));
        });

        // GIT-02: repositories the user administers on a server and that are not yet connected.
        g.MapGet("/available", async (Guid serverId, ICurrentUser user, AccessDbContext access, AccessPolicy policy, ProjectsDbContext db, IEnumerable<IGitHost> hosts) =>
        {
            await policy.RequireAsync(Permissions.ProjectConnect);
            var server = await access.GitServers.FirstOrDefaultAsync(s => s.Id == serverId) ?? throw AppException.BadRequest("unknown_server", "Máy chủ không tồn tại.");
            var identity = await access.Identities.FirstOrDefaultAsync(i => i.UserId == user.UserId && i.GitServerId == serverId)
                ?? throw AppException.Forbidden("git_identity_required", "Cần liên kết tài khoản GitHub trên máy chủ này.");
            var repos = await hosts.First(h => h.Kind == server.Kind).ListUserReposAsync(server, identity, default);
            var connected = await db.Repos.Where(r => r.GitServerId == serverId).Select(r => r.Owner + "/" + r.Name).ToListAsync();
            return Ok(repos.Select(r => new { r.Owner, r.Name, r.DefaultBranch, r.Permission, connected = connected.Contains($"{r.Owner}/{r.Name}"), canConnect = r.Permission == "admin" }));
        });

        g.MapPost("", async (ConnectRepoRequest req, ICurrentUser user, AccessDbContext access, AccessPolicy policy, ProjectsDbContext db, IEnumerable<IGitHost> hosts,
            IClock clock, IAuditSink audit, ISecretStore secrets, IConfiguration config, Code.CodeIndexService codeIndex, JobQueue jobs) =>
        {
            await policy.RequireAsync(Permissions.ProjectConnect);
            var server = await access.GitServers.FirstOrDefaultAsync(s => s.Id == req.ServerId) ?? throw AppException.BadRequest("unknown_server", "Máy chủ không tồn tại.");
            var identity = await access.Identities.FirstOrDefaultAsync(i => i.UserId == user.UserId && i.GitServerId == server.Id)
                ?? throw AppException.Forbidden("git_identity_required", "Cần liên kết tài khoản GitHub trên máy chủ này.");
            var host = hosts.First(h => h.Kind == server.Kind);
            var gref = new GitRepoRef(req.Owner, req.Name);
            if (await host.GetPermissionAsync(server, identity, gref, default) != "admin")
                throw AppException.Forbidden("repo_admin_required", "Chỉ người có quyền admin trên repository mới kết nối được.");
            if (await db.Repos.AnyAsync(r => r.GitServerId == server.Id && r.Owner == req.Owner && r.Name == req.Name))
                throw AppException.Conflict("already_connected", "Repository đã được kết nối.");
            var repo = new Repository
            {
                Id = Guid.NewGuid(), OrgId = user.OrgId, GitServerId = server.Id, Owner = req.Owner, Name = req.Name,
                DefaultBranch = req.DefaultBranch ?? "main", ConnectedBy = user.UserId, CreatedAt = clock.UtcNow, PostPolicy = req.PostPolicy ?? "review",
            };
            var caps = Json.Deserialize(server.CapabilitiesJson, new Dictionary<string, bool>());
            var secret = secrets.Get(server.WebhookSecretRef);
            if (caps.GetValueOrDefault("webhook") && secret is not null)
                repo.WebhookInstalled = await host.EnsureWebhookAsync(server, gref, $"{(config["App:WebhookBaseUrl"] ?? config["App:PublicApiUrl"])?.TrimEnd('/')}/v1/webhooks/{server.Id}", secret, default);
            db.Repos.Add(repo);
            db.Triggers.Add(new Trigger { Id = Guid.NewGuid(), RepoId = repo.Id, Name = "Mặc định" });
            db.Runtimes.Add(new RuntimeProfile { Id = Guid.NewGuid(), RepoId = repo.Id });
            await db.SaveChangesAsync();
            await audit.WriteAsync("repository.connected", "repository", repo.Id.ToString(), new { repo.FullName, server = server.Name }, repo.Id);
            // Index the default branch now, so the first review does not wait for it.
            if (await host.GetBranchHeadAsync(server, gref, repo.DefaultBranch, default) is { } head) await codeIndex.EnsureAsync(repo, head, default);
            // Scan the whole repository once for potential issues (and propose solutions), without waiting for a pull request.
            if (config.GetValue("RepoScan:OnConnect", true)) await RepoScan.QueueAsync(jobs, repo, user.DisplayName, default);
            return Ok(new { repo.Id });
        });

        g.MapGet("/{id:guid}", async (Guid id, RepoAuthorizer auth, ProjectsDbContext db) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var triggers = await db.Triggers.AsNoTracking().Where(t => t.RepoId == id).ToListAsync();
            var scenarios = await db.Scenarios.AsNoTracking().Where(s => s.RepoId == id).ToListAsync();
            var runtime = await db.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == id);
            var canSeeConfig = a.Actions().Contains("configure");
            return Ok(new
            {
                repo = RepoDto(a),
                runboxTrial = false,
                privateRuntimeInputs = true,
                openPulls = await db.Pulls.CountAsync(p => p.RepoId == id && p.State == "open"),
                codeIndex = await db.CodeIndexes.AsNoTracking().Where(c => c.RepoId == id).Select(c => new { c.Status, c.Files, c.CommitSha, c.UpdatedAt }).FirstOrDefaultAsync(),
                // Members see the shape of configuration; command lines and runtime details only for repo admins.
                triggers = triggers.Select(t => new { t.Id, t.Name, t.Enabled, events = Json.Deserialize(t.EventsJson, Array.Empty<string>()), branches = Json.Deserialize(t.BranchesJson, Array.Empty<string>()), paths = Json.Deserialize(t.PathsJson, Array.Empty<string>()), labels = Json.Deserialize(t.LabelsJson, Array.Empty<string>()), t.CancelOnNewCommit }),
                scenarios = scenarios.Select(s => new { s.Id, s.Name, s.Kind, s.Required, s.Enabled, criteriaTags = Json.Deserialize(s.CriteriaTagsJson, Array.Empty<string>()), command = canSeeConfig ? s.Command : null }),
                runtime = runtime is null ? null : new { tools = Json.Deserialize(runtime.ToolsJson, Array.Empty<string>()), config = canSeeConfig ? Json.Deserialize<object>(runtime.ConfigJson, new { }) : null },
            });
        });

        g.MapPatch("/{id:guid}", async (Guid id, RepoSettingsRequest req, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.Configure);
            var r = await db.Repos.FirstAsync(x => x.Id == id);
            if (req.PostPolicy is "review" or "check" or "comment" or "none") r.PostPolicy = req.PostPolicy;
            if (req.InlineComments is not null) r.InlineComments = req.InlineComments.Value;
            if (req.Enabled is not null) r.Enabled = req.Enabled.Value;
            if (req.DefaultBranch is { Length: > 0 }) r.DefaultBranch = req.DefaultBranch;
            await db.SaveChangesAsync();
            await audit.WriteAsync("repository.settings_changed", "repository", id.ToString(), req, id);
            return Ok(new { ok = true });
        });

        g.MapPut("/{id:guid}/triggers", async (Guid id, TriggerDto[] req, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.Configure);
            var allowed = new[] { "opened", "synchronize", "edited", "labeled", "manual" };
            if (req.Any(t => t.Events.Except(allowed).Any())) throw AppException.BadRequest("invalid_event", "Sự kiện không hợp lệ.", allowed);
            db.Triggers.RemoveRange(db.Triggers.Where(t => t.RepoId == id));
            db.Triggers.AddRange(req.Select(t => new Trigger { Id = Guid.NewGuid(), RepoId = id, Name = t.Name, Enabled = t.Enabled, CancelOnNewCommit = t.CancelOnNewCommit, EventsJson = Json.Serialize(t.Events), BranchesJson = Json.Serialize(t.Branches), PathsJson = Json.Serialize(t.Paths), LabelsJson = Json.Serialize(t.Labels) }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("repository.triggers_changed", "repository", id.ToString(), req, id);
            return Ok(new { ok = true });
        });

        g.MapPut("/{id:guid}/checks", async (Guid id, ScenarioDto[] req, RepoAuthorizer auth, ProjectsDbContext db, IAuditSink audit) =>
        {
            await auth.RequireAsync(id, RepoAction.Configure);
            if (req.Any(s => s.Kind is not ("build" or "test" or "playwright" or "http"))) throw AppException.BadRequest("invalid_kind", "Loại kịch bản không hợp lệ.");
            var existing = await db.Scenarios.AsNoTracking().Where(s => s.RepoId == id).ToDictionaryAsync(s => s.Id);
            db.Scenarios.RemoveRange(db.Scenarios.Where(s => s.RepoId == id));
            await db.SaveChangesAsync();
            static bool IsEmpty(object? o) => o is null || Json.Serialize(o) is "{}" or "null";
            // An empty config keeps the stored one (the read model does not expose configs to every member).
            db.Scenarios.AddRange(req.Select(s => new CheckScenario
            {
                Id = s.Id ?? Guid.NewGuid(), RepoId = id, Name = s.Name, Kind = s.Kind, Command = s.Command,
                ConfigJson = IsEmpty(s.Config) && s.Id is { } sid && existing.TryGetValue(sid, out var old) ? old.ConfigJson : Json.Serialize(s.Config ?? new { }),
                CriteriaTagsJson = Json.Serialize(s.CriteriaTags), Required = s.Required, Enabled = s.Enabled,
            }));
            await db.SaveChangesAsync();
            await audit.WriteAsync("repository.checks_changed", "repository", id.ToString(), new { count = req.Length }, id);
            return Ok(new { ok = true });
        });

        g.MapGet("/{id:guid}/trigger-runs", async (Guid id, int? page, RepoAuthorizer auth, ProjectsDbContext db) =>
        {
            await auth.RequireAsync(id, RepoAction.Read);
            var p = Math.Max(1, page ?? 1);
            var q = db.TriggerRuns.AsNoTracking().Where(t => t.RepoId == id).OrderByDescending(t => t.CreatedAt);
            return Ok(new { total = await q.CountAsync(), items = await q.Skip((p - 1) * 20).Take(20).ToListAsync() });
        });

        g.MapGet("/{id:guid}/ci", async (Guid id, RepoAuthorizer auth) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var host = auth.HostFor(a.Server);
            var head = await host.GetBranchHeadAsync(a.Server, a.Ref, a.Repo.DefaultBranch, default);
            var checks = head is null ? [] : await host.GetCheckRunsAsync(a.Server, a.Ref, head, default);
            return Ok(new { branch = a.Repo.DefaultBranch, sha = head, checks });
        });

        // Points the repository's Git webhook at the app with the current secret (after the secret changed, or a webhook was removed).
        g.MapPost("/{id:guid}/webhook", async (Guid id, RepoAuthorizer auth, WebhookInstaller installer, IAuditSink audit) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Configure);
            var result = await installer.SyncAsync(a.Repo, default);
            await audit.WriteAsync("repo.webhook_synced", "repo", id.ToString(), new { result.Outcome, result.Error }, id);
            if (result.Outcome == "failed") throw AppException.Conflict("webhook_sync_failed", result.Error ?? "Không cập nhật được webhook.");
            return Ok(result);
        });

        g.MapPost("/{id:guid}/sync", async (Guid id, RepoAuthorizer auth, ProjectsDbContext db, PrSyncService sync, IClock clock, IConfiguration config) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var host = auth.HostFor(a.Server);
            // Every pull request, closed and merged ones too (listed for their history, not tracked or reviewed); the newest first.
            var pulls = await host.ListAllPullsAsync(a.Server, a.Ref, Math.Clamp(config.GetValue("Sync:MaxPulls", 1000), 50, 5000), default);
            int created = 0, changed = 0;
            foreach (var p in pulls)
            {
                var r0 = await sync.UpsertAsync(a.Repo, p, true, default);
                if (r0.Created) created++; else if (r0.CommitChanged || r0.DescriptionChanged) changed++;
            }
            // Pull requests no longer listed (beyond the limit) but still open here: refresh their Git state.
            var listed = pulls.Select(p => p.Number).ToHashSet();
            var gone = await db.Pulls.AsNoTracking().Where(p => p.RepoId == id && p.Kind == "pull" && p.State == "open").Select(p => p.Number).ToListAsync();
            foreach (var n in gone.Where(n => !listed.Contains(n)).Take(50))
                if (await host.GetPullAsync(a.Server, a.Ref, n, default) is { } info) { await sync.UpsertAsync(a.Repo, info, false, default); changed++; }
            var r = await db.Repos.FirstAsync(x => x.Id == id);
            r.LastSyncAt = clock.UtcNow;
            await db.SaveChangesAsync();
            return Ok(new { synced = pulls.Count, open = pulls.Count(p => p.State == "open"), created, changed, lastSyncAt = r.LastSyncAt });
        });

        g.MapGet("/{id:guid}/source", async (Guid id, string sha, string path, RepoAuthorizer auth) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var content = await auth.HostFor(a.Server).GetFileAsync(a.Server, a.Ref, sha, path, default) ?? throw AppException.NotFoundOrForbidden("file");
            return Ok(new { path, sha, content, webUrl = GitLinks.File(a.Server, a.Ref, sha, path) });
        });

        // GIT-06 Bản đồ dự án: the current Ready version stays visible while a newer one is indexing.
        g.MapGet("/{id:guid}/map", async (Guid id, RepoAuthorizer auth, ProjectsDbContext db, MapService maps0) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            await maps0.EndOrphansAsync(id, default);
            var maps = await db.Maps.AsNoTracking().Where(m => m.RepoId == id).OrderByDescending(m => m.CreatedAt).Take(10).ToListAsync();
            var current = maps.Where(m => m.Status == "Ready").MaxBy(m => m.CompletedAt);
            var pending = maps.FirstOrDefault(m => m.Status is "Queued" or "Indexing" || (m.Status == "Failed" && (current is null || m.CreatedAt > current.CreatedAt)));
            return Ok(new
            {
                current = current is null ? null : new
                {
                    current.Id, current.Branch, current.CommitSha, current.CompletedAt, current.Status,
                    content = Json.Deserialize<MapContent?>(current.ContentJson, null), changedPaths = Json.Deserialize(current.ChangedPathsJson, new List<string>()),
                    links = new { commit = GitLinks.Commit(a.Server, a.Ref, current.CommitSha), fileBase = $"{GitLinks.Base(a.Server, a.Ref)}/blob/{current.CommitSha}/" },
                },
                pending = pending is null ? null : new { pending.Id, pending.Branch, pending.CommitSha, pending.Status, pending.Error, pending.CreatedAt },
                history = maps.Select(m => new { m.Id, m.CommitSha, m.Status, m.CreatedAt, m.CompletedAt }),
            });
        });

        g.MapPost("/{id:guid}/map/refresh", async (Guid id, MapRefreshRequest? req, RepoAuthorizer auth, MapService maps) =>
        {
            var a = await auth.RequireAsync(id, RepoAction.Read);
            var branch = req?.Branch ?? a.Repo.DefaultBranch;
            var sha = await auth.HostFor(a.Server).GetBranchHeadAsync(a.Server, a.Ref, branch, default) ?? throw AppException.BadRequest("unknown_branch", "Nhánh không tồn tại.");
            var map = await maps.RequestAsync(a, branch, sha, default);
            return Ok(new { map.Id, map.Status, map.CommitSha });
        });

        app.MapPost("/v1/webhooks/{serverId:guid}", async (Guid serverId, HttpRequest req, WebhookProcessor processor) =>
        {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms);
            var (status, outcome) = await processor.HandleHttpAsync(serverId, req.Headers["X-GitHub-Delivery"], req.Headers["X-GitHub-Event"], req.Headers["X-Hub-Signature-256"], ms.ToArray(), req.HttpContext.RequestAborted);
            return Results.Json(new { data = new { outcome } }, statusCode: status);
        });

        MapGitServerAdmin(app.MapGroup("/v1/admin/git-servers"));
    }

    private static void MapGitServerAdmin(RouteGroupBuilder a)
    {
        a.MapGet("", async (AccessDbContext db, AccessPolicy policy) =>
        {
            await policy.RequireAsync(Permissions.GitServersView);
            return Ok((await db.GitServers.AsNoTracking().OrderBy(s => s.Name).ToListAsync()).Select(s => new
            {
                server = AccessEndpoints.ServerDto(s), s.ApiUrl, s.OAuthClientId,
                secrets = new { oauth = s.OAuthClientSecretRef, webhook = s.WebhookSecretRef, appToken = s.AppTokenSecretRef },
            }));
        });

        a.MapPost("", async (GitServerRequest req, AccessDbContext db, AccessPolicy policy, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.GitServersCreate);
            if (!Uri.TryCreate(req.WebUrl, UriKind.Absolute, out var web) || web.Scheme != "https" && !web.IsLoopback)
                throw AppException.BadRequest("invalid_url", "Địa chỉ máy chủ phải là HTTPS.");
            var s = new GitServer
            {
                Id = Guid.NewGuid(), Name = req.Name, Kind = req.Kind is "fake" ? "fake" : "github", WebUrl = req.WebUrl.TrimEnd('/'),
                ApiUrl = req.ApiUrl?.TrimEnd('/') ?? (web.Host == "github.com" ? "https://api.github.com" : $"{req.WebUrl.TrimEnd('/')}/api/v3"),
                OAuthClientId = req.OAuthClientId, OAuthClientSecretRef = req.OAuthClientSecretRef, WebhookSecretRef = req.WebhookSecretRef, AppTokenSecretRef = req.AppTokenSecretRef,
                AutoJoin = req.AutoJoin ?? true,
            };
            db.GitServers.Add(s);
            await db.SaveChangesAsync();
            await audit.WriteAsync("git_server.created", "git_server", s.Id.ToString(), new { s.Name, s.WebUrl });
            return Ok(new { s.Id });
        });

        a.MapPatch("/{id:guid}", async (Guid id, GitServerRequest req, AccessDbContext db, AccessPolicy policy, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.GitServersEdit);
            var s = await db.GitServers.FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("máy chủ");
            s.Name = req.Name; s.OAuthClientId = req.OAuthClientId; s.OAuthClientSecretRef = req.OAuthClientSecretRef;
            s.WebhookSecretRef = req.WebhookSecretRef; s.AppTokenSecretRef = req.AppTokenSecretRef; s.Enabled = req.Enabled ?? s.Enabled; s.AutoJoin = req.AutoJoin ?? s.AutoJoin;
            await db.SaveChangesAsync();
            await audit.WriteAsync("git_server.updated", "git_server", id.ToString(), new { s.Name, s.Enabled, s.AutoJoin });
            return Ok(new { ok = true });
        });

        // Checks login, API, webhook, review and inline comments before the server is offered to users.
        a.MapPost("/{id:guid}/probe", async (Guid id, AccessDbContext db, AccessPolicy policy, IEnumerable<IGitHost> hosts, IClock clock, IAuditSink audit) =>
        {
            await policy.RequireAsync(Permissions.GitServersEdit);
            var s = await db.GitServers.FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("máy chủ");
            try
            {
                var caps = await hosts.First(h => h.Kind == s.Kind).ProbeAsync(s, default);
                s.CapabilitiesJson = Json.Serialize(caps.ToMap()); s.LastProbeError = null;
            }
            catch (Exception ex) { s.LastProbeError = ex.Message; s.CapabilitiesJson = "{}"; }
            s.LastProbeAt = clock.UtcNow;
            await db.SaveChangesAsync();
            await audit.WriteAsync("git_server.probed", "git_server", id.ToString(), new { s.CapabilitiesJson, s.LastProbeError });
            return Ok(AccessEndpoints.ServerDto(s));
        });
    }
}

public sealed record ConnectRepoRequest(Guid ServerId, string Owner, string Name, string? DefaultBranch, string? PostPolicy);
public sealed record RepoSettingsRequest(string? PostPolicy, bool? InlineComments, bool? Enabled, string? DefaultBranch);
public sealed record TriggerDto(string Name, bool Enabled, bool CancelOnNewCommit, string[] Events, string[] Branches, string[] Paths, string[] Labels);
public sealed record ScenarioDto(Guid? Id, string Name, string Kind, string? Command, object? Config, string[] CriteriaTags, bool Required, bool Enabled);
public sealed record MapRefreshRequest(string? Branch);
public sealed record GitServerRequest(string Name, string? Kind, string WebUrl, string? ApiUrl, string? OAuthClientId, string? OAuthClientSecretRef, string? WebhookSecretRef, string? AppTokenSecretRef, bool? Enabled, bool? AutoJoin = null);

public static class ProjectsRegistration
{
    public static IServiceCollection AddProjects(this IServiceCollection s, IConfiguration config)
    {
        s.AddModuleDb<ProjectsDbContext>(config, "Projects");
        s.AddScoped<GitTokenResolver>();
        s.AddScoped<IGitHost, GitHubHost>();
        s.AddScoped<RepoAuthorizer>();
        s.AddScoped<PrSyncService>();
        s.AddScoped<WebhookInstaller>();
        s.AddScoped<WebhookProcessor>();
        s.AddScoped<MapService>();
        s.AddScoped<IJobHandler, MapIndexHandler>();
        s.AddScoped<Code.CodeIndexService>();
        s.AddScoped<Code.RepoCode>();
        s.AddScoped<IJobHandler, Code.CodeIndexHandler>();
        s.AddScoped<IFixtureResponder, ProjectMapperFixture>();
        if (config.GetValue("FakeGit:Enabled", false))
        {
            s.AddModuleDb<FakeGitDbContext>(config, "FakeGit");
            s.AddScoped<FakeGitHost>();
            s.AddScoped<IGitHost>(sp => sp.GetRequiredService<FakeGitHost>());
            s.AddScoped<IGitOAuthClient, FakeGitOAuthClient>();
        }
        return s;
    }
}

public sealed class RepoScanPayload
{
    public Guid RepoId { get; set; }
    public string Actor { get; set; } = "";
    /// <summary>Set for a scan the schedule queued: the time it was planned for (skipped if the schedule changed since).</summary>
    public DateTimeOffset? ScheduledFor { get; set; }
    /// <summary>What to scan; null uses the repository's saved defaults.</summary>
    public ScanOptions? Options { get; set; }
}

/// <summary>
/// What a full scan covers: a branch (default branch when empty), folders or files (whole repository when empty),
/// what to look for, and how deep: full reads every source file in batches (only files changed since the last full scan are
/// read again); quick reads a sample of the largest files (cheap, partial).
/// </summary>
/// <param name="Targets">What to scan: code (potential issues), structure (the project map) and requirements (from the project's documents, checked against the code).</param>
/// <param name="MaxCostUsd">AI cost limit of one scan: a full scan stops there and reports how far it got. Null: RepoScan:MaxCostUsd.</param>
public sealed record ScanOptions(string? Branch = null, string[]? Paths = null, string[]? Focus = null, string? Depth = null, string[]? Targets = null, decimal? MaxCostUsd = null)
{
    public static readonly string[] FocusAreas = ["bugs", "security", "performance", "error_handling", "duplication", "debug_leftovers", "maintainability"];
    public static readonly string[] TargetKinds = ["code", "structure", "requirements"];
    public static readonly string[] Depths = ["full", "quick"];

    /// <summary>Checked options: unknown focus areas and depths dropped, paths kept inside the repository; throws on a bad branch name.</summary>
    public ScanOptions Clean()
    {
        var branch = string.IsNullOrWhiteSpace(Branch) ? null : Branch.Trim();
        if (branch is not null && (branch.Length > 200 || branch.Contains("..") || branch.StartsWith('-') || branch.Any(char.IsWhiteSpace)))
            throw AppException.BadRequest("invalid_branch", "Tên nhánh không hợp lệ.");
        var paths = (Paths ?? []).Select(x => Code.RepoTools.SafePath(x, allowEmpty: true)).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).Distinct().Take(20).ToArray();
        var focus = (Focus ?? []).Where(FocusAreas.Contains).Distinct().ToArray();
        var targets = (Targets ?? []).Where(TargetKinds.Contains).Distinct().ToArray();
        // Older saved options (standard, deep) read the whole repository now.
        var cap = MaxCostUsd is { } c ? Math.Clamp(Math.Round(c, 2), 0.05m, 100m) : (decimal?)null;
        return new ScanOptions(branch, paths, focus.Length == 0 ? FocusAreas : focus, Depth == "quick" ? "quick" : "full", targets.Length == 0 ? ["code"] : targets, cap);
    }

    /// <summary>The options as shown to a viewer: the cost limit only to those who see costs.</summary>
    public ScanOptions ForViewer(bool costs) => costs ? this : this with { MaxCostUsd = null };

    public static ScanOptions For(Repository repo, ScanOptions? requested) => (requested ?? Json.Deserialize(repo.ScanOptionsJson, new ScanOptions())).Clean();
}

/// <summary>The full-repository scan job (handled by the review module) and its schedule.</summary>
public static class RepoScan
{
    public const string JobKind = "repo.scan";
    public static readonly string[] Schedules = ["manual", "daily", "weekly"];

    /// <summary>Every request is its own scan (a key per second would merge two requests made within the same second,
    /// e.g. a code scan followed right away by a requirements scan).</summary>
    public static Task QueueAsync(JobQueue jobs, Repository repo, string actor, CancellationToken ct, ScanOptions? options = null) =>
        jobs.EnqueueAsync(repo.OrgId, JobKind, new RepoScanPayload { RepoId = repo.Id, Actor = actor, Options = options }, $"repo-scan:{repo.Id}:{Guid.NewGuid():N}", $"repo-scan:{repo.Id}", maxAttempts: 3, ct: ct);

    public static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { return TimeZoneInfo.Utc; }
    }

    /// <summary>The next scheduled scan strictly after <paramref name="after"/>, or null for manual scans.</summary>
    public static DateTimeOffset? NextRun(Repository repo, DateTimeOffset after)
    {
        if (repo.ScanSchedule is not ("daily" or "weekly")) return null;
        var zone = Zone(repo.ScanTimeZone);
        var local = TimeZoneInfo.ConvertTime(after, zone);
        var day = local.Date;
        for (var i = 0; i < 9; i++, day = day.AddDays(1))
        {
            if (repo.ScanSchedule == "weekly" && (int)day.DayOfWeek != repo.ScanWeekday) continue;
            var at = new DateTimeOffset(day.AddHours(repo.ScanHour), zone.GetUtcOffset(day.AddHours(repo.ScanHour)));
            if (at > after) return at.ToUniversalTime();
        }
        return null;
    }

    /// <summary>Queues the next scheduled scan (once per slot); nothing for manual scans.</summary>
    public static async Task ScheduleNextAsync(JobQueue jobs, Repository repo, DateTimeOffset now, CancellationToken ct)
    {
        if (NextRun(repo, now) is not { } at) return;
        await jobs.EnqueueAsync(repo.OrgId, JobKind, new RepoScanPayload { RepoId = repo.Id, Actor = "Lịch quét", ScheduledFor = at },
            $"repo-scan-schedule:{repo.Id}:{at:yyyyMMddHHmm}", $"repo-scan:{repo.Id}", runAfter: at, maxAttempts: 3, ct: ct);
    }
}
