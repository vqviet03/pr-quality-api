using System.Text.RegularExpressions;
using PrQuality.AI;
using PrQuality.Shared;
using PrQuality.Shared.Text;

namespace PrQuality.Review;

public sealed record ReaderContext(string Title, string Body);
public sealed record ExtractedRequirement(string Text, string Kind, string Source);
public sealed record ReaderOutput(string Summary, List<ExtractedRequirement> Requirements, string? TestGuide);

public sealed record ReviewFile(string Path, string? Before, string? After);
public sealed record ReviewerContext(List<(string Code, string Text)> Requirements, List<ReviewFile> Files)
{
    /// <summary>Findings an earlier review of this pull request reported that are still open.</summary>
    public List<PreviousFinding> Previous { get; init; } = [];
}
/// <summary>A still-open finding of an earlier review, shown to the reviewer so it says whether the new code fixed it.</summary>
public sealed record PreviousFinding(string Code, string Title, string Summary, string? Path, int? Line);
/// <summary>The reviewer's answer for an earlier finding: fixed | still_open | unclear, with its current place when still open.</summary>
public sealed record PreviousStatus(string Code, string Status, string? Path, int? Line);
public sealed record SourceRef(string Path, int Line, int? EndLine = null, string? Sha = null);
public sealed record ChangeAnchor(string Path, int Line, string? Side, string? Reason);
public sealed record Verdict(string Code, string Status, string Rationale, List<SourceRef> Sources);
public sealed record ProposedFinding(string Title, string Summary, string Severity, string Category, string? Path, int? Line, string? RequirementCode, string? Condition, string? Impact, string Verification)
{
    /// <summary>Last line of the flagged block (inclusive); the block is just <see cref="Line"/> when absent.</summary>
    public int? EndLine { get; init; }
    public ChangeAnchor? Change { get; init; }
}
public sealed record ReviewerOutput(string Summary, List<Verdict> Verdicts, List<ProposedFinding> Findings)
{
    public List<PreviousStatus>? Previous { get; init; }
}

public sealed record PlannerScenario(Guid Id, string Name, string Kind, string[] Tags);
public sealed record PlannerContext(List<(string Code, string Text, string Status)> Requirements, List<PlannerScenario> Scenarios)
{
    /// <summary>Whether the planner may write tests of its own (the project can run on the runner).</summary>
    public bool Generate { get; init; }
    public string DefaultRoute { get; init; } = "/";
    /// <summary>Findings the planner may write a reproduction test for.</summary>
    public List<(string Code, string Title, string? Path)> Findings { get; init; } = [];
    /// <summary>Whether screenshots of the touched screens are wanted (tests with code PAGE).</summary>
    public bool Pages { get; init; }
}
public sealed record PlanItem(string Code, List<Guid> ScenarioIds, string? Note);
/// <summary>A test the planner wrote for a criterion no configured scenario covers.</summary>
public sealed record GeneratedTest(string Code, string Name, string Kind, string? Route, int[]? Viewport, System.Text.Json.JsonElement? Steps, string? Method, string? Path,
    System.Text.Json.JsonElement? Body, int? ExpectStatus, string? Command, string? Stdin, string? ExpectOutput, Dictionary<string, string>? Mocks, string? Role = null, string? ReadySelector = null, string? VisualPurpose = null, string? ExpectedRoute = null, string? CaptureSelector = null,
    string? Reason = null, string? Expected = null);
public sealed record PlannerOutput(List<PlanItem> Plan)
{
    public List<GeneratedTest> Generated { get; init; } = [];
}

public sealed record ExplainContext(string Question, string? FindingTitle, string? FindingSummary, string? Condition, string? Impact, string? Verification,
    List<SourceRef> Sources, List<string> EvidenceLines, List<(string Title, string Text, List<SourceRef> Sources)> Knowledge);
public sealed record ExplainOutput(string Answer, string Kind, List<SourceRef> Sources, bool RequestChange);

public sealed class PrReaderFixture : IFixtureResponder
{
    public string Role => AgentRole.PrReader.Name;

