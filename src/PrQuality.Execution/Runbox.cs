using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;
using PrQuality.Shared.Text;

namespace PrQuality.Execution;

/// <summary>
/// Who may open a Runbox session: its owner, and anyone who may run Runbox on the repository right now (live Git write and
/// the Runbox permission), so several people can follow the same session. Everyone else gets the same answer as for a
/// missing session.
/// </summary>
public static class RunboxAccess
{
    public static async Task<RunboxSession> SessionAsync(ExecutionDbContext db, ICurrentUser user, RepoAuthorizer auth, Guid id, bool allowEnded)
    {
        if (!user.IsAuthenticated) throw AppException.Unauthorized();
        var s = await db.Sessions.FirstOrDefaultAsync(x => x.Id == id) ?? throw AppException.NotFoundOrForbidden("phiên Runbox");
        if (s.OwnerUserId != user.UserId && (s.DataMode == "configured" || (await auth.GetAsync(s.RepoId))?.Actions().Contains("runbox") != true))
            throw AppException.NotFoundOrForbidden("phiên Runbox");
        if (s.DataMode == "configured") await auth.RequireAsync(s.RepoId, RepoAction.Operate);
        if (!allowEnded && s.Status == "Ended") throw new AppException(410, "session_ended", "Phiên Runbox đã kết thúc. Mở phiên mới để tiếp tục.", new { s.EndReason });
        return s;
    }
}

/// <summary>The app did not start; the reason was already sent as an env.code_error or env.unresolved event.</summary>
public sealed class RunboxBootFailed(string message, bool infrastructure = false, string? step = null, string? logTail = null) : InvalidOperationException(message)
{
    public bool Infrastructure { get; } = infrastructure;
    public string? Step { get; } = step;
    public string? LogTail { get; } = logTail;
}

/// <summary>A failed start that is not tried again: the agent said retrying cannot help, the person chose to stop, or nobody chose in time.</summary>
public sealed class RunboxRetryStopped(string message) : InvalidOperationException(message);

public static class Channels { public const string Chat = "chat", Activity = "activity", Env = "env"; }

/// <summary>Appends ordered events (seq per session) and wakes SSE tails. Safe to call from any thread.</summary>
public sealed class RunboxEvents(IServiceScopeFactory scopes, Notifier notifier, IClock clock)
{
    public async Task<long> AppendAsync(Guid sessionId, string channel, string type, object payload, int? version = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var row = await db.Database.SqlQuery<SeqRow>($@"UPDATE execution.runbox_sessions SET ""LastSeq""=""LastSeq""+1 WHERE ""Id""={sessionId} RETURNING ""LastSeq"" AS ""Seq"", ""WorkspaceVersion"" AS ""Version""").ToListAsync();
        if (row.Count == 0) return 0;
        db.Events.Add(new RunboxEvent { SessionId = sessionId, Seq = row[0].Seq, Channel = channel, Type = type, Version = version ?? row[0].Version, PayloadJson = Json.Serialize(payload), CreatedAt = clock.UtcNow });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        notifier.Publish($"runbox:{sessionId}");
        return row[0].Seq;
    }
    public sealed record SeqRow(long Seq, int Version);
}

/// <summary>Live processes/workspaces of Runbox sessions on this runner. DB rows remain the source of truth.</summary>
public sealed class RunboxLive
{
    public sealed class State
    {
        public string Workspace = "";
        /// <summary>The app was started at least once (preview has something to show).</summary>
        public bool AppStarted;
        public RuntimeConfig Config = new();
        /// <summary>Files the workspace was prepared from (for the doctor and the guide).</summary>
        public Dictionary<string, string> Files = [];
        public bool Loaded;
        public bool ConfigPrepared;
        public RunboxTrial? Trial;
        /// <summary>A failure waiting for the person's choice, and where the choice goes.</summary>
        public RetryDecision? Decision;
        public TaskCompletionSource<string>? DecisionChoice;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly CancellationTokenSource Lifetime = new();
        public readonly ConcurrentQueue<HttpExchangeRequest> RecentRequests = new();
    }
    public readonly ConcurrentDictionary<Guid, State> Sessions = new();

    /// <summary>
    /// Who has a session open and when someone last did something in it. Kept in memory: a heartbeat writes nothing to the
    /// database, and sessions live in this process anyway (they end when it restarts).
    /// </summary>
    public sealed class Presence(DateTimeOffset opened)
    {
        /// <summary>Open views (a browser tab, any account) and when each last reported.</summary>
        public readonly ConcurrentDictionary<string, DateTimeOffset> Viewers = new();
        public DateTimeOffset LastActivity = opened;
        /// <summary>Since when nobody has the session open (or since it was opened, before the first view reports).</summary>
        public DateTimeOffset EmptySince = opened;
        public bool EverViewed;
    }
    public readonly ConcurrentDictionary<Guid, Presence> Presences = new();

    public Presence PresenceOf(Guid id, DateTimeOffset now) => Presences.GetOrAdd(id, _ => new Presence(now));

    public void Touch(Guid id, DateTimeOffset now) => PresenceOf(id, now).LastActivity = now;

    public void Seen(Guid id, string viewer, DateTimeOffset now)
    {
        var p = PresenceOf(id, now);
        p.Viewers[viewer] = now;
        p.EverViewed = true;
    }

    public void Left(Guid id, string? viewer, DateTimeOffset now)
    {
        if (!Presences.TryGetValue(id, out var p)) return;
        if (viewer is not null) p.Viewers.TryRemove(viewer, out _);
        else p.Viewers.Clear();   // an old client without a view id: treat as the only view
        if (p.Viewers.IsEmpty) p.EmptySince = now;
    }

    /// <summary>Seconds before the session stops for lack of activity.</summary>
    public int IdleLeft(Guid id, TimeSpan idle, DateTimeOffset now) =>
        Presences.TryGetValue(id, out var p) ? Math.Max(0, (int)(idle - (now - p.LastActivity)).TotalSeconds) : (int)idle.TotalSeconds;

