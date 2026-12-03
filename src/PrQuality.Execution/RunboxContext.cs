using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Shared;

namespace PrQuality.Execution;

/// <summary>
/// What another module knows about a pull request (the review, the solutions), described as text for the Runbox agent.
/// Implemented by the modules that own the data, so Execution does not depend on them.
/// </summary>
public interface IPullContextSource
{
    /// <summary>Tool topic: "review" or "solutions".</summary>
    string Topic { get; }
    /// <param name="focus">Optional code (finding F-01, criterion R-1, solution label) to describe in full.</param>
    Task<string> DescribeAsync(Guid prId, string? focus, CancellationToken ct);
}

/// <summary>
/// Read-only tools that give the Runbox agent the whole working context of its session: the pull request on Git (description,
/// files, checks), what the platform found (criteria, findings, solutions), the session itself (status, environment,
/// mocks, changes) and its logs. Code of the running workspace is read with the repository tools.
/// </summary>
public sealed class RunboxContextTools(ExecutionDbContext db, ProjectsDbContext projects, PrQuality.Projects.Code.RepoCode code,
    IEnumerable<IPullContextSource> sources, RunboxLive live, RunboxSession session)
{
    private const int MaxChars = 12_000;

    public static readonly IReadOnlyList<AgentTool> Definitions =
    [
        new("get_pull_request", "The pull request on Git: title, description, author, branches, state, head commit, changed files with +/- counts, and CI checks of the head commit.",
            new Dictionary<string, object>(), []),
        new("get_review", "What the platform's review found for this pull request: acceptance criteria with verdicts, and findings with severity, status and location. Give a code (F-01, R-1) for the full detail of one.",
            new Dictionary<string, object> { ["code"] = new { type = "string", description = "Optional finding or criterion code" } }, []),
        new("get_solutions", "Fix options (solutions) proposed for the findings of this pull request, with their status, draft versions and checks.",
            new Dictionary<string, object> { ["label"] = new { type = "string", description = "Optional solution label (A, B…) for its full detail" } }, []),
        new("get_session", "This Runbox session: status, versions, the environment profile (install, build and start commands, environment variable names, mocks), and the changes proposed or applied so far.",
            new Dictionary<string, object>(), []),
        new("get_session_logs", "Latest log lines of this session (install, build, app output, terminal, HTTP calls, system events), newest last.",
            new Dictionary<string, object>
            {
                ["contains"] = new { type = "string", description = "Optional text the lines must contain (case-insensitive)" },
                ["limit"] = new { type = "integer", description = "Number of lines, default 80, at most 300" },
            }, []),
    ];

    public static bool Handles(string tool) => Definitions.Any(d => d.Name == tool);

    public async Task<string> RunAsync(string tool, JsonElement input, CancellationToken ct)
    {
        string? Str(string name) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Int(string name, int fallback) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : fallback;
        var text = tool switch
        {
            "get_pull_request" => await PullRequestAsync(ct),
            "get_review" => await FromSource("review", Str("code"), ct),
            "get_solutions" => await FromSource("solutions", Str("label"), ct),
            "get_session" => await SessionAsync(ct),
            "get_session_logs" => await LogsAsync(Str("contains"), Math.Clamp(Int("limit", 80), 1, 300), ct),
            _ => $"Unknown tool {tool}.",
        };
        return text.Length > MaxChars ? text[..MaxChars] + "\n…(truncated)" : text;
    }

    private async Task<string> FromSource(string topic, string? focus, CancellationToken ct) =>
        session.PrId is { } id && sources.FirstOrDefault(s => s.Topic == topic) is { } src ? await src.DescribeAsync(id, focus, ct) : $"No {topic} available.";

    private async Task<string> PullRequestAsync(CancellationToken ct)
    {
        var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.Id == session.PrId, ct);
        if (pr is null) return "This project trial runs the default branch and has no pull request.";
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == session.RepoId, ct);
        var sb = new StringBuilder();
        sb.AppendLine($"#{pr.Number} {pr.Title} ({pr.State}) by {pr.AuthorLogin}: {pr.HeadBranch} → {pr.BaseBranch}, head {pr.HeadSha[..Math.Min(7, pr.HeadSha.Length)]}, session commit {session.CommitSha[..Math.Min(7, session.CommitSha.Length)]}");
        sb.AppendLine($"Repository: {repo.Owner}/{repo.Name}. {pr.HtmlUrl}");
        sb.AppendLine("Description:").AppendLine(string.IsNullOrWhiteSpace(pr.Body) ? "(empty)" : pr.Body.Trim());
        try
        {
            var (server, host, gref) = await code.GitAsync(repo, ct);
            var files = await host.GetPullFilesAsync(server, gref, pr.Number, ct);
            sb.AppendLine($"Changed files ({files.Count}):");
            foreach (var f in files.Take(100)) sb.AppendLine($"- {f.Path} ({f.Status}, +{f.Additions}/-{f.Deletions})");
            var checks = await host.GetCheckRunsAsync(server, gref, pr.HeadSha, ct);
            sb.AppendLine(checks.Count == 0 ? "Checks: none." : "Checks:");
            foreach (var c in checks) sb.AppendLine($"- {c.Name}: {c.Status}{(c.Conclusion is null ? "" : $" / {c.Conclusion}")}{(string.IsNullOrWhiteSpace(c.Summary) ? "" : $" — {c.Summary}")}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { sb.AppendLine($"(Git could not be read: {ex.Message})"); }
        return sb.ToString();
    }

    private async Task<string> SessionAsync(CancellationToken ct)
    {
        var s = await db.Sessions.AsNoTracking().FirstAsync(x => x.Id == session.Id, ct);
        var sb = new StringBuilder();
        sb.AppendLine($"Session {s.Code}: {s.Status}, workspace v{s.WorkspaceVersion}, commit {s.CommitSha[..Math.Min(7, s.CommitSha.Length)]}" +
            (s.SolutionLabel is null ? "" : $", solution {s.SolutionLabel} draft v{s.DraftVersion}"));
        if (live.Sessions.GetValueOrDefault(s.Id) is { } st)
        {
            var rc = st.Config;
            sb.AppendLine($"Environment: runtime {rc.Runtime ?? "?"}, folder {rc.WorkDir ?? "/"}; install `{rc.InstallCommand}`; build `{rc.BuildCommand}`; start `{rc.StartCommand}` ({rc.Listen}), readiness {rc.ReadinessPath}.");
            if (rc.Env.Count > 0) sb.AppendLine($"Environment variables: {string.Join(", ", rc.Env.Select(kv => $"{kv.Key}={kv.Value}"))}");
            if (rc.SecretEnv.Count > 0) sb.AppendLine($"Secret variables (values hidden): {string.Join(", ", rc.SecretEnv.Keys)}");
            if (rc.Mocks.Count > 0) sb.AppendLine($"Mocks: {string.Join("; ", rc.Mocks.Select(m => $"{m.Id} {m.Method} {m.Path} → {m.Status}"))}");
            if (!string.IsNullOrWhiteSpace(rc.Notes)) sb.AppendLine($"Notes: {rc.Notes}");
        }
        else sb.AppendLine("The workspace is not running on this server.");
        var changes = await db.Changes.AsNoTracking().Where(c => c.SessionId == s.Id).OrderBy(c => c.CreatedAt).ToListAsync(ct);
        sb.AppendLine(changes.Count == 0 ? "Changes: none yet." : "Changes:");
        foreach (var c in changes) sb.AppendLine($"- {c.Code} [{c.Kind}] {c.Title}: {c.Status}{(c.AppliedVersion is { } v ? $" (v{v})" : "")} by {c.ProposedBy}");
        return sb.ToString();
    }

    private async Task<string> LogsAsync(string? contains, int limit, CancellationToken ct)
    {
        var types = new[] { "env.output", "log", "terminal.output", "http.exchange" };
        var rows = await db.Events.AsNoTracking().Where(e => e.SessionId == session.Id && (types.Contains(e.Type) || e.Type.StartsWith("env.") || e.Type == "session.ended"))
            .OrderByDescending(e => e.Seq).Take(2000).ToListAsync(ct);
        var lines = new List<string>();
        foreach (var e in rows)
        {
            using var doc = JsonDocument.Parse(e.PayloadJson);
            var p = doc.RootElement;
            string? Get(JsonElement el, string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? v.ToString() : null;
            var line = e.Type switch
            {
                "env.output" => $"[{Get(p, "source")}/{Get(p, "stream")}] {Get(p, "text")}",
                "log" => $"[{Get(p, "source")}/{Get(p, "level")}] {Get(p, "text")}",
                "terminal.output" => $"[terminal/{Get(p, "stream")}] {Get(p, "text")}",
                "http.exchange" => $"[http] {Get(p.TryGetProperty("request", out var rq) ? rq : default, "method")} {Get(p.TryGetProperty("request", out var rq2) ? rq2 : default, "path")} → {Get(p.TryGetProperty("response", out var rs) ? rs : default, "status")}",
                _ => $"[system] {e.Type} {Get(p, "message")}",
            };
            if (contains is not null && !line.Contains(contains, StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add($"{e.CreatedAt:HH:mm:ss} v{e.Version} {line}");
            if (lines.Count >= limit) break;
        }
        lines.Reverse();
        return lines.Count == 0 ? "No log lines." : string.Join('\n', lines);
    }

    /// <summary>The latest exchanges of the session's chat (oldest first), so a new message is answered in context.</summary>
    public static async Task<string> ChatHistoryAsync(ExecutionDbContext db, Guid sessionId, Guid currentMessage, int turns, CancellationToken ct)
    {
        var rows = await db.Events.AsNoTracking().Where(e => e.SessionId == sessionId && (e.Type == "chat.user" || e.Type == "chat.agent_done"))
            .OrderByDescending(e => e.Seq).Take(turns * 2 + 1).ToListAsync(ct);
        var lines = new List<string>();
        foreach (var e in rows.OrderBy(e => e.Seq))
        {
            using var doc = JsonDocument.Parse(e.PayloadJson);
            var p = doc.RootElement;
            if (e.Type == "chat.user" && p.TryGetProperty("id", out var id) && id.GetString() == currentMessage.ToString()) continue;
            var text = p.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            if (text.Length > 1500) text = text[..1500] + "…";
            lines.Add(e.Type == "chat.user" ? $"Developer: {text}" : $"You: {text}");
        }
        return string.Join('\n', lines);
    }
}
