using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Execution;

/// <summary>Deterministic environment agent for dev and tests; the Claude provider answers the same JSON contracts.</summary>
public sealed class RunboxEnvFixture : IFixtureResponder
{
    public string Role => AgentRole.RunboxEnv.Name;

    public string Respond(ModelRequest r) => r.Context switch
    {
        EnvSetupContext c => Json.Serialize(Setup(c)),
        EnvDoctorContext c => Json.Serialize(Doctor(c)),
        EnvPageContext c => Json.Serialize(Page(c, r)),
        EnvGuideContext c => Json.Serialize(new { targets = Guide(c) }),
        FailureFacts c => Json.Serialize(Advise(c)),
        _ => "{}",
    };

    private static object Setup(EnvSetupContext c)
    {
        var apiCalls = c.Files.Values.SelectMany(v => Regex.Matches(v, @"fetch\(\s*['""`]/?(api/[A-Za-z0-9/_-]+)").Select(m => "/" + m.Groups[1].Value)).Distinct().ToList();
        var mocks = apiCalls.Select((p, i) => new
        {
            id = p.Trim('/').Replace('/', '-'), name = $"Dữ liệu {p}", target = "app-api", method = "GET", path = p,
            description = $"Thay cho API {p} của backend: danh sách mẫu để màn hình có dữ liệu.", usedBy = c.Files.Where(f => Regex.IsMatch(f.Value, @"fetch\(\s*['""`]/?" + Regex.Escape(p.TrimStart('/')))).Select(f => f.Key).ToArray(),
            status = 200, headers = new Dictionary<string, string>(), body = "[{\"id\":\"g-1\",\"title\":\"Nhóm mẫu\"}]", delayMs = 0,
            scenarios = new[] { new { name = "empty", description = "Danh sách rỗng", status = 200, body = "[]" }, new { name = "error", description = "Backend lỗi 500", status = 500, body = "{\"error\":\"server\"}" } },
        }).ToList();
        if (c.Tree.Contains("server.js"))
            return new
            {
                supported = true,
                profile = new
                {
                    runtime = "node (http server)", startCommand = "node server.js", listen = "socket", readinessPath = "/health", readinessTimeoutSeconds = 60,
                    defaultRoute = "/", routes = new[] { "/", "/exercises/new" }, hotReloadGlobs = new[] { "public/**" }, mocks,
                    notes = "Server Node thuần đọc PORT; giao diện tĩnh trong public/.",
                },
            };
        var pkg = c.Files.FirstOrDefault(f => f.Key.EndsWith("package.json"));
        if (pkg.Value is { } json && json.Contains("\"dev\"") && json.Contains("vite"))
            return new
            {
                supported = true,
                profile = new
                {
                    runtime = "vite", installCommand = "npm ci", startCommand = "npx vite --host 127.0.0.1 --port $PORT --strictPort", listen = "tcp", readinessPath = "/",
                    cacheKeyFiles = new[] { "package-lock.json" }, cachePaths = new[] { "node_modules" }, env = new Dictionary<string, string> { ["VITE_API_URL"] = "{{mock}}" }, mocks,
                },
            };
        return new { supported = false, reason = "Không tìm thấy cách khởi động dự án bằng Node.js." };
    }

