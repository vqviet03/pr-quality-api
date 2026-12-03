using System.ComponentModel.DataAnnotations;

namespace PrQuality.Review;

// The contracts of review answers: what the AI must return, field by field. The app checks every answer against them (and
// against the code it was shown) before anything is saved; a rejected answer goes back to the AI with the reasons.

/// <summary>Criteria read from a pull request's (or a project's) text.</summary>
public sealed record ReaderAnswer(string Summary, List<ReaderRequirementAnswer> Requirements, string? TestGuide)
{
    public ReaderOutput ToOutput() => new(Summary.Trim(), Requirements.Select(r => new ExtractedRequirement(r.Text.Trim(), r.Kind, r.Source.Trim())).ToList(),
        string.IsNullOrWhiteSpace(TestGuide) ? null : TestGuide.Trim());
}
public sealed record ReaderRequirementAnswer(string Text, [property: AllowedValues("requirement", "author_claim")] string Kind, string Source);

/// <summary>A review: one verdict per criterion, the findings, and what became of the open findings of an earlier review.</summary>
public sealed record ReviewAnswer(string Summary, List<VerdictAnswer> Verdicts, List<FindingAnswer> Findings, List<PreviousAnswer> Previous)
{
    public ReviewerOutput ToOutput() => new(Summary.Trim(),
        Verdicts.Select(v => new Verdict(v.Code, v.Status, v.Rationale.Trim(), v.Sources.Select(s => new SourceRef(s.Path, s.Line, s.EndLine)).ToList())).ToList(),
        Findings.Select(f => new ProposedFinding(f.Title.Trim(), f.Summary.Trim(), f.Severity, f.Category.Trim(), f.Path, f.Line, f.RequirementCode, f.Condition.Trim(), f.Impact.Trim(), f.Verification)
        {
            EndLine = f.EndLine,
            Change = f.Change is { } c ? new ChangeAnchor(c.Path, c.Line, c.Side, c.Reason) : null,
        }).ToList())
    { Previous = Previous.Select(p => new PreviousStatus(p.Code, p.Status, p.Path, p.Line)).ToList() };
}
public sealed record VerdictAnswer(string Code, [property: AllowedValues("passed", "failed", "unverified", "needs_clarification")] string Status, string Rationale, List<SourceAnswer> Sources);
public sealed record SourceAnswer(string Path, int Line, int? EndLine);
public sealed record FindingAnswer(string Title, string Summary, [property: AllowedValues("critical", "high", "medium", "low", "info")] string Severity, string Category,
    string? Path, int? Line, int? EndLine, string? RequirementCode, string Condition, string Impact, [property: AllowedValues("verified", "hypothesis")] string Verification, ChangeAnswer? Change);
public sealed record ChangeAnswer(string Path, int Line, [property: AllowedValues("after", "before")] string Side, string Reason);
public sealed record PreviousAnswer(string Code, [property: AllowedValues("fixed", "still_open", "unclear")] string Status, string? Path, int? Line);

/// <summary>What the app knows to check a review answer against: the criteria, the files (with their line counts), the open findings.</summary>
public sealed class ReviewRules
{
    /// <summary>Criteria codes that need a verdict (exactly one each); others may not be answered.</summary>
    public IReadOnlyCollection<string> Criteria { get; init; } = [];
    /// <summary>Files the answer may point at, with how many lines they have (0 = unknown length).</summary>
    public IReadOnlyDictionary<string, int> Files { get; init; } = new Dictionary<string, int>();
    /// <summary>Open findings of an earlier review: each needs exactly one entry in previous.</summary>
    public IReadOnlyCollection<string> Open { get; init; } = [];
    /// <summary>Whether a finding is in the change under review (pull requests: added lines, or a change anchor); null = any line.</summary>
    public Func<string?, int?, ChangeAnchor?, bool>? InScope { get; init; }
    /// <summary>Findings must point at a file (scans); a pull request may also report a problem with no single place.</summary>
    public bool FindingNeedsPath { get; init; }
    public int MaxFindings { get; init; } = 25;

    public const string Format =
        " Rules for the answer: summary: 1-3 sentences. verdicts: exactly one per criterion code listed (none for other codes); status passed|failed|unverified|needs_clarification; " +
        "rationale: why, in the developer's language; sources: path and line of the code you rely on (at least one for passed or failed; paths exactly as given). " +
        "findings: each with title, summary (what is wrong in the code block), severity critical|high|medium|low|info, category, path and line of the block (endLine its last line, at most 200 lines later), " +
        "condition (when it happens), impact (what goes wrong), verification verified|hypothesis, requirementCode (a listed criterion code or null), change (null unless the rules ask for it). " +
        "previous: exactly one entry per earlier open finding listed (none otherwise). Use [] for empty lists.";

