using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PrQuality.Access;
using PrQuality.Shared;

namespace PrQuality.Projects.Git;

/// <summary>Dev-only UI and simulation for the fake Git server (OAuth consent, PR pages, pushes, webhooks).</summary>
public static class FakeGitEndpoints
{
    private static readonly ConcurrentDictionary<string, (Guid Server, string Event, byte[] Body)> Sent = new();

    public static void MapFakeGit(this IEndpointRouteBuilder app)
    {
        var web = app.MapGroup("/dev/git/{serverId:guid}");

        web.MapGet("/login/oauth/authorize", async (Guid serverId, string state, string redirect_uri, FakeGitDbContext db, IConfiguration config) =>
        {
            if (!IsOwnCallback(redirect_uri, config)) return Results.BadRequest("redirect_uri not allowed");
            var users = await db.Users.AsNoTracking().Where(u => u.ServerId == serverId).OrderBy(u => u.Login).ToListAsync();
            var sb = new StringBuilder("<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width'><title>Authorize PR Quality</title><body style='font-family:system-ui;max-width:480px;margin:40px auto;padding:0 16px'><h2>Máy chủ Git giả lập</h2><p>Chọn tài khoản để cấp quyền cho PR Quality:</p>");
            foreach (var u in users)
                sb.Append($"<p><a data-login='{u.Login}' style='display:block;padding:12px;border:1px solid #ccc;border-radius:8px;text-decoration:none' href='approve?user={u.Id}&state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirect_uri)}'><b>{WebUtility.HtmlEncode(u.Name)}</b> @{u.Login}</a></p>");
            return Results.Content(sb.Append("</body>").ToString(), "text/html; charset=utf-8");
        });

        web.MapGet("/login/oauth/approve", async (Guid serverId, string user, string state, string redirect_uri, FakeGitDbContext db, IClock clock, IConfiguration config) =>
        {
            if (!IsOwnCallback(redirect_uri, config)) return Results.BadRequest("redirect_uri not allowed");
            var code = Hashing.NewToken(16);
            db.Codes.Add(new FakeOAuthCode { Code = code, ServerId = serverId, UserId = user, ExpiresAt = clock.UtcNow.AddMinutes(5) });
            await db.SaveChangesAsync();
            return Results.Redirect($"{redirect_uri}?code={code}&state={Uri.EscapeDataString(state)}");
        });

        web.MapGet("/{owner}/{repo}/pull/{number:int}", async (Guid serverId, string owner, string repo, int number, FakeGitDbContext db, AccessDbContext access) =>
        {
            var s = await access.GitServers.FirstAsync(x => x.Id == serverId);
            var r = await db.Repos.FirstOrDefaultAsync(x => x.ServerId == serverId && x.FullName == $"{owner}/{repo}");
            var p = r is null ? null : await db.Pulls.FirstOrDefaultAsync(x => x.RepoId == r.Id && x.Number == number);
            if (r is null || p is null) return Results.NotFound();
            var head = (await db.Refs.FirstAsync(x => x.RepoId == r.Id && x.Branch == p.HeadBranch)).Sha;
            var comments = await db.Comments.Where(c => c.RepoId == r.Id && c.Number == number).ToListAsync();
            return Results.Content(FakeGitHost.RenderPullPage(s, r, p, comments, head), "text/html; charset=utf-8");
        });

        web.MapGet("/{owner}/{repo}/blob/{sha}/{**path}", async (Guid serverId, string owner, string repo, string sha, string path, FakeGitDbContext db) =>
        {
            var c = await db.Commits.AsNoTracking().FirstOrDefaultAsync(x => x.Sha == sha);
            var content = c is null ? null : Json.Deserialize(c.FilesJson, new Dictionary<string, string>()).GetValueOrDefault(path);
            if (content is null) return Results.NotFound();
            var lines = content.Split('\n').Select((l, i) => $"<tr id='L{i + 1}'><td style='color:#888;padding-right:12px;text-align:right'>{i + 1}</td><td><pre style='margin:0'>{WebUtility.HtmlEncode(l)}</pre></td></tr>");
            return Results.Content($"<!doctype html><meta charset=utf-8><title>{path}</title><style>tr:target{{background:#fff8c5}}</style><body style='font-family:system-ui'><h3>{owner}/{repo} · {path} @ {sha[..7]}</h3><table>{string.Concat(lines)}</table></body>", "text/html; charset=utf-8");
        });

        web.MapGet("/{owner}/{repo}/commit/{sha}", (string owner, string repo, string sha) =>
            Results.Content($"<!doctype html><meta charset=utf-8><body style='font-family:system-ui'><h3>{owner}/{repo} commit {sha}</h3></body>", "text/html; charset=utf-8"));
        web.MapGet("/{owner}/{repo}", (string owner, string repo) =>
            Results.Content($"<!doctype html><meta charset=utf-8><body style='font-family:system-ui'><h3>{owner}/{repo}</h3></body>", "text/html; charset=utf-8"));

        var sim = app.MapGroup("/v1/dev/fake-git");
        sim.MapPost("/push", async (PushRequest req, FakeGitHost host, FakeGitDbContext db, WebhookProcessor wh, AccessDbContext access, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var sha = await host.PushAsync(req.ServerId, req.Repo, req.Branch, req.Files, req.Message, req.Author ?? "linh-nguyen", default);
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            var pulls = await db.Pulls.Where(p => p.RepoId == repo.Id && p.HeadBranch == req.Branch && p.State == "open").Select(p => p.Number).ToListAsync();
            var deliveries = new List<object>();
            foreach (var n in pulls) deliveries.Add(await Deliver(wh, access, req.ServerId, "pull_request", new { action = "synchronize", number = n, repository = new { full_name = req.Repo }, sender = new { login = req.Author ?? "linh-nguyen" } }));
            if (req.Branch == repo.DefaultBranch)
                deliveries.Add(await Deliver(wh, access, req.ServerId, "push", new { @ref = $"refs/heads/{req.Branch}", after = sha, repository = new { full_name = req.Repo }, sender = new { login = req.Author ?? "linh-nguyen" } }));
            return new { data = new { sha, deliveries } };
        });

        sim.MapPost("/edit-pr", async (EditPullRequest req, FakeGitDbContext db, WebhookProcessor wh, AccessDbContext access, IClock clock, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            var p = await db.Pulls.FirstAsync(x => x.RepoId == repo.Id && x.Number == req.Number);
            if (req.Title is not null) p.Title = req.Title;
            if (req.Body is not null) p.Body = req.Body;
            if (req.AddLabel is not null) p.LabelsJson = Json.Serialize(Json.Deserialize(p.LabelsJson, new List<string>()).Append(req.AddLabel).Distinct());
            p.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            var action = req.AddLabel is not null ? "labeled" : "edited";
            object payload = req.AddLabel is not null
                ? new { action, number = p.Number, repository = new { full_name = req.Repo }, sender = new { login = p.AuthorLogin }, label = new { name = req.AddLabel } }
                : new { action, number = p.Number, repository = new { full_name = req.Repo }, sender = new { login = p.AuthorLogin } };
            return new { data = await Deliver(wh, access, req.ServerId, "pull_request", payload) };
        });

        sim.MapPost("/pr-event", async (PrEventRequest req, FakeGitDbContext db, WebhookProcessor wh, AccessDbContext access, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            var p = await db.Pulls.FirstAsync(x => x.RepoId == repo.Id && x.Number == req.Number);
            return new { data = await Deliver(wh, access, req.ServerId, "pull_request", new { action = req.Action, number = p.Number, repository = new { full_name = req.Repo }, sender = new { login = p.AuthorLogin } }) };
        });

        // A person resolves (or reopens) a review thread on the server: the comment is marked and the webhook is delivered.
        sim.MapPost("/resolve-thread", async (ResolveThreadRequest req, FakeGitDbContext db, WebhookProcessor wh, AccessDbContext access, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            var c = await db.Comments.FirstAsync(x => x.RepoId == repo.Id && x.Number == req.Number && x.Id == req.CommentId && x.Kind == "inline");
            c.Resolved = req.Resolved;
            await db.SaveChangesAsync();
            return new { data = await Deliver(wh, access, req.ServerId, "pull_request_review_thread", new
            {
                action = req.Resolved ? "resolved" : "unresolved", pull_request = new { number = req.Number }, repository = new { full_name = req.Repo },
                thread = new { comments = new[] { new { id = c.Id } } }, sender = new { login = "minh-tran" },
            }) };
        });

        sim.MapPost("/grant", async (GrantRequest req, FakeGitDbContext db, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            var u = await db.Users.FirstAsync(x => x.ServerId == req.ServerId && x.Login == req.Login);
            var g = await db.Grants.FirstOrDefaultAsync(x => x.RepoId == repo.Id && x.UserId == u.Id);
            if (g is not null) db.Grants.Remove(g);
            if (req.Permission is not null) db.Grants.Add(new FakeGrant { RepoId = repo.Id, UserId = u.Id, Permission = req.Permission });
            await db.SaveChangesAsync();
            return new { data = new { ok = true } };
        });

        sim.MapPost("/check", async (CheckRequest req, FakeGitDbContext db, WebhookProcessor wh, AccessDbContext access, IClock clock, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            var repo = await db.Repos.FirstAsync(r => r.ServerId == req.ServerId && r.FullName == req.Repo);
            db.Checks.Add(new FakeCheck { RepoId = repo.Id, Sha = req.Sha, Name = req.Name, Conclusion = req.Conclusion, ConfigHash = req.ConfigHash, Summary = req.Summary, CompletedAt = clock.UtcNow });
            await db.SaveChangesAsync();
            return new { data = await Deliver(wh, access, req.ServerId, "check_run", new { action = "completed", check_run = new { head_sha = req.Sha, name = req.Name }, repository = new { full_name = req.Repo } }) };
        });

        // Resends a previous delivery with the same X-GitHub-Delivery id (GitHub "Redeliver").
        sim.MapPost("/redeliver/{deliveryId}", async (string deliveryId, WebhookProcessor wh, AccessDbContext access, ICurrentUser user) =>
        {
            if (!user.IsAuthenticated) throw AppException.Unauthorized();
            if (!Sent.TryGetValue(deliveryId, out var d)) throw AppException.NotFoundOrForbidden("delivery");
            var server = await access.GitServers.FirstAsync(s => s.Id == d.Server);
            var (status, outcome) = await wh.HandleHttpAsync(d.Server, deliveryId, d.Event, Sign(SecretOf(server), d.Body), d.Body, default);
            return new { data = new { deliveryId, status, outcome } };
        });
    }