    /// <summary>
    /// Works like the agent at the machine: opens the page, reads the client code that calls each request the page made and gives
    /// the mock the fields that code reads (lists it maps over), then opens the page again to check.
    /// </summary>
    private static object Page(EnvPageContext c, ModelRequest r)
    {
        if (r.OnTool is null) return new { kind = "unknown", summary = "Không có công cụ để kiểm tra trang" };
        string Call(string name, object input) => r.OnTool(name, JsonSerializer.SerializeToElement(input, Json.Options), CancellationToken.None).GetAwaiter().GetResult();
        Call("browse", new { route = c.Page.Route });
        var fixes = new List<object>();
        foreach (var n in c.Page.Network.Where(n => n.Type is "fetch" or "xhr" && n.Outcome is "mock" or "no_mock").DistinctBy(n => n.Url))
        {
            var path = Uri.TryCreate(n.Url, UriKind.Absolute, out var u) ? u.AbsolutePath : n.Url;
            var reads = c.Files.Values.Where(v => v.Contains(path, StringComparison.Ordinal))
                .SelectMany(v => Regex.Matches(v, @"\b[a-z]\w*\.(\w+)\.map\(").Select(m => m.Groups[1].Value)).Distinct().ToList();
            if (reads.Count == 0) continue;
            var id = c.Profile.Mocks.FirstOrDefault(m => m.Path == path)?.Id ?? path.Trim('/').Replace('/', '-');
            fixes.Add(new
            {
                id, name = $"Dữ liệu {path}", target = "app-api", method = n.Method, path, status = 200,
                body = JsonSerializer.Serialize(reads.ToDictionary(x => x, _ => new[] { new { id = 1, name = "Mục mẫu" } })),
                description = $"Trang đọc {string.Join(", ", reads)} từ {path} và gọi map trên đó.",
            });
        }
        if (fixes.Count == 0)
            return new { kind = "unknown", summary = "Không thấy dấu hiệu môi trường làm trang lỗi", explanation = c.Page.CaptureError ?? "Các request của trang đều có dữ liệu." };
        Call("set_mocks", new { mocks = fixes, reason = "Trang lỗi khi đọc dữ liệu: " + string.Join("; ", c.Page.Errors.Take(2)) });
        var after = Call("browse", new { route = c.Page.Route });
        return new
        {
            kind = "environment", summary = "Mock trả dữ liệu sai dạng so với code của trang",
            explanation = $"Trang báo lỗi {c.Page.Errors.FirstOrDefault()}; code gọi map trên trường của dữ liệu trả về. Đã sửa mock, mở lại trang: {(after.Contains("The page became ready") ? "đã hiện nội dung" : "vẫn chưa hiện")}.",
        };
    }

    private static object Doctor(EnvDoctorContext c)
    {
        var log = c.Failure.LogTail;
        if (Regex.Match(log, @"([A-Za-z0-9_./-]+\.js):(\d+)") is { Success: true } m && log.Contains("SyntaxError"))
            return new { kind = "code", summary = $"Lỗi cú pháp trong {m.Groups[1].Value}", explanation = "Ứng dụng dừng ngay khi nạp file vì lỗi cú pháp; đây là lỗi trong code của repository, không phải môi trường.",
                file = m.Groups[1].Value.Split('/').Last(), line = int.Parse(m.Groups[2].Value), suggestion = "Sửa cú pháp ở dòng được báo (thiếu dấu ngoặc hoặc dấu chấm phẩy)." };
        if (log.Contains("Cannot find module") && c.Files.Keys.Any(k => k.EndsWith("package.json")) && c.Profile.StartCommand != "node server.js")
            return new { kind = "environment", summary = "Lệnh khởi động trỏ tới file không tồn tại", explanation = "package.json khai báo lệnh start là node server.js.",
                patch = new { startCommand = "node server.js", listen = "socket" } };
        if (c.Hints is { Count: > 0 } hints)
            return new { kind = "environment", summary = hints[0].Reason, explanation = "Lệnh hiện tại thất bại; dùng cách sửa đã biết phù hợp với lỗi.", patch = hints[0].Patch };
        return new { kind = "unknown", summary = "Không xác định được nguyên nhân" };
    }

    /// <summary>Errors that name the runner's setup stop; anything else is treated as passing and the person is asked.</summary>
    private static object Advise(FailureFacts c) =>
        System.Text.RegularExpressions.Regex.IsMatch(c.Error, "isolation|permission|forbidden|quota", RegexOptions.IgnoreCase)
            ? new { cause = "configuration", action = "stop", summary = $"Máy chạy thử cấu hình sai: {c.Error.Split('\n')[0]}", explanation = "Thử lại không giúp được cho tới khi cấu hình được sửa.", waitSeconds = 0, adminAction = "Quản trị viên kiểm tra cấu hình máy chạy thử rồi deploy lại." }
            : new { cause = "transient", action = "ask", summary = $"Máy chạy thử tạm thời lỗi: {c.Error.Split('\n')[0]}", explanation = "Thường là do mạng hoặc máy đang quá tải; thử lại sau ít phút có thể được.", waitSeconds = 5, adminAction = (string?)null };