    /// <summary>
    /// Why a session should stop now, or null: nothing done in it for <c>idle</c> ("idle"), or every view has left — closed,
    /// navigated away or silent for longer than the view grace — for longer than the leave grace ("left").
    /// </summary>
    public static string? Decide(Presence p, DateTimeOffset now, RunboxOptions.Lifecycle o)
    {
        foreach (var (viewer, seen) in p.Viewers)
            if (now - seen > o.ViewerGrace && p.Viewers.TryRemove(viewer, out _) && p.Viewers.IsEmpty) p.EmptySince = now;
        if (now - p.LastActivity > o.Idle) return "idle";
        if (p.Viewers.IsEmpty && now - p.EmptySince > (p.EverViewed ? o.LeaveGrace : o.FirstViewGrace)) return "left";
        return null;
    }
}

public sealed record HttpExchangeRequest(string Method, string Path, Dictionary<string, string>? Headers, string? Body);

public sealed record AgentProposal(string Kind, string Title, List<FileChange>? Changes, HttpExchangeRequest? Request);
public sealed record AgentReply(string Reply, AgentProposal? Proposal, List<string> FilesRead);
public sealed record FixAgentContext(Dictionary<string, string> Files, string Instruction, string? FindingTitle, string? FindingPath)
{
    /// <summary>Raw content of a repository file (the fixture uses it after finding the file with the tools).</summary>
    public Func<string, Task<string?>>? Load { get; init; }
}

/// <summary>Deterministic fix/test/mock proposer for dev; the Claude provider answers the same JSON contract.</summary>
public sealed class FixProposerFixture : IFixtureResponder
{
    public string Role => AgentRole.FixProposer.Name;

    public string Respond(ModelRequest r)
    {
        var ctx = (FixAgentContext)r.Context!;
        var contract = r.OutputSchema?["properties"]?["decision"] is not null;
        var corrected = r.User.Contains("Your answers were rejected", StringComparison.Ordinal);
        // Test hooks: an answer the app cannot use (until it is asked to correct it), and a finding that needs no change.
        if (contract && !corrected && ctx.Instruction.Contains("[sai-mẫu]", StringComparison.Ordinal))
            return "Tôi sẽ sửa bằng cách bỏ log debug { mode: \"FILTER\" } trong file.";
        if (contract && ctx.Instruction.Contains("[không-sửa]", StringComparison.Ordinal))
            return Json.Serialize(new
            {
                decision = "no_change", title = "Không cần sửa code", cause = "", steps = Array.Empty<string>(), testing = Array.Empty<string>(),
                reason = "Code hiện tại đúng với yêu cầu; chưa có bằng chứng lỗi khi chạy.", changes = Array.Empty<object>(),
                git = new { branch = "", commitMessage = "", prTitle = "", prBody = "" }, filesRead = ctx.Files.Keys.ToArray(),
            });
        var answer = Legacy(r, ctx);
        return contract ? Contract(answer, ctx) : answer;
    }