    public List<string> Check(ReviewAnswer a)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(a.Summary)) errors.Add("summary: không được trống.");
        var codes = Criteria.ToHashSet();
        foreach (var g in a.Verdicts.GroupBy(v => v.Code))
        {
            if (!codes.Contains(g.Key)) errors.Add($"verdicts: \"{g.Key}\" không phải mã tiêu chí được giao ({(codes.Count == 0 ? "không có tiêu chí nào" : string.Join(", ", codes))}).");
            else if (g.Count() > 1) errors.Add($"verdicts: {g.Key} có {g.Count()} phán quyết, chỉ được một.");
        }
        foreach (var missing in codes.Except(a.Verdicts.Select(v => v.Code))) errors.Add($"verdicts: thiếu phán quyết cho {missing}.");
        for (var i = 0; i < a.Verdicts.Count; i++)
        {
            var v = a.Verdicts[i];
            if (string.IsNullOrWhiteSpace(v.Rationale)) errors.Add($"verdicts[{i}] {v.Code}: rationale không được trống.");
            if (v.Status is "passed" or "failed" && v.Sources.Count == 0) errors.Add($"verdicts[{i}] {v.Code}: {v.Status} cần ít nhất một nguồn (path, line) trong code.");
            for (var k = 0; k < v.Sources.Count; k++) errors.AddRange(Place($"verdicts[{i}].sources[{k}]", v.Sources[k].Path, v.Sources[k].Line, v.Sources[k].EndLine));
        }
        if (a.Findings.Count > MaxFindings) errors.Add($"findings: tối đa {MaxFindings} phát hiện, đang có {a.Findings.Count}; giữ những cái nghiêm trọng nhất.");
        for (var i = 0; i < a.Findings.Count; i++)
        {
            var f = a.Findings[i];
            var at = $"findings[{i}] \"{Short(f.Title)}\"";
            if (string.IsNullOrWhiteSpace(f.Title) || f.Title.Length > 200) errors.Add($"{at}: title cần 1-200 ký tự.");
            if (string.IsNullOrWhiteSpace(f.Summary)) errors.Add($"{at}: summary không được trống.");
            if (string.IsNullOrWhiteSpace(f.Condition)) errors.Add($"{at}: condition (khi nào xảy ra) không được trống.");
            if (string.IsNullOrWhiteSpace(f.Impact)) errors.Add($"{at}: impact (hậu quả) không được trống.");
            if (string.IsNullOrWhiteSpace(f.Category)) errors.Add($"{at}: category không được trống.");
            if (f.RequirementCode is { } rc && !codes.Contains(rc)) errors.Add($"{at}: requirementCode \"{rc}\" không phải mã tiêu chí được giao (dùng null nếu không gắn tiêu chí).");
            if (f.Path is null) { if (FindingNeedsPath) errors.Add($"{at}: cần path và line của đoạn code gây lỗi."); }
            else
            {
                if (f.Line is null) errors.Add($"{at}: có path thì cần line.");
                errors.AddRange(Place(at, f.Path, f.Line ?? 1, f.EndLine));
                if (f.EndLine is { } el && f.Line is { } ln && el - ln > 200) errors.Add($"{at}: endLine cách line quá 200 dòng; chỉ khoanh đúng khối gây lỗi.");
            }
            if (InScope is not null && !InScope(f.Path, f.Line, f.Change is { } c ? new ChangeAnchor(c.Path, c.Line, c.Side, c.Reason) : null))
                errors.Add($"{at}: không nằm trên dòng PR thêm vào; chỉ báo lỗi do PR gây ra, và với lỗi ngoài dòng thêm thì cần change {{path, line, side, reason}} chỉ đúng dòng thay đổi gây ra nó.");
            if (f.Change is { } ch && string.IsNullOrWhiteSpace(ch.Reason)) errors.Add($"{at}: change.reason không được trống.");
        }
        var open = Open.ToHashSet();
        foreach (var g in a.Previous.GroupBy(p => p.Code))
        {
            if (!open.Contains(g.Key)) errors.Add($"previous: \"{g.Key}\" không phải phát hiện cũ còn mở được liệt kê.");
            else if (g.Count() > 1) errors.Add($"previous: {g.Key} xuất hiện {g.Count()} lần, chỉ được một.");
        }
        foreach (var missing in open.Except(a.Previous.Select(p => p.Code))) errors.Add($"previous: thiếu trạng thái cho phát hiện cũ {missing} (fixed | still_open | unclear).");
        foreach (var p in a.Previous.Where(p => p.Status == "still_open" && p.Path is not null && Files.ContainsKey(p.Path))) errors.AddRange(Place($"previous {p.Code}", p.Path!, p.Line ?? 1, null));
        return errors;
    }

    /// <summary>A path the answer may point at, and lines inside that file.</summary>
    private IEnumerable<string> Place(string at, string path, int line, int? endLine)
    {
        if (!Files.TryGetValue(path, out var lines)) { yield return $"{at}: path \"{path}\" không có trong các file được cung cấp (chép đúng đường dẫn)."; yield break; }
        if (line < 1 || (lines > 0 && line > lines)) yield return $"{at}: line {line} nằm ngoài file {path} ({lines} dòng).";
        if (endLine is { } el && (el < line || (lines > 0 && el > lines))) yield return $"{at}: endLine {el} phải từ line {line} đến {lines}.";
    }

    private static string Short(string? s) => s is null ? "" : s.Length > 60 ? s[..60] + "…" : s;
}

public static class ReaderRules
{
    public const string Format =
        " Rules for the answer: summary: 1-3 sentences on what the change is for. requirements: each a single, testable statement in the text's language; " +
        "kind requirement (what must be true) or author_claim (what the author says they did or tested); source: where in the text it comes from (a heading or a short quote). " +
        "No duplicates. testGuide: how to test it, or null.";

    public static List<string> Check(ReaderAnswer a, int max = 30)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(a.Summary)) errors.Add("summary: không được trống.");
        if (a.Requirements.Count > max) errors.Add($"requirements: tối đa {max} mục, đang có {a.Requirements.Count}.");
        for (var i = 0; i < a.Requirements.Count; i++)
        {
            var r = a.Requirements[i];
            if (string.IsNullOrWhiteSpace(r.Text) || r.Text.Length > 2000) errors.Add($"requirements[{i}]: text cần 1-2000 ký tự.");
            if (string.IsNullOrWhiteSpace(r.Source)) errors.Add($"requirements[{i}]: source không được trống.");
        }
        foreach (var g in a.Requirements.GroupBy(r => r.Text.Trim().ToLowerInvariant()).Where(g => g.Count() > 1)) errors.Add($"requirements: \"{g.First().Text}\" bị lặp.");
        return errors;
    }
}