    private static List<GuideTarget> Guide(EnvGuideContext c) =>
        c.Profile.Routes.Take(3).Select((route, i) => new GuideTarget
        {
            Id = $"t{i + 1}", Title = $"Mở {route}", Why = $"Màn hình dùng các file đã đổi: {string.Join(", ", c.ChangedFiles.Take(3))}", Kind = "page", Route = route,
            Viewport = i == 1 ? [390, 844] : null,
            Mocks = c.Profile.Mocks.Where(m => m.Scenarios.Count > 0).Take(1).ToDictionary(m => m.Id, m => (string?)m.Scenarios[0].Name),
            Steps = [new GuideStep { Action = "wait", Value = "500", Note = "Chờ trang tải" }], Expect = "Giao diện hiển thị đúng sau thay đổi",
        }).ToList();
}

public sealed record EnvProfileRequest(JsonObject Profile);
public sealed record EnvSetupRequest(Guid? PrId);
public sealed record MockScenarioRequest(string? Scenario);

public static class RunboxEnvEndpoints
{
    private static object Ok(object? data) => new { data };

    private static object Describe(RunboxEnvironment env, RuntimeProfile? profile, bool canConfigure)
    {
        var rc = Json.Deserialize(profile?.ConfigJson, new RuntimeConfig());
        return new
        {
            env.Status, env.Version, env.UpdatedAt, env.SetupStartedAt, configured = RunboxProfiles.IsConfigured(profile?.ConfigJson),
            history = JsonNode.Parse(env.HistoryJson), log = env.LogText, codeError = env.CodeErrorJson is null ? null : JsonNode.Parse(env.CodeErrorJson),
            browserRoleNames = rc.BrowserRoles.Keys.Order(),
            profile = RunboxProfiles.Public(rc).With(c => { if (!canConfigure) c.BrowserRoles = []; }),
        };
    }

    public static void MapRunboxEnvironments(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/v1/repos/{repoId:guid}/runbox-env");

        g.MapGet("", async (Guid repoId, RepoAuthorizer auth, RunboxEnvironments envs, ProjectsDbContext projects, CancellationToken ct) =>
        {
            var a = await auth.RequireAsync(repoId, RepoAction.Read);
            var env = await envs.GetAsync(a.Repo, ct);
            return Ok(Describe(env, await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repoId, ct), a.Actions().Contains("configure")));
        });

        // Set up (or redo) the environment with the agent: analyse the repository, then a trial run in a scratch workspace.
        g.MapPost("/setup", async (Guid repoId, EnvSetupRequest? req, RepoAuthorizer auth, RunboxEnvironments envs, ExecutionDbContext db, ProjectsDbContext projects, JobQueue jobs, ICurrentUser user, IClock clock, IAuditSink audit, CancellationToken ct) =>
        {
            var a = await auth.RequireAsync(repoId, RepoAction.RunboxEnv);
            // Analyse a pull request's head when asked (its new API calls get mocks too); otherwise the default branch.
            string? sha = null;
            if (req?.PrId is { } prId)
                sha = await projects.Pulls.AsNoTracking().Where(p => p.Id == prId && p.RepoId == repoId).Select(p => p.HeadSha).FirstOrDefaultAsync(ct)
                    ?? throw AppException.NotFoundOrForbidden("pull request");
            var env = await envs.GetAsync(a.Repo, ct);
            if (env.Status == "setting_up" && env.SetupStartedAt > clock.UtcNow.AddMinutes(-30)) throw AppException.Conflict("setup_running", "Môi trường đang được thiết lập, đợi lần này xong.");
            env.Status = "setting_up"; env.SetupStartedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
            await jobs.EnqueueAsync(a.Repo.OrgId, RunboxSetupHandler.JobKind, new { RepoId = repoId, RequestedBy = user.UserId, Sha = sha }, $"{RunboxSetupHandler.JobKind}:{repoId}:{Guid.NewGuid():N}", null, null, 3, ct);
            await audit.WriteAsync("runbox.env_setup", "repository", repoId.ToString(), null, repoId);
            return Ok(new { status = env.Status });
        });