    /// <summary>The same proposal in the fix contract: decision, cause, steps, tests, edits that apply to the file as it is, Git texts.</summary>
    private static string Contract(string legacy, FixAgentContext ctx)
    {
        var a = Json.Deserialize<AgentReply?>(legacy, null);
        var changes = a?.Proposal?.Changes ?? [];
        if (a?.Proposal is null || changes.Count == 0)
            return Json.Serialize(new
            {
                decision = "needs_clarification", title = "Cần làm rõ hướng sửa", cause = "", steps = Array.Empty<string>(), testing = Array.Empty<string>(),
                reason = a?.Reply ?? "Chưa rõ cần sửa gì.", changes = Array.Empty<object>(), git = new { branch = "", commitMessage = "", prTitle = "", prBody = "" }, filesRead = a?.FilesRead ?? [],
            });
        var slug = Regex.Replace(a.Proposal.Title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return Json.Serialize(new
        {
            decision = "fix", title = a.Proposal.Title, cause = a.Reply,
            steps = changes.Select(c => $"Sửa {c.Path}.").ToArray(),
            testing = new[] { "Mở lại màn hình hoặc API liên quan và kiểm tra lỗi không còn.", "Chạy lại các kịch bản kiểm thử của repository." },
            reason = (string?)null,
            changes = changes.Select(c => c.Before is null
                ? (object)new { path = c.Path, edits = (object?)null, after = c.After }
                : new { path = c.Path, edits = (object?)new[] { new { find = c.Before, replace = c.After } }, after = (string?)null }).ToArray(),
            git = new { branch = $"fix/{(slug.Length == 0 ? "ai" : slug)}", commitMessage = $"fix: {a.Proposal.Title}", prTitle = $"fix: {a.Proposal.Title}", prBody = a.Reply },
            filesRead = a.FilesRead,
        });
    }

    private static string Legacy(ModelRequest r, FixAgentContext ctx)
    {
        var text = ctx.Instruction.ToLowerInvariant();
        // Fix proposals for a finding are code changes; keyword routing below is for Runbox chat requests.
        if (ctx.FindingTitle is not null && !(ctx.FindingTitle.Contains("Log debug", StringComparison.OrdinalIgnoreCase))) text = "sửa " + Regex.Replace(text, @"\b(test|mock|fixture|request|http|api|assertion)\w*", " ");
        var read = new List<string>();
        AgentProposal? p = null;
        string reply;
        if (ctx.FindingTitle is { } ft && ft.Contains("Log debug", StringComparison.OrdinalIgnoreCase) && ctx.FindingPath is { } fp && ctx.Files.TryGetValue(fp, out var src))
        {
            read.Add(fp);
            // Asked to finish leftover work too, it drops TODO notes.
            var todo = ctx.Instruction.Contains("TODO", StringComparison.OrdinalIgnoreCase);
            var kept = src.Split('\n').Where(l => !Regex.IsMatch(l, @"console\.(log|debug)\(|\bdebugger;") && !(todo && l.Contains("TODO", StringComparison.Ordinal))).ToArray();
            p = new AgentProposal("code", "Bỏ log debug", [new FileChange(fp, src, string.Join('\n', kept))], null);
            reply = $"Xóa lời gọi log debug trong {fp}. Không đổi hành vi nghiệp vụ.";
        }
        else if (text.Contains("mock"))
        {
            var empty = text.Contains("rỗng") || text.Contains("empty");
            var path = "mocks/groups.json";
            read.Add(path);
            p = new AgentProposal("mock", empty ? "Mock danh sách nhóm rỗng" : "Mock danh sách nhóm mẫu",
                [new FileChange(path, ctx.Files.GetValueOrDefault(path), empty ? "[]\n" : "[\n  { \"id\": \"g-1\", \"title\": \"Dữ kiện chung\", \"questions\": [] }\n]\n")], null);
            reply = $"Đề xuất {p.Title.ToLowerInvariant()} tại {path}. Server của ứng dụng đọc thư mục mocks/ nên cần khởi động lại để áp dụng.";
        }
        else if (text.Contains("test") || text.Contains("assertion") || text.Contains("kiểm thử"))
        {
            var path = "tests/runbox/toolbar-390.scenario.json";
            var scenario = new
            {
                name = "Nút Thêm nhóm hiển thị đủ ở 390 px", route = "/exercises/new", viewport = new[] { 390, 844 },
                steps = new object[] { new { action = "expectVisibleInViewport", selector = "[data-testid=add-group]", name = "Nút Thêm nhóm không bị che hoặc cắt" } },
            };
            p = new AgentProposal("test", "Assertion: nút Thêm nhóm vẫn hiển thị ở 390 px", [new FileChange(path, ctx.Files.GetValueOrDefault(path), Json.Serialize(scenario) + "\n")], null);
            reply = $"Thêm kịch bản kiểm thử {path} với assertion vị trí và vùng nhấn của nút Thêm nhóm tại viewport 390 px.";
        }
        else if (text.Contains("fixture"))
        {
            var path = "fixtures/exercise.json";
            p = new AgentProposal("fixture", "Fixture bài tập có 3 nhóm", [new FileChange(path, ctx.Files.GetValueOrDefault(path), "{\n  \"title\": \"Bài luyện tập\",\n  \"groups\": 3\n}\n")], null);
            reply = $"Tạo fixture {path} để dựng sẵn bài tập có ba nhóm.";
        }
        else if (text.Contains("request") || text.Contains("http") || text.Contains("api"))
        {
            p = new AgentProposal("request", "POST /api/groups mẫu", null, new HttpExchangeRequest("POST", "/api/groups", new() { ["Content-Type"] = "application/json" }, "{\n  \"title\": \"Nhóm đọc hiểu\",\n  \"sharedContext\": \"Đọc đoạn văn và chọn đáp án.\"\n}"));
            reply = "Điền sẵn request tạo nhóm mới. Sửa tham số trong tab HTTP rồi bấm Gửi.";
        }
        else if (Regex.IsMatch(text, "sửa|wrap|tràn|fix|390|che|cắt|xuống dòng"))
        {
            var (path, content) = ctx.Files.FirstOrDefault(f => f.Key.EndsWith(".css") && Regex.IsMatch(f.Value, @"\.toolbar\s*\{[^}]*display:\s*flex"));
            // Like a model would: search the repository with the tools, then read the file it found.
            if (path is null && r.OnTool is not null && ctx.Load is not null)
            {
                var hits = r.OnTool("search_code", JsonSerializer.SerializeToElement(new { query = ".toolbar {" }), default).GetAwaiter().GetResult();
                foreach (var hit in hits.Split('\n').Select(l => l.Split(':')[0]).Where(x => x.EndsWith(".css")).Distinct())
                    if (ctx.Load(hit).GetAwaiter().GetResult() is { } c && Regex.IsMatch(c, @"\.toolbar\s*\{[^}]*display:\s*flex")) { (path, content) = (hit, c); break; }
            }
            read.AddRange(ctx.Files.Keys.Where(k => k.EndsWith(".css")));
            if (path is null) { reply = "Không tìm thấy quy tắc CSS của toolbar trong workspace nên chưa đề xuất thay đổi. Hãy chỉ rõ file cần sửa."; }
            else if (Regex.IsMatch(content, @"\.toolbar\s*\{[^}]*flex-wrap"))
            {
                reply = $"{path} đã có flex-wrap. Vấn đề có thể nằm ở chiều rộng cố định của nút — cần xem thêm.";
            }
            else
            {
                var after = Regex.Replace(content, @"(\.toolbar\s*\{[^}]*display:\s*flex;)", "$1\n  flex-wrap: wrap;");
                p = new AgentProposal("code", "Cho toolbar xuống dòng ở màn hẹp", [new FileChange(path, content, after)], null);
                reply = $"Thêm flex-wrap: wrap cho .toolbar trong {path}. Thay đổi chỉ trong CSS nên preview cập nhật nóng, không cần khởi động lại.";
            }
        }
        else reply = "Mình có thể chỉnh code nháp, thêm test/assertion, tạo mock, chỉnh fixture hoặc tạo request mẫu. Hãy mô tả thay đổi bạn muốn thử.";
        // Runbox chat asks for prose then the marker and JSON (so the reply can stream); fix proposals ask for JSON.
        if (r.System.Contains(RunboxChatHandler.Marker)) return $"{reply}\n{RunboxChatHandler.Marker}\n{Json.Serialize(new { proposal = p, filesRead = read })}";
        return Json.Serialize(new AgentReply(reply, p, read));
    }
}

public sealed class RunboxOptions
{
    /// <param name="Idle">A session stops after this long without anything done in it (default 30 minutes).</param>
    /// <param name="ViewerGrace">A view that stops reporting (tab crashed, phone asleep) is dropped after this long.</param>
    /// <param name="LeaveGrace">With no view left, the session stops after this long: a reload or a second tab can take over.</param>
    /// <param name="FirstViewGrace">Time for the page that opened the session to report for the first time.</param>
    public sealed record Lifecycle(TimeSpan Idle, TimeSpan ViewerGrace, TimeSpan LeaveGrace, TimeSpan FirstViewGrace);