    public static ReaderOutput Read(ReaderContext c)
    {
        string section = "description";
        var reqs = new List<ExtractedRequirement>();
        var guide = new List<string>();
        var summary = new List<string>();
        foreach (var raw in c.Body.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var heading = Regex.Match(line, @"^(#{1,6}\s*|\*\*)(.+?)(\*\*)?:?$");
            if (heading.Success && (line.StartsWith('#') || line.StartsWith("**")))
            {
                var h = heading.Groups[2].Value.ToLowerInvariant();
                section = Regex.IsMatch(h, "tiêu chí|acceptance|nghiệm thu|yêu cầu|criteria") ? "acceptance"
                    : Regex.IsMatch(h, "hướng dẫn|how to test|testing|kiểm thử") ? "test"
                    : Regex.IsMatch(h, "ghi chú|note|tác giả|author") ? "notes" : "description";
                continue;
            }
            var item = Regex.Match(line, @"^(?:[-*+]|\d+[.)])\s+(\[( |x|X)\]\s+)?(.+)$");
            var text = item.Success ? item.Groups[3].Value.Trim() : line;
            var isChecked = item.Groups[2].Value is "x" or "X";
            switch (section)
            {
                case "acceptance" when item.Success:
                    reqs.Add(new ExtractedRequirement(text, "requirement", "acceptance"));
                    if (isChecked) reqs.Add(new ExtractedRequirement($"Tác giả đánh dấu đã đạt: {text}", "author_claim", "acceptance"));
                    break;
                case "test": guide.Add(line); break;
                case "notes": reqs.Add(new ExtractedRequirement(text, "author_claim", "notes")); break;
                default:
                    if (item.Success && section == "description") reqs.Add(new ExtractedRequirement(text, "requirement", "description"));
                    else summary.Add(text);
                    break;
            }
        }
        if (!reqs.Any(r => r.Kind == "requirement"))
            reqs.Add(new ExtractedRequirement("PR chưa nêu tiêu chí nghiệm thu rõ ràng — cần tác giả bổ sung", "requirement", "system"));
        return new ReaderOutput(summary.Count > 0 ? string.Join(" ", summary) : c.Title, reqs, guide.Count > 0 ? string.Join("\n", guide) : null);
    }

    public string Respond(ModelRequest r) => Json.Serialize(Read((ReaderContext)r.Context!));
}