        // Edit the profile by hand (commands, environment, mocks); the next session uses it.
        g.MapPut("", async (Guid repoId, EnvProfileRequest req, RepoAuthorizer auth, RunboxEnvironments envs, ProjectsDbContext projects, ICurrentUser user, IAuditSink audit, IConfiguration config, CancellationToken ct) =>
        {
            var a = await auth.RequireAsync(repoId, RepoAction.RunboxEnv);
            await envs.GetAsync(a.Repo, ct);
            RuntimeConfig rc;
            try { rc = RunboxProfiles.FromJson(req.Profile, new RuntimeConfig()); }
            catch (Exception ex) when (ex is JsonException or ArgumentException) { throw AppException.BadRequest("invalid_profile", "Hồ sơ không hợp lệ: " + ex.Message); }
            if (rc.SecretEnv.Count > 0 && !MockCoverage.ConfiguredAllowed(config))
                throw AppException.Conflict("runner_mock_only", ExecutionEndpoints.MockOnlyMessage);
            if (rc.SecretEnv.Values.Any(reference => !RunboxEnvRunner.IsRepositorySecret(repoId, reference)))
                throw AppException.BadRequest("invalid_runner_secret", "Chỉ dùng secret thử nghiệm có tên runbox-{mã repository không có dấu gạch}-{tên}.");
            await envs.SaveProfileAsync(repoId, rc, ct);
            var version = await envs.BumpVersionAsync(repoId, ct);
            await envs.RecordAsync(repoId, "manual", true, "profile", $"Sửa hồ sơ bằng tay (v{version})", null, user.UserId, "ready", null, null, ct);
            await audit.WriteAsync("runbox.env_updated", "repository", repoId.ToString(), new { version, rc.StartCommand, mocks = rc.Mocks.Count }, repoId);
            var env = await envs.GetAsync(a.Repo, ct);
            return Ok(Describe(env, await projects.Runtimes.AsNoTracking().FirstOrDefaultAsync(r => r.RepoId == repoId, ct), a.Actions().Contains("configure")));
        });
    }

    private static Task<RunboxSession> Owned(ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, Guid id) =>
        RunboxAccess.SessionAsync(db, user, auth, id, false);

    private static RunboxLive.State Live(RunboxLive live, Guid id) =>
        live.Sessions.GetValueOrDefault(id) is { Workspace.Length: > 0 } st ? st : throw AppException.Conflict("runbox_not_running", "Môi trường của phiên không chạy trên runner này.");

    /// <summary>Guide (places to check) and mocks of a running session.</summary>
    public static void MapRunboxGuide(RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/guide", async (Guid id, ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id);
            return Ok(Json.Deserialize(s.GuideJson, new RunboxGuide()));
        });

        g.MapPost("/{id:guid}/guide/regenerate", async (Guid id, ExecutionDbContext db, ICurrentUser user, RunboxEngine engine, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id);
            if (s.DataMode == "configured") throw AppException.Conflict("runbox_private_trial", "Hướng dẫn tự động chỉ dùng với dữ liệu giả lập.");
            if (s.Status != "Ready") throw AppException.Conflict("runbox_not_ready", "Đợi ứng dụng khởi động xong.");
            s.GuideJson = Json.Serialize(new RunboxGuide { Status = "generating" });
            await db.SaveChangesAsync();
            _ = Task.Run(() => engine.GuideAsync(id));
            return Ok(new { status = "generating" });
        });

        // Opens a place to check: serves the mock scenarios it needs (no restart), points the preview at its route and viewport,
        // and returns the steps the preview runs for the user.
        g.MapPost("/{id:guid}/guide/{targetId}/apply", async (Guid id, string targetId, ExecutionDbContext db, ICurrentUser user, RunboxLive live, IRunner runner, RunboxEvents events, IClock clock, RepoAuthorizer auth) =>
        {
            var s = await Owned(db, user, auth, id);
            var target = Json.Deserialize(s.GuideJson, new RunboxGuide()).Targets.FirstOrDefault(t => t.Id == targetId) ?? throw AppException.NotFoundOrForbidden("mục cần xem");
            var st = Live(live, id);
            if (target.Mocks.Count > 0) await ApplyMocksAsync(runner, st, target.Mocks);
            var settings = Json.Deserialize(s.SettingsJson, new RunboxSettings());
            settings.Route = target.Route;
            if (target.Viewport is { Length: 2 } vp) settings.Viewport = vp;
            s.SettingsJson = Json.Serialize(settings);
            await db.SaveChangesAsync();
            await events.AppendAsync(id, Channels.Activity, "guide.applied", new { targetId, target.Title, target.Route, mocks = target.Mocks });
            return Ok(new { target, settings });
        });

        g.MapGet("/{id:guid}/mocks", async (Guid id, ExecutionDbContext db, ICurrentUser user, RunboxLive live, IRunner runner, RepoAuthorizer auth) =>
        {
            await Owned(db, user, auth, id);
            var st = Live(live, id);
            var mocks = await ReadMocksAsync(runner, st);
            var hits = new List<JsonObject>();
            var raw = (await runner.ReadFilesAsync(st.Workspace, [RunboxBooter.HitsFile], default)).GetValueOrDefault(RunboxBooter.HitsFile) ?? "";
            foreach (var line in raw.Split('\n').Where(l => l.StartsWith('{')).TakeLast(300))
                try { if (JsonNode.Parse(line) is JsonObject o) hits.Add(o); } catch (JsonException) { }
            return Ok(new
            {
                mocks = mocks.Select(m => new
                {
                    m.Id, m.Name, m.Target, m.Method, m.Path, m.Description, m.UsedBy, m.Status, m.Body, m.Active, m.DelayMs,
                    scenarios = m.Scenarios.Select(x => new { x.Name, x.Description, x.Status, x.Body }),
                    hits = hits.Count(h => h["mockId"]?.ToString() == m.Id),
                    lastHitAt = hits.LastOrDefault(h => h["mockId"]?.ToString() == m.Id)?["at"]?.ToString(),
                }),
                // Calls nothing answered: usually a mock the profile is missing.
                unmatched = hits.Where(h => h["mockId"] is null).GroupBy(h => $"{h["method"]} {h["path"]}").Select(x => new { call = x.Key, count = x.Count(), lastAt = x.Last()["at"]?.ToString() }),
                recent = hits.AsEnumerable().Reverse().Take(50),
                mockUrl = st.Config.Listen == "tcp" || st.Config.Mocks.Count > 0 ? "{{mock}}" : null,
            });
        });

        g.MapPut("/{id:guid}/mocks/{mockId}", async (Guid id, string mockId, MockScenarioRequest req, ExecutionDbContext db, ICurrentUser user, RunboxLive live, IRunner runner, RunboxEvents events, RepoAuthorizer auth) =>
        {
            await Owned(db, user, auth, id);
            var st = Live(live, id);
            var mocks = await ReadMocksAsync(runner, st);
            var m = mocks.FirstOrDefault(x => x.Id == mockId) ?? throw AppException.NotFoundOrForbidden("mock");
            if (req.Scenario is { } sc && m.Scenarios.All(x => x.Name != sc)) throw AppException.BadRequest("unknown_scenario", "Mock không có kịch bản này.");
            m.Active = req.Scenario;
            await runner.WriteFilesAsync(st.Workspace, [(RunboxBooter.MocksFile, Json.Serialize(mocks))], default);
            await events.AppendAsync(id, Channels.Activity, "mock.scenario", new { mockId, m.Name, scenario = req.Scenario });
            return Ok(new { mockId, active = m.Active });
        });
    }

    /// <summary>Switches the running app's mocks to the given scenarios (null: the mock's default).</summary>
    public static async Task ApplyMocksAsync(IRunner runner, RunboxLive.State st, IReadOnlyDictionary<string, string?> scenarios)
    {
        var mocks = await ReadMocksAsync(runner, st);
        foreach (var m in mocks) if (scenarios.TryGetValue(m.Id, out var sc)) m.Active = sc is not null && m.Scenarios.Any(x => x.Name == sc) ? sc : null;
        await runner.WriteFilesAsync(st.Workspace, [(RunboxBooter.MocksFile, Json.Serialize(mocks))], default);
    }

    private static async Task<List<MockDef>> ReadMocksAsync(IRunner runner, RunboxLive.State st)
    {
        var text = (await runner.ReadFilesAsync(st.Workspace, [RunboxBooter.MocksFile], default)).GetValueOrDefault(RunboxBooter.MocksFile);
        return text is null ? st.Config.Mocks.Select(m => JsonSerializer.Deserialize<MockDef>(Json.Serialize(m), Json.Options)!).ToList() : Json.Deserialize(text, new List<MockDef>());
    }
}