    public static Lifecycle Of(IConfiguration c) => new(
        TimeSpan.FromMinutes(Math.Clamp(c.GetValue("Runbox:IdleMinutes", 30), 1, 240)),
        TimeSpan.FromSeconds(c.GetValue("Runbox:ViewerGraceSeconds", 180)),
        TimeSpan.FromSeconds(c.GetValue("Runbox:LeaveGraceSeconds", 600)),
        TimeSpan.FromSeconds(c.GetValue("Runbox:FirstViewerGraceSeconds", 600)));
}

/// <summary>Runbox lifecycle on the server runner: start, apply/revert (hot reload or restart), terminal, HTTP, stop and cleanup.</summary>
public sealed class RunboxEngine(IServiceScopeFactory scopes, RunboxLive live, RunboxEvents events, IRunner runner, IClock clock, ILogger<RunboxEngine> log)
{
    public async Task StartAsync(Guid sessionId, List<FileChange>? changes, RuntimeConfig? initialConfig = null)
    {
        using var subject = AgentSubject.Use($"runbox:{sessionId}");
        var st = live.Sessions.GetOrAdd(sessionId, _ => new RunboxLive.State());
        var ct = st.Lifetime.Token;
        (Guid RepoId, DateTimeOffset StartedAt)? setup = null;
        var draftSession = false;
        await st.Gate.WaitAsync();
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var scope = scopes.CreateScope())
            {
                var sp = scope.ServiceProvider;
                var session = await sp.GetRequiredService<ExecutionDbContext>().Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId, ct);
                if (session.Status == "Ended")
                {
                    live.Sessions.TryRemove(new KeyValuePair<Guid, RunboxLive.State>(sessionId, st));
                    return;
                }
                var repo = await sp.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().FirstAsync(r => r.Id == session.RepoId, ct);
                var gitUser = sp.GetRequiredService<CurrentUserAccessor>();
                gitUser.UserId = session.OwnerUserId;
                gitUser.OrgId = session.OrgId;
                gitUser.IsAuthenticated = true;
                if (session.DataMode == "configured")
                {
                    await sp.GetRequiredService<PersonalRuntimeInputs>().EstablishOwnerAsync(new(session.OrgId, session.RepoId, session.OwnerUserId), gitUser, ct);
                    var auth = sp.GetRequiredService<RepoAuthorizer>();
                    await auth.RequireAsync(session.RepoId, RepoAction.Operate, ct);
                    await auth.RequireAsync(session.RepoId, RepoAction.RunboxEnv, ct);
                }
                if (!st.Loaded)
                {
                    await events.AppendAsync(sessionId, Channels.Env, "env.preparing", new { message = "Đang tải mã nguồn cho workspace cô lập." });
                    if (session.CommitSha == "")
                    {
                        session.CommitSha = await sp.GetRequiredService<AccessDbContextAccessor>().BranchHeadAsync(repo, sp.GetServices<PrQuality.Projects.Git.IGitHost>(), ct)
                            ?? throw AppException.Conflict("runbox_branch_missing", "Không tìm thấy commit của nhánh mặc định.");
                        var sessions = sp.GetRequiredService<ExecutionDbContext>();
                        sessions.Sessions.Attach(session).Property(x => x.CommitSha).IsModified = true;
                        await sessions.SaveChangesAsync(ct);
                    }
                    st.Files = await RetryStartAsync(sessionId, () => sp.GetRequiredService<WorkspaceBuilder>().FilesAsync(repo, session.CommitSha, changes, ct), ct);
                    st.Config = initialConfig ?? new RuntimeConfig();
                    st.Loaded = true;
                }
                draftSession = session.SolutionId is not null;
                var envs = sp.GetRequiredService<RunboxEnvironments>();
                var (profile, _) = await envs.ProfileAsync(repo.Id, ct);
                if (!st.ConfigPrepared && session.DataMode != "profile")
                {
                    await events.AppendAsync(sessionId, Channels.Env, "env.setup", new { message = "Tôi đang phân tích cách chạy dự án tại commit đã chọn." });
                    var setupContext = RunboxEnvironments.SetupContext(repo, st.Files) with { UseMocks = session.DataMode == "mock" };
                    var analysisFailed = false;
                    var proposal = await RetryStartAsync(sessionId, async () =>
                    {
                        try { return await sp.GetRequiredService<RunboxEnvAgent>().ProposeAsync(repo.OrgId, repo.Id, setupContext, ct); }
                        catch (Exception ex) when (ex is AiOutputException or TransientAiException && RunboxFallback.Detect(st.Files) is not null)
                        {
                            await events.AppendAsync(sessionId, Channels.Env, "env.setup", new { message = $"Agent chưa phân tích được dự án ({ex.Message}); dùng lệnh chạy phát hiện tự động, các kết nối ra ngoài chưa được kiểm tra giả lập." });
                            analysisFailed = true;
                            return new EnvProposal { Supported = false, Reason = "Không nhận được hồ sơ phù hợp." };
                        }
                    }, ct);
                    if (proposal.Dependencies is { Count: > 0 } deps)
                        await events.AppendAsync(sessionId, Channels.Env, "env.dependencies", new
                        {
                            message = "Dịch vụ của dự án: " + string.Join("; ", deps.Select(d => $"{d.Name} → {d.Handling switch { "local" => "chạy trong runner với dữ liệu giả lập", "mock" => "giả lập HTTP", "builtin" => "chế độ giả lập có sẵn", "not_needed" => "không cần", _ => "không giả lập được" }}")),
                            dependencies = deps,
                        });
                    // Synthetic data only: an explicit "cannot run" or a connection that cannot be mocked stops here, before install.
                    if (session.DataMode == "mock" && !analysisFailed && MockCoverage.Blocker(proposal) is { } blocked)
                        throw AppException.Conflict("runbox_unmockable", blocked);
                    st.Config = (proposal.Supported && proposal.Profile is not null
                        ? RunboxProfiles.FromJson(proposal.Profile, st.Config)
                        : RunboxFallback.Detect(st.Files) ?? (RunboxProfiles.IsConfigured(profile.ConfigJson) ? st.Config : null))
                        ?? throw AppException.Conflict("runbox_runtime_missing", proposal.Reason ?? "Chưa xác định được lệnh chạy phù hợp cho dự án.");
                    if (session.DataMode == "configured")
                    {
                        st.Trial = new RunboxTrial();
                        st.Config = st.Trial.ConfigureProfile(st.Config, st.Files, proposal.RequiredVariables ?? []);
                        await sp.GetRequiredService<PersonalRuntimeInputs>().LoadAsync(new(session.OrgId, session.RepoId, session.OwnerUserId), st.Trial, ct);
                    }
                    else
                    {
                        st.Config.SecretEnv = [];
                        st.Config.ResolvedSecrets = [];
                        st.Config.BrowserRoles = [];
                    }
                    st.ConfigPrepared = true;
                }
                var env = await envs.GetAsync(repo, ct);
                // First Runbox of the repository: the agent sets the environment up once; later sessions reuse it.
                if (!st.ConfigPrepared && env.Status != "ready" && !RunboxProfiles.IsConfigured(profile.ConfigJson))
                {
                    await events.AppendAsync(sessionId, Channels.Env, "env.setup", new { message = "Tôi đang đọc dự án để thiết lập môi trường chạy thử lần đầu." });
                    if (env.Status == "setting_up" && env.SetupStartedAt > clock.UtcNow.AddMinutes(-30))
                        throw new RunnerBusyException();
                    env.Status = "setting_up";
                    env.SetupStartedAt = clock.UtcNow;
                    await sp.GetRequiredService<ExecutionDbContext>().SaveChangesAsync(ct);
                    setup = (repo.Id, env.SetupStartedAt.Value);
                    var proposed = await RetryStartAsync(sessionId, () => RunboxSetupHandler.Propose(
                        envs, sp.GetRequiredService<RunboxEnvAgent>(), repo, st.Files, session.OwnerUserId, ct,
                        mockOnly: !MockCoverage.ConfiguredAllowed(sp.GetRequiredService<IConfiguration>())), ct);
                    if (proposed is null)
                    {
                        var latest = await sp.GetRequiredService<ExecutionDbContext>().Environments.AsNoTracking().FirstAsync(e => e.RepoId == repo.Id);
                        var reason = Json.Deserialize(latest.HistoryJson, new System.Text.Json.Nodes.JsonArray()).FirstOrDefault()?["summary"]?.ToString();
                        throw new InvalidOperationException(reason ?? "Dự án chưa chạy được trong Runbox.");
                    }
                    st.Config = proposed;
                    await events.AppendAsync(sessionId, Channels.Env, "env.profile", new { message = $"Đã thiết lập: {proposed.Runtime ?? "ứng dụng"} · {proposed.Mocks.Count} mock", proposed.InstallCommand, proposed.BuildCommand, proposed.StartCommand, mocks = proposed.Mocks.Count });
                }
            }
            if (st.Trial?.Missing().Count > 0)
            {
                await RequestInputsAsync(sessionId, st.Trial);
                return;
            }
            st.Workspace = $"rb-{sessionId:N}";
            await RetryStartAsync(sessionId, async () =>
            {
                await runner.PrepareAsync(st.Workspace, st.Files, st.Config, ct);
                try { await BootAsync(sessionId, st, "Khởi động ứng dụng"); }
                catch (RunboxBootFailed ex) when (ex.Infrastructure && st.Config.RunnerKind != "vm" && runner is HybridRunner)
                {
                    await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message = "Runner hiện tại thiếu tài nguyên. Tôi thử lại trên runner VM." });
                    await runner.DestroyAsync(st.Workspace, CancellationToken.None);
                    st.Config = st.Config.With(c => c.RunnerKind = "vm");
                    await runner.PrepareAsync(st.Workspace, st.Files, st.Config, ct);
                    await BootAsync(sessionId, st, "Khởi động ứng dụng trên runner VM");
                }
                catch (Exception ex) when (RetryAdvisor.IsTransient(ex) && !ct.IsCancellationRequested)
                {
                    await runner.DestroyAsync(st.Workspace, CancellationToken.None);
                    throw;
                }
                return true;
            }, ct);
            if (draftSession && setup is { } pending)
                await EndSetupAsync(pending, "Đã thử môi trường trên bản nháp.", "none");
        }
        catch (RunboxNeedsInputs)
        {
            try { await runner.DestroyAsync(st.Workspace, CancellationToken.None); }
            catch (Exception ex) { log.LogWarning(ex, "Could not release waiting Runbox {Id}", sessionId); }
            st.Workspace = "";
            if (st.Trial!.Missing().Count > 0) await RequestInputsAsync(sessionId, st.Trial);
            else _ = Task.Run(() => StartAsync(sessionId, null));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (setup is { } pending) await EndSetupAsync(pending, "Đã dừng thiết lập runner khi đóng Runbox.");
        }
        catch (Exception ex)
        {
            if (setup is { } pending) await EndSetupAsync(pending, ex.Message);
            if (st.Trial is null) log.LogWarning(ex, "Runbox {Id} failed to start", sessionId);
            else log.LogWarning("Configured Runbox {Id} failed to start: {ErrorType}", sessionId, ex.GetType().Name);
            await SetStatus(sessionId, "Failed");
            if (!string.IsNullOrEmpty(st.Workspace))
            {
                try { await runner.DestroyAsync(st.Workspace, CancellationToken.None); }
                catch (Exception cleanup) { log.LogWarning(cleanup, "Could not clean failed Runbox {Id}", sessionId); }
                st.Workspace = "";
            }
            // A failed boot already reported its reason (code error or unresolved environment) one line above: do not repeat it.
            await events.AppendAsync(sessionId, Channels.Env, "env.failed", new { code = (ex as AppException)?.Code,
                message = ex is RunboxBootFailed ? ex.Message : st.Trial is { } trial ? trial.Redact(ex.Message) : ex.Message });
        }
        finally { st.Gate.Release(); }
    }

    private sealed class RunboxNeedsInputs : Exception;

    private async Task RequestInputsAsync(Guid sessionId, RunboxTrial trial)
    {
        await SetStatus(sessionId, "WaitingInput");
        await events.AppendAsync(sessionId, Channels.Env, "env.inputs_required", new { fields = trial.Missing() });
    }

    public async Task SupplyAsync(Guid sessionId, Dictionary<string, string> values, DateTimeOffset? expiresAt)
    {
        var st = live.Sessions.GetValueOrDefault(sessionId) ?? throw AppException.Conflict("runbox_inactive", "Phiên chạy thử không còn khả dụng.");
        await st.Gate.WaitAsync(st.Lifetime.Token);
        try
        {
            using var scope = scopes.CreateScope();
            var session = await scope.ServiceProvider.GetRequiredService<ExecutionDbContext>().Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
            if (session.Status != "WaitingInput" || st.Trial is not { } trial)
                throw AppException.Conflict("runbox_not_waiting", "Phiên này hiện không chờ cấu hình.");
            var store = scope.ServiceProvider.GetRequiredService<PersonalRuntimeInputs>();
            var key = new PersonalRuntimeScope(session.OrgId, session.RepoId, session.OwnerUserId);
            await store.SaveAsync(key, trial.Missing(), values, expiresAt, st.Lifetime.Token);
            await store.LoadAsync(key, trial, st.Lifetime.Token);
            if (trial.Missing().Count > 0)
            {
                await RequestInputsAsync(sessionId, trial);
                return;
            }
            await SetStatus(sessionId, "Restarting");
            await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message = "Đã nhận cấu hình. Tôi sẽ chạy thử lại." });
            _ = Task.Run(() => StartAsync(sessionId, null));
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>
    /// Runs a start step, automatically recovering from known temporary runner failures before asking for a decision.
    /// </summary>
    private async Task<T> RetryStartAsync<T>(Guid sessionId, Func<Task<T>> action, CancellationToken ct)
    {
        // Notes from the runner (starting the VM, waiting for a place on it) go to this session's log.
        using var notice = RunnerNotice.Use(text => events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message = text }));
        var previous = new List<string>();
        for (var attempt = 1; ; attempt++)
        {
            try { return await action(); }
            catch (Exception ex) when (RetryAdvisor.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                await DecideAsync(sessionId, ex, attempt, previous, ct);
            }
        }
    }

    /// <summary>Has the agent read a failure, then waits for the person's choice. Returns to try again; throws to stop.</summary>
    private async Task DecideAsync(Guid sessionId, Exception ex, int attempt, List<string> previous, CancellationToken ct)
    {
        var st = live.Sessions.GetValueOrDefault(sessionId) ?? throw new RunboxRetryStopped(RetryAdvisor.Reason(ex));
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var advisor = sp.GetRequiredService<RetryAdvisor>();
        var session = await sp.GetRequiredService<ExecutionDbContext>().Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId, ct);
        var max = await advisor.MaxRetriesAsync(ct);
        var reason = RetryAdvisor.Reason(ex);
        if (st.Trial is { } trial) reason = trial.Redact(reason);
        if (RetryAdvisor.AutomaticDelay(ex, attempt, max) is { } delay)
        {
            previous.Add($"lần {attempt}: {reason}");
            await SetStatus(sessionId, "Restarting");
            await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new
            { message = $"{reason}. Tôi sẽ tự thử lại sau {RetryAdvisor.Describe(delay)} (lần {attempt + 1}/{max + 1})." });
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            return;
        }
        var boot = ex as RunboxBootFailed;
        var facts = new FailureFacts(boot is null ? "runner" : "boot", reason, boot?.Step, boot?.LogTail, attempt, max, previous, runner.Id);
        await events.AppendAsync(sessionId, Channels.Env, "env.diagnosing", new { message = $"{reason}. Tôi đang phân tích lỗi để đề xuất hướng tiếp theo." });
        var advice = await advisor.AdviseAsync(session.OrgId, session.RepoId, facts, ct);
        previous.Add($"lần {attempt}: {reason} — {advice.Summary}");
        if (advice.Action == "stop")
            throw new RunboxRetryStopped(advice.AdminAction is { Length: > 0 } who ? $"{advice.Summary} {who}" : advice.Summary);

        var decision = RetryDecision.From(advice, facts, clock.UtcNow, advisor.DecisionTimeout);
        var choice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        st.Decision = decision;
        st.DecisionChoice = choice;
        try
        {
            await SetStatus(sessionId, "WaitingDecision");
            await events.AppendAsync(sessionId, Channels.Env, "env.decision_required", new { message = decision.Summary, decision });
            var timeout = decision.ExpiresAt - clock.UtcNow;
            var picked = await Task.WhenAny(choice.Task, Task.Delay(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero, ct)) == choice.Task ? choice.Task.Result : null;
            ct.ThrowIfCancellationRequested();
            switch (picked)
            {
                case null:
                    throw new RunboxRetryStopped($"Không ai chọn hướng tiếp theo trong {Math.Round(advisor.DecisionTimeout.TotalMinutes)} phút nên tôi đã dừng phiên. Lỗi: {decision.Summary}");
                case RetryDecision.Stop:
                    throw new RunboxRetryStopped($"Đã dừng theo lựa chọn của bạn. Lỗi: {decision.Summary}");
                case RetryDecision.WaitRetry:
                    await SetStatus(sessionId, "Restarting");
                    await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message = $"Bạn chọn chờ {RetryAdvisor.Describe(decision.WaitSeconds)} rồi thử lại (lần {attempt + 1}/{max + 1})." });
                    await Task.Delay(TimeSpan.FromSeconds(decision.WaitSeconds), ct);
                    break;
                default:
                    await SetStatus(sessionId, "Restarting");
                    await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message = $"Bạn chọn thử lại ngay (lần {attempt + 1}/{max + 1})." });
                    break;
            }
        }
        finally
        {
            st.Decision = null;
            st.DecisionChoice = null;
        }
    }

    /// <summary>The person's choice for a session waiting on a failure.</summary>
    public async Task ChooseAsync(Guid sessionId, string choice, Guid userId)
    {
        if (choice is not (RetryDecision.WaitRetry or RetryDecision.RetryNow or RetryDecision.Stop))
            throw AppException.BadRequest("invalid_choice", "Lựa chọn không hợp lệ.");
        var st = live.Sessions.GetValueOrDefault(sessionId);
        if (st?.Decision is not { } decision || st.DecisionChoice is not { } pending || !pending.TrySetResult(choice))
            throw AppException.Conflict("runbox_not_deciding", "Phiên này hiện không chờ bạn chọn.");
        decision.Choice = choice;
        decision.ChosenBy = userId;
        await events.AppendAsync(sessionId, Channels.Env, "env.decision_made", new { choice, message = decision.Options.First(o => o.Id == choice).Label });
    }

    private async Task EndSetupAsync((Guid RepoId, DateTimeOffset StartedAt) setup, string message, string status = "failed")
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            var env = await db.Environments.FirstOrDefaultAsync(e => e.RepoId == setup.RepoId && e.Status == "setting_up");
            if (env?.SetupStartedAt is not { } started || Math.Abs((started - setup.StartedAt).Ticks) >= TimeSpan.TicksPerMicrosecond) return;
            await scope.ServiceProvider.GetRequiredService<RunboxEnvironments>().RecordAsync(setup.RepoId, "setup",
                status == "none", "setup", message, null, null, status, null, null, CancellationToken.None);
        }
        catch (Exception ex) { log.LogWarning(ex, "Could not record end of Runbox setup for {RepoId}", setup.RepoId); }
    }

    /// <summary>Starts the app with the repository's profile; environment problems are repaired by the agent, code errors reported.</summary>
    private async Task BootAsync(Guid sessionId, RunboxLive.State st, string message)
    {
        var ct = st.Lifetime.Token;
        ct.ThrowIfCancellationRequested();
        st.AppStarted = false;
        await SetStatus(sessionId, "Restarting");
        await events.AppendAsync(sessionId, Channels.Env, "env.restarting", new { message });
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var session = await sp.GetRequiredService<ExecutionDbContext>().Sessions.AsNoTracking().FirstAsync(x => x.Id == sessionId);
        var repo = await sp.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().FirstAsync(r => r.Id == session.RepoId);
        // A draft or an edited workspace is the session's own code: its failures never mark the repository's environment.
        var draft = session.SolutionId is not null || session.WorkspaceVersion > 1 || session.DataMode != "profile";
        using var subject = AgentSubject.Use($"runbox:{sessionId}");
        var outcome = await sp.GetRequiredService<RunboxEnvRunner>().RunAsync(repo, st.Workspace, st.Config, st.Files, session.OwnerUserId,
            (type, payload) => events.AppendAsync(sessionId, Channels.Env, type, payload),
            (source, stream, line) => events.AppendAsync(sessionId, Channels.Env, "env.output", new { stream, text = line, source }),
            await sp.GetRequiredService<RetryAdvisor>().MaxRetriesAsync(ct), ct, draft, st.Trial);
        ct.ThrowIfCancellationRequested();
        st.Config = outcome.Config;
        st.AppStarted = outcome.Ok;
        if (st.Trial is { } trial && outcome.Diagnosis?.MissingVariables is { Count: > 0 } missing)
        {
            var store = sp.GetRequiredService<PersonalRuntimeInputs>();
            var key = new PersonalRuntimeScope(session.OrgId, session.RepoId, session.OwnerUserId);
            await store.InvalidateAsync(key, trial, missing, ct);
            trial.Add(missing, "startup");
            var before = trial.Missing().Count;
            await store.LoadAsync(key, trial, ct);
            if (before > 0) throw new RunboxNeedsInputs();
        }
        if (!outcome.Ok) throw new RunboxBootFailed(outcome.Diagnosis?.Summary is { Length: > 0 } s ? s : outcome.Last.Message, outcome.Diagnosis?.Kind == "infrastructure",
            outcome.Last.Step, st.Trial is null ? outcome.Last.LogTail : null);
        // The demo frame opens on the data that reproduced the finding.
        if (ExecutionEndpoints.DemoOf(session) is { Mocks.Count: > 0 } demo)
            await RunboxEnvEndpoints.ApplyMocksAsync(runner, st, demo.Mocks!.ToDictionary(m => m.Key, m => (string?)m.Value));
        await SetStatus(sessionId, "Ready");
        await events.AppendAsync(sessionId, Channels.Env, "env.ready", new { message = outcome.Last.UsedCache ? "Readiness đạt · dùng lại thư viện đã cài" : "Readiness đạt", readinessPath = st.Config.ReadinessPath });
        if (session.DataMode != "configured" && Json.Deserialize(session.GuideJson, new RunboxGuide()).Status == "pending") _ = Task.Run(() => GuideAsync(sessionId));
    }

    /// <summary>Asks the agent which screens/APIs show this pull request's changes, and stores them on the session.</summary>
    public async Task GuideAsync(Guid sessionId)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ExecutionDbContext>();
            var s = await db.Sessions.FirstAsync(x => x.Id == sessionId);
            s.GuideJson = Json.Serialize(new RunboxGuide { Status = "generating" });
            await db.SaveChangesAsync();
            var projects = sp.GetRequiredService<ProjectsDbContext>();
            var pr = s.PrId is { } prId ? await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prId) : null;
            var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == s.RepoId);
            var changed = pr is { Number: > 0 } ? await sp.GetRequiredService<AccessDbContextAccessor>().PullFilesAsync(repo, pr.Number, sp.GetServices<PrQuality.Projects.Git.IGitHost>(), CancellationToken.None) : [];
            var st = live.Sessions.GetValueOrDefault(sessionId);
            var content = changed.Where(p => st?.Files.ContainsKey(p) == true).Take(8).ToDictionary(p => p, p => st!.Files[p].Length > 4000 ? st.Files[p][..4000] : st.Files[p]);
            using var guideSubject = AgentSubject.Use($"runbox:{s.Id}");
            var targets = await sp.GetRequiredService<RunboxEnvAgent>().GuideAsync(s.OrgId, s.RepoId, new EnvGuideContext(RunboxProfiles.Public(st?.Config ?? new RuntimeConfig()), pr?.Title ?? repo.FullName, pr?.Body ?? "", changed, content), CancellationToken.None);
            s.GuideJson = Json.Serialize(new RunboxGuide { Status = "ready", Targets = targets, CreatedAt = clock.UtcNow });
            await db.SaveChangesAsync();
            await events.AppendAsync(sessionId, Channels.Activity, "guide.ready", new { targets = targets.Count });
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Runbox guide for {Id} failed", sessionId);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            if (await db.Sessions.FirstOrDefaultAsync(x => x.Id == sessionId) is { } s)
            {
                s.GuideJson = Json.Serialize(new RunboxGuide { Status = "failed", Error = ex is TransientAiException or AppException ? ex.Message
                    : ex is AiOutputException ao ? $"AI trả danh sách chỗ cần xem không đúng mẫu sau {ao.Attempts} lần: {string.Join("; ", ao.Errors.Take(3))}" : "Không tạo được danh sách chỗ cần xem." });
                await db.SaveChangesAsync();
            }
            await events.AppendAsync(sessionId, Channels.Activity, "guide.failed", new { message = ex.Message });
        }
    }

    private async Task SetStatus(Guid id, string status, Action<RunboxSession>? also = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var s = await db.Sessions.FirstAsync(x => x.Id == id);
        if (s.Status == "Ended") return;
        s.Status = status; also?.Invoke(s);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { } // Ending the session wins over updates from its workspace.
    }

    /// <summary>Applies or reverts file changes, bumps the workspace version, then hot-reloads or rebuilds/restarts and checks readiness.</summary>
    public async Task<(int Version, string Mode)> ChangeFilesAsync(Guid sessionId, List<FileChange> changes, bool revert, string label)
    {
        var st = live.Sessions.GetValueOrDefault(sessionId) ?? throw AppException.Conflict("runbox_not_running", "Môi trường của phiên không chạy trên runner này.");
        var ct = st.Lifetime.Token;
        await st.Gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var currentFiles = await runner.ReadFilesAsync(st.Workspace, changes.Select(c => c.Path), ct);
            foreach (var c in changes)
            {
                var current = currentFiles.GetValueOrDefault(c.Path);
                var expected = revert ? c.After : c.Before;
                if (Normalize(current) != Normalize(expected))
                    throw AppException.Conflict("workspace_conflict", $"{c.Path} đã thay đổi so với bản nháp. Hoàn tác thay đổi sau trước.");
            }
            var writes = changes.Select(c => (c.Path, Content: revert ? c.Before : c.After)).ToList();
            await runner.WriteFilesAsync(st.Workspace, writes, ct);
            var snapshot = st.Files is WorkspaceSnapshot original
                ? new WorkspaceSnapshot { BinaryFiles = new(original.BinaryFiles), ExecutableFiles = new(original.ExecutableFiles) }
                : new WorkspaceSnapshot();
            foreach (var item in st.Files) snapshot.Add(item.Key, item.Value);
            foreach (var (path, content) in writes)
            {
                snapshot.BinaryFiles.Remove(path);
                if (content is null)
                {
                    snapshot.Remove(path);
                    snapshot.ExecutableFiles.Remove(path);
                }
                else snapshot[path] = content;
            }
            st.Files = snapshot;
            int version = 0;
            await SetStatus(sessionId, "Restarting", s => { s.WorkspaceVersion++; version = s.WorkspaceVersion; });
            var hot = changes.All(c => st.Config.HotReloadGlobs.Any(g => Glob.Match(g, c.Path))) || changes.All(c => c.Path.StartsWith("tests/"));
            await events.AppendAsync(sessionId, Channels.Activity, revert ? "change.reverted" : "change.applied", new { label, files = changes.Select(c => c.Path), mode = hot ? "hot" : "restart" }, version);
            if (hot)
            {
                await SetStatus(sessionId, "Ready");
                await events.AppendAsync(sessionId, Channels.Env, "env.hot_reload", new { message = $"Cập nhật nóng xong · phiên bản v{version}", files = changes.Select(c => c.Path) }, version);
                return (version, "hot");
            }
            await BootAsync(sessionId, st, $"Áp dụng thay đổi cần khởi động lại · v{version}");
            return (version, "restart");
        }
        finally { st.Gate.Release(); }
    }

    private static string? Normalize(string? s) => s?.Replace("\r\n", "\n").TrimEnd();

    public async Task StopAsync(Guid sessionId, string reason)
    {
        live.Sessions.TryGetValue(sessionId, out var st);
        st?.Lifetime.Cancel();
        if (st is not null) await st.Gate.WaitAsync();
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            var session = await db.Sessions.FirstOrDefaultAsync(x => x.Id == sessionId);
            if (session is null || session.Status == "Ended") return;
            session.Status = "Ended"; session.EndReason = reason; session.EndedAt = clock.UtcNow;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                await db.Entry(session).ReloadAsync();
                if (session.Status == "Ended") return;
                session.Status = "Ended"; session.EndReason = reason; session.EndedAt = clock.UtcNow;
                await db.SaveChangesAsync();
            }
            await events.AppendAsync(sessionId, Channels.Env, "session.ended", new { reason });
        }
        finally
        {
            live.Presences.TryRemove(sessionId, out _);
            if (st is not null)
            {
                if (st.Workspace != "")
                {
                    try { await runner.DestroyAsync(st.Workspace, CancellationToken.None); }
                    catch (Exception ex) { log.LogWarning(ex, "Could not remove workspace of Runbox {Id}", sessionId); }
                    st.Workspace = "";
                }
                live.Sessions.TryRemove(new KeyValuePair<Guid, RunboxLive.State>(sessionId, st));
                st.Gate.Release();
            }
        }
        log.LogInformation("Runbox {Id} ended: {Reason}", sessionId, reason);
    }
}