public sealed class ReviewerFixture : IFixtureResponder
{
    public string Role => AgentRole.Reviewer.Name;
    private static readonly Regex Debug = new(@"console\.(log|debug)\(|\bdebugger;|^\s*print\(", RegexOptions.Compiled);
    private static readonly Regex Vague = new(@"\b(tốt|nhanh|đẹp|ổn|hợp lý|mượt)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ReviewerOutput Review(ReviewerContext c)
    {
        var findings = new List<ProposedFinding>();
        var verdicts = new List<Verdict>();
        var debugHits = new List<SourceRef>();
        foreach (var f in c.Files)
        {
            foreach (var l in LineDiff.Diff(f.Before, f.After).Where(l => l.Kind == "add"))
            {
                if (Debug.IsMatch(l.Text)) debugHits.Add(new SourceRef(f.Path, l.NewLine!.Value));
                if (Regex.IsMatch(l.Text, @"\b(TODO|FIXME)\b"))
                    findings.Add(new ProposedFinding($"Còn TODO trong {Path.GetFileName(f.Path)}", l.Text.Trim(), "info", "maintainability", f.Path, l.NewLine, null, "Dòng mới thêm có ghi chú TODO/FIXME.", "Việc dang dở có thể bị quên sau khi merge.", "verified"));
            }
        }
        var logReq = c.Requirements.FirstOrDefault(r => Regex.IsMatch(r.Text, @"\blog\b", RegexOptions.IgnoreCase));
        foreach (var hit in debugHits)
            findings.Add(new ProposedFinding($"Log debug dư thừa trong {Path.GetFileName(hit.Path)}", $"Dòng {hit.Line} gọi console.log khi chạy thật.", logReq.Code is null ? "low" : "medium", "hygiene",
                hit.Path, hit.Line, logReq.Code, "Mỗi lần thao tác, mã ghi log debug ra console của trình duyệt.", "Lộ dữ liệu nội bộ trên console và gây nhiễu khi theo dõi lỗi.", "verified"));

        foreach (var (code, text) in c.Requirements)
        {
            var sources = Locate(text, c.Files);
            if (logReq.Code == code)
                verdicts.Add(debugHits.Count > 0
                    ? new Verdict(code, CriterionStatus.Failed, $"Diff thêm {debugHits.Count} lời gọi log debug.", debugHits)
                    // A passed verdict cites the code it relies on: the changed lines it read.
                    : new Verdict(code, CriterionStatus.Passed, "Không có lời gọi log debug mới trong diff (kiểm tra tĩnh).", sources.Count > 0 ? sources : Changed(c.Files)));
            else if (text.Length < 12 || (Vague.IsMatch(text) && !Regex.IsMatch(text, @"\d")))
                verdicts.Add(new Verdict(code, CriterionStatus.NeedsClarification, "Tiêu chí chưa đo được — cần nêu ngưỡng hoặc hành vi cụ thể.", sources));
            else
                verdicts.Add(new Verdict(code, CriterionStatus.Unverified, sources.Count > 0 ? "Có mã liên quan trong diff; cần bằng chứng chạy thực tế." : "Chưa tìm thấy mã liên quan trong diff; cần bằng chứng chạy thực tế.", sources));
        }
        var summary = $"{c.Files.Count} file thay đổi, {c.Requirements.Count} tiêu chí, {findings.Count} phát hiện từ đọc mã.";
        // An earlier finding is still open when the same problem shows up again (same title and file), otherwise it was fixed.
        var previous = new List<PreviousStatus>();
        foreach (var p in c.Previous)
        {
            var again = findings.FirstOrDefault(f => f.Title == p.Title && f.Path == p.Path);
            if (again is null) { previous.Add(new PreviousStatus(p.Code, "fixed", null, null)); continue; }
            findings.Remove(again);
            previous.Add(new PreviousStatus(p.Code, "still_open", again.Path, again.Line));
        }
        return new ReviewerOutput(summary, verdicts, findings) { Previous = previous };
    }

    /// <summary>The first changed line of each file (where a reader of the diff looked).</summary>
    private static List<SourceRef> Changed(List<ReviewFile> files) =>
        files.Select(f => (f.Path, Line: LineDiff.Diff(f.Before, f.After).FirstOrDefault(l => l.Kind == "add")?.NewLine)).Where(x => x.Line is not null)
            .Select(x => new SourceRef(x.Path, x.Line!.Value)).Take(3).ToList() is { Count: > 0 } found ? found : files.Take(1).Select(f => new SourceRef(f.Path, 1)).ToList();

    /// <summary>Finds code in the changed files that matches quoted phrases or distinctive words of the requirement.</summary>
    public static List<SourceRef> Locate(string text, List<ReviewFile> files)
    {
        var needles = Regex.Matches(text, "[\"“«']([^\"”»']{3,})[\"”»']").Select(m => m.Groups[1].Value).ToList();
        needles.AddRange(Regex.Matches(text, @"(/[a-z0-9/_-]{3,}|[A-Z]{3,6}\s+/\S+)").Select(m => m.Value.Split(' ').Last()));
        var result = new List<SourceRef>();
        foreach (var n in needles.Distinct())
            foreach (var f in files.Where(f => f.After is not null))
            {
                var lines = LineDiff.Lines(f.After);
                for (var i = 0; i < lines.Length; i++)
                    if (lines[i].Contains(n, StringComparison.OrdinalIgnoreCase)) { result.Add(new SourceRef(f.Path, i + 1)); break; }
            }
        return result.Take(5).ToList();
    }

    public string Respond(ModelRequest r)
    {
        var o = Review((ReviewerContext)r.Context!);
        // Asked for verdicts only (a scan's requirements), it leaves findings out, as the prompt says.
        return Json.Serialize(r.System.Contains("findings and previous are empty") ? o with { Findings = [] } : o);
    }
}

public sealed class PlannerFixture : IFixtureResponder
{
    public string Role => AgentRole.VerificationPlanner.Name;