    private static ISecretStore? _secrets;
    public static void UseSecrets(ISecretStore s) => _secrets = s;
    private static string SecretOf(GitServer s) => _secrets?.Get(s.WebhookSecretRef) ?? "";

    public static string Sign(string secret, byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public static async Task<object> Deliver(WebhookProcessor wh, AccessDbContext access, Guid serverId, string evt, object payload)
    {
        var server = await access.GitServers.FirstAsync(s => s.Id == serverId);
        var body = Encoding.UTF8.GetBytes(Json.Serialize(payload));
        var id = Guid.NewGuid().ToString();
        Sent[id] = (serverId, evt, body);
        var (status, outcome) = await wh.HandleHttpAsync(serverId, id, evt, Sign(SecretOf(server), body), body, default);
        return new { deliveryId = id, status, outcome };
    }

    private static bool IsOwnCallback(string url, IConfiguration config)
    {
        var api = config["App:PublicApiUrl"]?.TrimEnd('/');
        return url.EndsWith("/v1/auth/github/callback") && (api is null || url.StartsWith(api));
    }
}

public sealed record PushRequest(Guid ServerId, string Repo, string Branch, Dictionary<string, string?> Files, string Message, string? Author);
public sealed record EditPullRequest(Guid ServerId, string Repo, int Number, string? Title, string? Body, string? AddLabel);
public sealed record PrEventRequest(Guid ServerId, string Repo, int Number, string Action);
public sealed record GrantRequest(Guid ServerId, string Repo, string Login, string? Permission);
public sealed record ResolveThreadRequest(Guid ServerId, string Repo, int Number, long CommentId, bool Resolved);
public sealed record CheckRequest(Guid ServerId, string Repo, string Sha, string Name, string Conclusion, string? ConfigHash, string? Summary);