/// <summary>Stops sessions nobody has open any more (every view left) or in which nothing was done for 30 minutes.</summary>
public sealed class RunboxReaper(IServiceScopeFactory scopes, RunboxLive live, IConfiguration config, IClock clock, ILogger<RunboxReaper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // After a restart this runner holds no live processes: end its open sessions and remove orphaned workspaces.
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
            var runner = scope.ServiceProvider.GetRequiredService<IRunner>();
            var engine = scope.ServiceProvider.GetRequiredService<RunboxEngine>();
            foreach (var s in await db.Sessions.AsNoTracking().Where(s => s.Status != "Ended" && s.RunnerId == runner.Id).ToListAsync(stop))
                await engine.StopAsync(s.Id, "runner_restarted");
            await runner.ResetAsync(stop);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "Startup cleanup failed"); }

        // Presence is in memory, so the usual check touches no database; open sessions this process has no presence for
        // (none should exist) are ended by an occasional database check.
        var dbCheck = TimeSpan.FromMinutes(config.GetValue("Runbox:IdleCheckMinutes", 30));
        var lastCheck = clock.UtcNow;
        var tick = TimeSpan.FromSeconds(config.GetValue("Runbox:ReaperSeconds", 5));
        var options = RunboxOptions.Of(config);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var now = clock.UtcNow;
                var due = live.Presences.Select(kv => (Id: kv.Key, Reason: RunboxLive.Decide(kv.Value, now, options))).Where(x => x.Reason is not null).ToList();
                if (due.Count > 0 || now - lastCheck >= dbCheck)
                {
                    using var scope = scopes.CreateScope();
                    var engine = scope.ServiceProvider.GetRequiredService<RunboxEngine>();
                    foreach (var (id, reason) in due) await engine.StopAsync(id, reason!);
                    if (now - lastCheck >= dbCheck)
                    {
                        lastCheck = now;
                        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
                        var open = await db.Sessions.AsNoTracking().Where(s => s.Status != "Ended" && s.CreatedAt < now - options.FirstViewGrace).Select(s => s.Id).ToListAsync(stop);
                        foreach (var id in open.Where(id => !live.Presences.ContainsKey(id))) await engine.StopAsync(id, "left");
                    }
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "Reaper failed"); }
            await Task.Delay(tick, stop).ContinueWith(_ => { });
        }
    }
}