    public static PlannerOutput Plan(PlannerContext c)
    {
        var generated = new List<GeneratedTest>();
        var plan = c.Requirements.Where(r => r.Status == CriterionStatus.Unverified).Select(r =>
        {
            var ids = c.Scenarios.Where(s => s.Tags.Any(t => r.Text.Contains(t, StringComparison.OrdinalIgnoreCase))).Select(s => s.Id).ToList();
            if (ids.Count == 0 && c.Generate && Write(r.Code, r.Text, c.DefaultRoute) is { } g) { generated.Add(g); return new PlanItem(r.Code, ids, null); }
            return new PlanItem(r.Code, ids, ids.Count > 0 ? null : $"Chưa có kịch bản kiểm thử cho \"{r.Text}\". Cần thêm kịch bản hoặc kiểm tra thủ công.");
        }).ToList();
        if (c.Generate)
        {
            // Offline stand-in: a debug log shows in the browser console of the default page; screenshots of the default page on desktop and phone.
            foreach (var f in c.Findings.Where(f => f.Title.StartsWith("Log debug", StringComparison.OrdinalIgnoreCase)))
                generated.Add(new GeneratedTest(f.Code, $"Không có log debug trên {c.DefaultRoute}", "playwright", c.DefaultRoute, [1280, 800],
                    System.Text.Json.JsonSerializer.SerializeToElement(new object[] { new { action = "expectNoConsole", name = "Không có log debug" } }), null, null, null, null, null, null, null, null));
            if (c.Pages)
                foreach (var vp in new[] { new[] { 1280, 800 }, [390, 844] })
                    generated.Add(new GeneratedTest(GeneratedTests.Page, $"Trang {c.DefaultRoute} · {vp[0]}px", "playwright", c.DefaultRoute, vp, null, null, null, null, null, null, null, null, null, ReadySelector: "main h1"));
        }
        return new PlannerOutput(plan) { Generated = generated };
    }

    /// <summary>Offline stand-in for the model: an API call, a terminal command in backticks, or a quoted text on the default page.</summary>
    private static GeneratedTest? Write(string code, string text, string route)
    {
        var http = Regex.Match(text, @"\b(GET|POST|PUT|PATCH|DELETE)\s+(/\S+)");
        if (http.Success)
        {
            var expect = Regex.Match(text, @"\b([1-5]\d\d)\b") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 200;
            return new GeneratedTest(code, $"{http.Groups[1].Value} {http.Groups[2].Value} trả {expect}", "http", null, null, null, http.Groups[1].Value, http.Groups[2].Value, null, expect, null, null, null, null);
        }
        var cmd = Regex.Match(text, "`([^`]+)`");
        if (cmd.Success) return new GeneratedTest(code, $"Chạy {cmd.Groups[1].Value}", "command", null, null, null, null, null, null, null, cmd.Groups[1].Value, null, null, null);
        var quoted = Regex.Match(text, "[\"“]([^\"”]{2,})[\"”]");
        if (quoted.Success)
        {
            var steps = System.Text.Json.JsonSerializer.SerializeToElement(new object[] { new { action = "expectText", selector = "body", text = quoted.Groups[1].Value, name = $"Trang có \"{quoted.Groups[1].Value}\"" } });
            return new GeneratedTest(code, $"Trang {route} có \"{quoted.Groups[1].Value}\"", "playwright", route, [1280, 800], steps, null, null, null, null, null, null, null, null);
        }
        return null;
    }

    public string Respond(ModelRequest r) => Json.Serialize(Plan((PlannerContext)r.Context!));
}

public sealed class ExplainerFixture : IFixtureResponder
{
    public string Role => AgentRole.Explainer.Name;

    /// <summary>Background answers ask for prose, then the marker and JSON details, so the prose can stream.</summary>
    public string Respond(ModelRequest r)
    {
        if (r.Context is DiagramContext dc) return Diagram(dc);
        var o = Explain((ExplainContext)r.Context!);
        // Asked for an illustration, it adds a small self-contained visual, as a model may.
        if (((ExplainContext)r.Context!).Question.Contains("minh họa", StringComparison.OrdinalIgnoreCase))
            o = o with { Answer = o.Answer + "\n\n```html-visual\n<div style=\"display:flex;gap:8px\"><div style=\"padding:8px;border:1px solid #c62828;border-radius:6px\">Trước: có log debug</div>" +
                "<div style=\"padding:8px;border:1px solid #2e7d32;border-radius:6px\">Sau: không còn log</div></div>\n```" };
        return r.System.Contains(AgentAnswerHandler.Marker)
            ? $"{o.Answer}\n{AgentAnswerHandler.Marker}\n{Json.Serialize(new { kind = o.Kind, sources = o.Sources.Select(x => new { path = x.Path, line = (int?)x.Line, sha = x.Sha }), requestChange = o.RequestChange })}"
            : Json.Serialize(o);
    }

