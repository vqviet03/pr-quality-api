using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Projects.Code;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Realtime;

namespace PrQuality.Review;

public sealed class AgentAnswerPayload
{
    public Guid MessageId { get; set; }
    public string Question { get; set; } = "";
    public Guid? FindingId { get; set; }
    /// <summary>Project Q&amp;A: repositories the asker could read when asking.</summary>
    public List<Guid> RepoIds { get; set; } = [];
}

/// <summary>
/// Answers a question about a finding or about the user's projects in the background. The reply streams to the asker's open
/// tabs as it is written (text deltas keyed by the reply id); the finished answer, its sources and kind are then saved.
/// </summary>
public sealed class AgentAnswerHandler(ReviewDbContext db, ProjectsDbContext projects, ExecutionDbContext execution, AgentRunner agents, ChangeFeed feed,
    RepoCode code, ILogger<AgentAnswerHandler> log) : IJobHandler
{
    public const string JobKind = "agent.answer";
    public const string Marker = "<<<DETAILS>>>";
    public string Kind => JobKind;

    private const string Format = " Write the answer for the developer in Markdown first. Use fenced code blocks with language labels for code. " + AiFormats.VisualHint + " Then write a line containing exactly " + Marker +
        " followed by JSON {\"kind\":\"conclusion|hypothesis|request_change\",\"sources\":[{\"path\":\"\",\"line\":1,\"sha\":null}],\"requestChange\":false}.";

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var p = ctx.Payload<AgentAnswerPayload>();
        var msg = await db.Messages.FirstOrDefaultAsync(m => m.Id == p.MessageId, ctx.CancellationToken);
        if (msg is null || msg.Status != "answering") return new JobOutcome.Done(null);
        using var subject = AgentSubject.Use(p.FindingId is { } sf ? $"finding:{sf}" : $"ask:{msg.Id}");
        var (system, user, context, sources, options, reads) = p.FindingId is { } fid ? await ForFinding(fid, p.Question, ctx.CancellationToken) : await ForProjects(p.RepoIds, p.Question, ctx.CancellationToken);
        var stream = new MarkerStream(Marker, t => { feed.Publish(new TextDelta(msg.UserId, msg.Id.ToString(), t)); return Task.CompletedTask; });
        try
        {
            var res = await agents.RunAsync(msg.OrgId, msg.RepoId, AgentRole.Explainer, system + Format, user, context, sources, ctx.CancellationToken, stream.WriteAsync, options);
            await code.RecordReadsAsync(res.RunId, reads(), ctx.CancellationToken);
            await stream.FlushAsync();
            var (prose, json) = MarkerStream.Split(res.Text, Marker);
            var legacy = json is null && prose.StartsWith('{') ? AgentRunner.ParseJson<ExplainOutput?>(prose, null) : null;
            if (legacy is not null)
            {
                msg.Text = legacy.Answer; msg.Kind = legacy.Kind; msg.SourcesJson = Json.Serialize(legacy.Sources); msg.RequestChange = legacy.RequestChange;
            }
            else
            {
                msg.Text = prose;
                try
                {
                    var d = await agents.DetailsAsync<AnswerDetails>(msg.OrgId, msg.RepoId, AgentRole.Explainer, user, context, sources, prose, json, AnswerDetails.Check, ctx.CancellationToken);
                    msg.Kind = d.Kind;
                    msg.SourcesJson = Json.Serialize(d.Sources.Select(x => new SourceRef(x.Path, x.Line ?? 1, null, x.Sha)).ToList());
                    msg.RequestChange = d.RequestChange;
                }
                catch (AiOutputException ex)
                {
                    // The answer text stays, but without trusted details it is only a hypothesis with no sources, and says so.
                    msg.Kind = "hypothesis"; msg.SourcesJson = "[]"; msg.RequestChange = false;
                    msg.Text = prose + $"\n\n> ⚠️ AI chưa ghi đúng nguồn và loại kết luận sau {ex.Attempts} lần ({string.Join("; ", ex.Errors.Take(3))}); hãy coi câu trả lời này là giả thuyết.";
                }
            }
            msg.Status = "done";
            await db.SaveChangesAsync(CancellationToken.None);
            return new JobOutcome.Done(null);
        }
        catch (Exception ex) when (ex is TransientAiException or AppException)
        {
            log.LogWarning("Answer {Message} failed: {Error}", msg.Id, ex.Message);
            msg.Status = "failed"; msg.Text = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            return new JobOutcome.Fail(ex.Message);
        }
    }

    /// <summary>The details after an answer: how sure it is, the code it rests on, whether it asks for a change.</summary>
    public sealed record AnswerDetails([property: System.ComponentModel.DataAnnotations.AllowedValues("conclusion", "hypothesis", "request_change")] string Kind,
        List<AnswerSource> Sources, bool RequestChange)
    {
        public static IReadOnlyList<string> Check(AnswerDetails d)
        {
            var e = new List<string>();
            if (d.Kind == "conclusion" && d.Sources.Count == 0) e.Add("kind=conclusion thì phải dẫn ít nhất một nguồn (path, line); không có nguồn thì là hypothesis.");
            if (d.Kind == "request_change" != d.RequestChange) e.Add("requestChange phải là true khi và chỉ khi kind=request_change.");
            foreach (var (x, i) in d.Sources.Select((x, i) => (x, i)))
            {
                if (string.IsNullOrWhiteSpace(x.Path) || x.Path.StartsWith('/') || x.Path.Contains("..")) e.Add($"sources[{i}].path \"{x.Path}\": phải là đường dẫn tương đối trong repository.");
                if (x.Line is < 1) e.Add($"sources[{i}].line phải ≥ 1 hoặc null.");
            }
            return e;
        }
    }
    public sealed record AnswerSource(string Path, int? Line, string? Sha);

    private const int ToolCalls = 6;

    private async Task<(string, string, object, IEnumerable<string>, AgentCallOptions?, Func<IEnumerable<string>>)> ForFinding(Guid id, string question, CancellationToken ct)
    {
        var f = await db.Findings.AsNoTracking().FirstAsync(x => x.Id == id, ct);
        var repo = await projects.Repos.AsNoTracking().FirstAsync(r => r.Id == f.RepoId, ct);
        var tools = await code.ToolsAsync(repo, f.CommitSha, null, ct);
        // The flagged lines go in the prompt; anything else the model reads itself with the tools.
        var snippet = f.FilePath is { } fp && f.Line is { } fl && await tools.RunAsync("read_file", System.Text.Json.JsonSerializer.SerializeToElement(new { path = fp, start_line = Math.Max(1, fl - 15), end_line = fl + 15 }), ct) is { } t && !t.StartsWith("Error") ? t : null;
        var ev = Json.Deserialize(f.EvidenceJson, new List<EvidenceRef>());
        var runIds = ev.Where(e => e.RunId is not null).Select(e => e.RunId!.Value).ToList();
        var lines = await execution.Logs.AsNoTracking().Where(l => runIds.Contains(l.RunId) && (l.Level == "error" || l.Level == "warn")).OrderBy(l => l.Id).Take(20)
            .Select(l => $"[{l.Source}/{l.Level}] {l.Text}").ToListAsync(ct);
        var sources = Json.Deserialize(f.SourcesJson, new List<SourceRef>());
        return ("Explain the finding using the report, the repository's code and logs. Cite sources. Separate conclusions from hypotheses." + RepoTools.Hint(ToolCalls),
            $"Finding {f.Code}: {f.Title}\n{f.Summary}\nCondition: {f.Condition}\nImpact: {f.Impact}\nLocation: {f.FilePath}:{f.Line} at {f.CommitSha[..Math.Min(7, f.CommitSha.Length)]}\n" +
            (snippet is null ? "" : $"Code:\n{snippet}\n") + $"Logs:\n{string.Join("\n", lines)}\nQuestion: {question}",
            new ExplainContext(question, f.Title, f.Summary, f.Condition, f.Impact, f.Verification, sources, lines, []), sources.Select(s => $"{s.Path}:{s.Line}"),
            new AgentCallOptions(await code.SummaryAsync(repo, ct), RepoTools.Definitions, tools.RunAsync, ToolCalls), () => tools.Reads);
    }

    private async Task<(string, string, object, IEnumerable<string>, AgentCallOptions?, Func<IEnumerable<string>>)> ForProjects(List<Guid> ids, string question, CancellationToken ct)
    {
        var knowledge = new List<(string, string, List<SourceRef>)>();
        foreach (var m in await projects.Maps.AsNoTracking().Where(m => ids.Contains(m.RepoId) && m.Status == "Ready").OrderByDescending(m => m.CompletedAt).ToListAsync(ct))
        {
            var content = Json.Deserialize<MapContent?>(m.ContentJson, null);
            foreach (var s in content?.Sections ?? [])
                foreach (var i in s.Items)
                    knowledge.Add(($"{s.Title} · {i.Title}", i.Description + " " + string.Join(" → ", i.Steps.Select(x => x.Label)), i.Sources.Select(x => new SourceRef(x.Path, x.Line, x.EndLine, m.CommitSha)).ToList()));
        }
        foreach (var f in await db.Findings.AsNoTracking().Where(f => ids.Contains(f.RepoId)).OrderByDescending(f => f.CreatedAt).Take(100).ToListAsync(ct))
            knowledge.Add(($"Phát hiện {f.Code} · {f.Title}", f.Summary, Json.Deserialize(f.SourcesJson, new List<SourceRef>())));
        // Code tools over exactly the repositories the asker could read when asking.
        var repos = await projects.Repos.AsNoTracking().Where(r => ids.Contains(r.Id)).Take(10).ToListAsync(ct);
        var perRepo = new Dictionary<string, RepoTools>();
        foreach (var r in repos) perRepo[r.FullName] = await code.ToolsAsync(r, null, null, ct);
        var multi = new MultiRepoTools(perRepo);
        AgentCallOptions? options = repos.Count switch
        {
            0 => null,
            1 => new AgentCallOptions(await code.SummaryAsync(repos[0], ct), RepoTools.Definitions, perRepo.Values.First().RunAsync, ToolCalls),
            _ => new AgentCallOptions(null, multi.Definitions, multi.RunAsync, ToolCalls),
        };
        return ("Answer questions about the user's projects using the provided knowledge and the repositories' code. Cite sources; mark inferences as hypothesis." + (options is null ? "" : RepoTools.Hint(ToolCalls)),
            $"Knowledge:\n{string.Join("\n", knowledge.Take(80).Select(k => $"- {k.Item1}: {k.Item2} [{string.Join(", ", k.Item3.Select(s => $"{s.Path}:{s.Line}"))}]"))}\nQuestion: {question}",
            new ExplainContext(question, null, null, null, null, null, [], [], knowledge), ids.Select(i => $"repo:{i}"), options, () => multi.Reads);
    }
}