    private static ExplainOutput Explain(ExplainContext c)
    {
        var q = c.Question.ToLowerInvariant();
        var change = Regex.IsMatch(q, "cách khác|phương án|đổi cách|thay vì|giải pháp khác|another way");
        if (c.FindingTitle is not null)
        {
            var verified = c.Verification == "verified";
            var answer = change
                ? "Đã ghi nhận yêu cầu đổi cách sửa. Một phương án mới sẽ được tạo với định danh riêng để so sánh trong tab Giải pháp."
                : $"{c.FindingTitle}. Điều kiện: {c.Condition ?? "chưa xác định"}. Tác động: {c.Impact ?? "chưa xác định"}." +
                  (c.EvidenceLines.Count > 0 ? $" Bằng chứng: {c.EvidenceLines[0]}" : " Chưa có bằng chứng chạy thực tế.") +
                  (verified ? "" : " Đây là giả thuyết, cần kiểm chứng thêm.");
            return new ExplainOutput(answer, change ? "request_change" : verified ? "conclusion" : "hypothesis", c.Sources, change);
        }
        var words = Regex.Matches(q, @"[\p{L}\d/._-]{3,}").Select(m => m.Value).ToHashSet();
        var hits = c.Knowledge.Select(k => (k, score: words.Count(w => (k.Title + " " + k.Text).Contains(w, StringComparison.OrdinalIgnoreCase)))).Where(x => x.score > 0).OrderByDescending(x => x.score).Take(3).ToList();
        if (hits.Count == 0) return new ExplainOutput("Chưa tìm thấy thông tin liên quan trong dữ liệu bạn có quyền xem. Hãy hỏi cụ thể hơn (tên file, route, PR).", "hypothesis", [], false);
        var text = string.Join(" ", hits.Select(h => $"{h.k.Title}: {h.k.Text}."));
        return new ExplainOutput(text, hits.All(h => h.k.Sources.Count > 0) ? "conclusion" : "hypothesis", hits.SelectMany(h => h.k.Sources).Take(6).ToList(), false);
    }

    /// <summary>A small flow through the flagged line (and, for a solution, the same flow with the fix).</summary>
    private static string Diagram(DiagramContext c)
    {
        var at = c.Path is null ? null : c.Path;
        DiagramAnswer Flow(bool fixedPath) => new("flow", fixedPath ? "Luồng sau khi sửa" : "Luồng gây lỗi", $"Đường đi qua {c.Path ?? "đoạn mã"} của {c.Subject}.",
            [
                new("input", "Dữ liệu vào", "data", null, null, null, "Yêu cầu hoặc giá trị đi vào đoạn mã.", false),
                new("code", fixedPath ? "Đoạn mã đã sửa" : "Đoạn mã bị lỗi", "step", at, at is null ? null : c.Line ?? 1, null, fixedPath ? "Bản sửa xử lý trường hợp này." : "Lỗi xảy ra tại đây.", true),
                new("result", fixedPath ? "Kết quả đúng" : "Kết quả sai", "state", null, null, null, null, !fixedPath),
            ],
            [new("input", "code", null, false), new("code", "result", fixedPath ? "đã sửa" : "lỗi", true)], null);
        return c.Solution
            ? Json.Serialize(new SolutionDiagramAnswer($"Bản sửa thay đổi đoạn mã của {c.Subject}.", Flow(false), Flow(true), ["Sửa đoạn mã gây lỗi."]))
            : Json.Serialize(new FindingDiagramAnswer($"{c.Subject}: lỗi nằm ở đoạn mã được đánh dấu.", Flow(false)));
    }
}
