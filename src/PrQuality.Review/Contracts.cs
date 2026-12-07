using PrQuality.Runner;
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
    string? Path, int? Line, int? EndLine, string? RequirementCode, string Condition, string Impact, [property: AllowedValues("verified", "hypothesis")] string Verification, ChangeAnswer? Change,
    [property: System.ComponentModel.Description("One line of the block copied exactly from the code (the app finds the line number from it), or null.")] string? Quote = null);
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
    /// <summary>The text of a file the answer may point at, when the app has it (to place a finding by the line it quotes).</summary>
    public Func<string, string?>? Content { get; init; }

    public const string Format =
        " Rules for the answer: summary: 1-3 sentences. verdicts: exactly one per criterion code listed (none for other codes); status passed|failed|unverified|needs_clarification; " +
        "rationale: why, in the developer's language; sources: path and line of the code you rely on (at least one for passed or failed; paths exactly as given). " +
        "findings: each with title, summary (what is wrong in the code block), severity critical|high|medium|low|info, category, path and line of the block (endLine its last line, at most 200 lines later), " +
        "condition (when it happens), impact (what goes wrong), verification verified|hypothesis, requirementCode (a listed criterion code or null), change (null unless the rules ask for it), " +
        "quote (one line of that block copied exactly from the code, so the app can find the right line even if your line number is off; or null). " +
        "previous: exactly one entry per earlier open finding listed (none otherwise). Use [] for empty lists.";

    public List<string> Check(ReviewAnswer a)
    {
        a = Locate(a);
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
        for (var i = 0; i < a.Findings.Count; i++) errors.AddRange(FindingErrors(a.Findings[i], i, codes));
        var open = Open.ToHashSet();
        foreach (var g in a.Previous.GroupBy(p => p.Code))
        {
            if (!open.Contains(g.Key)) errors.Add($"previous: \"{g.Key}\" không phải phát hiện cũ còn mở được liệt kê ({(open.Count == 0 ? "không có, dùng []" : "chỉ dùng: " + string.Join(", ", open))}).");
            else if (g.Count() > 1) errors.Add($"previous: {g.Key} xuất hiện {g.Count()} lần, chỉ được một.");
        }
        foreach (var missing in open.Except(a.Previous.Select(p => p.Code))) errors.Add($"previous: thiếu trạng thái cho phát hiện cũ {missing} (fixed | still_open | unclear).");
        foreach (var p in a.Previous.Where(p => p.Status == "still_open" && p.Path is not null && Files.ContainsKey(p.Path))) errors.AddRange(Place($"previous {p.Code}", p.Path!, p.Line ?? 1, null));
        return errors;
    }

    private List<string> FindingErrors(FindingAnswer f, int i, HashSet<string> codes)
    {
        var errors = new List<string>();
        var at = $"findings[{i}] \"{Short(f.Title)}\"";
        if (string.IsNullOrWhiteSpace(f.Title) || f.Title.Length > 200) errors.Add($"{at}: title cần 1-200 ký tự.");
        if (string.IsNullOrWhiteSpace(f.Summary)) errors.Add($"{at}: summary không được trống.");
        if (string.IsNullOrWhiteSpace(f.Condition)) errors.Add($"{at}: condition (khi nào xảy ra) không được trống.");
        if (string.IsNullOrWhiteSpace(f.Impact)) errors.Add($"{at}: impact (hậu quả) không được trống.");
        if (string.IsNullOrWhiteSpace(f.Category)) errors.Add($"{at}: category không được trống.");
        if (f.RequirementCode is { } rc && !codes.Contains(rc)) errors.Add($"{at}: requirementCode \"{rc}\" không phải mã tiêu chí được giao ({(codes.Count == 0 ? "không có tiêu chí nào, dùng null" : string.Join(", ", codes) + " hoặc null")}).");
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
        return errors;
    }

    /// <summary>
    /// Findings placed by the line they quote: when the quoted code is not at the line given, the line (and the block's end, by the
    /// same amount) moves to where it is, nearest to the line given. Models copy code well and count lines badly.
    /// </summary>
    public ReviewAnswer Locate(ReviewAnswer a)
    {
        if (Content is null || a.Findings.All(f => string.IsNullOrWhiteSpace(f.Quote) || f.Path is null)) return a;
        return a with { Findings = a.Findings.Select(f => Place(f)).ToList() };

        FindingAnswer Place(FindingAnswer f)
        {
            if (f.Path is null || f.Quote is not { } q || Content(f.Path) is not { } text) return f;
            var needle = q.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length >= 3);
            if (needle is null) return f;
            var lines = text.Split('\n');
            var given = f.Line ?? 1;
            if (given >= 1 && given <= lines.Length && lines[given - 1].Contains(needle, StringComparison.Ordinal)) return f;
            var hits = Enumerable.Range(1, lines.Length).Where(n => lines[n - 1].Contains(needle, StringComparison.Ordinal)).ToList();
            if (hits.Count == 0) return f;
            var at = hits.MinBy(n => Math.Abs(n - given));
            var end = f.EndLine is { } el && el >= given ? Math.Min(lines.Length, at + (el - given)) : f.EndLine is null ? (int?)null : at;
            return f with { Line = at, EndLine = end };
        }
    }

    private static readonly string[] SeverityOrder = ["critical", "high", "medium", "low", "info"];

    /// <summary>
    /// After the last correction: the answer without the findings that still break a rule (and only the most severe ones when
    /// there are too many), so one bad finding does not throw away the whole review. Null when the rest still has errors
    /// (a missing verdict, a wrong summary): those cannot be fixed by leaving something out.
    /// </summary>
    public ReviewAnswer? Salvage(ReviewAnswer a)
    {
        a = Locate(a);
        var codes = Criteria.ToHashSet();
        var kept = a.Findings.Where((f, i) => FindingErrors(f, i, codes).Count == 0)
            .OrderBy(f => Array.IndexOf(SeverityOrder, f.Severity)).Take(MaxFindings).ToList();
        if (kept.Count == a.Findings.Count) return null;
        var rest = a with { Findings = kept };
        return Check(rest).Count == 0 ? rest : null;
    }

    /// <summary>A path the answer may point at, and lines inside that file.</summary>
    private IEnumerable<string> Place(string at, string path, int line, int? endLine)
    {
        if (!Files.TryGetValue(path, out var lines)) { yield return $"{at}: path \"{path}\" không có trong các file được cung cấp (chép đúng đường dẫn; các file: {string.Join(", ", Files.Keys.Take(15))}{(Files.Count > 15 ? ", …" : "")})."; yield break; }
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

/// <summary>A verification plan: configured scenarios per criterion, and the tests the agent writes itself.</summary>
public sealed record PlannerAnswer(List<PlanAnswer> Plan, List<GeneratedAnswer> Generated)
{
    public PlannerOutput ToOutput() => new(Plan.Select(p => new PlanItem(p.Code, p.ScenarioIds.Select(Guid.Parse).ToList(), string.IsNullOrWhiteSpace(p.Note) ? null : p.Note.Trim())).ToList())
    { Generated = Generated.Select(g => g.ToTest()).ToList() };
}
public sealed record PlanAnswer(string Code, List<string> ScenarioIds, string? Note);
public sealed record GeneratedAnswer(string Code, string Name, [property: AllowedValues("playwright", "http", "command")] string Kind, string? Route, List<int>? Viewport, string? Role,
    List<StepAnswer> Steps, string? Method, string? Path, string? Body, int? ExpectStatus, string? Command, string? Stdin, string? ExpectOutput, List<MockChoice> Mocks, string? ReadySelector = null, string? VisualPurpose = null, string? ExpectedRoute = null, string? CaptureSelector = null,
    [property: System.ComponentModel.Description("Why this test is needed: the criterion or finding code it checks, or the suspicion from the changed code. Required for tests that click, type or select.")] string? Reason = null,
    [property: System.ComponentModel.Description("What the correct behaviour looks like (the result a person should see).")] string? Expected = null)
{
    public GeneratedTest ToTest() => new(Code, Name.Trim(), Kind, Route, Viewport?.ToArray(),
        Steps.Count == 0 ? null : System.Text.Json.JsonSerializer.SerializeToElement(Steps.Select(s => s.ToObject()).ToList(), PrQuality.Shared.Json.Options),
        Method, Path, string.IsNullOrWhiteSpace(Body) ? null : System.Text.Json.JsonDocument.Parse(Body).RootElement.Clone(), ExpectStatus, Command, Stdin, ExpectOutput,
        Mocks.Count == 0 ? null : Mocks.ToDictionary(m => m.MockId, m => m.Scenario), Role, ReadySelector, VisualPurpose, ExpectedRoute, CaptureSelector, Reason, Expected);
}
public sealed record StepAnswer([property: AllowedValues("click", "fill", "select", "expectHidden", "expectDownload", "expectText", "expectVisibleInViewport", "expectNoConsole", "wait")] string Action,
    string? Selector, string? Value, string? Text, string? Pattern, string? Level, int? Ms, string Name, bool? InitialViewport = null)
{
    public Dictionary<string, object?> ToObject()
    {
        var o = new Dictionary<string, object?> { ["action"] = Action, ["name"] = Name };
        if (Selector is not null) o["selector"] = Selector;
        if (Value is not null) o["value"] = Value;
        if (Text is not null) o["text"] = Text;
        if (Pattern is not null) o["pattern"] = Pattern;
        if (Level is not null) o["level"] = Level;
        if (Ms is not null) o["ms"] = Ms;
        if (Action == "expectVisibleInViewport" && InitialViewport == true) o["initialViewport"] = true;
        return o;
    }
}
public sealed record MockChoice(string MockId, string Scenario);

/// <summary>The app's rules for a plan and the tests in it (what <see cref="GeneratedTests.Clean"/> would otherwise drop silently).</summary>
public sealed class PlannerRules
{
    /// <summary>Criteria that need a plan entry (exactly one each).</summary>
    public IReadOnlyCollection<string> Criteria { get; init; } = [];
    /// <summary>Codes a written test may carry (criteria, findings to reproduce, PAGE for a screenshot).</summary>
    public IReadOnlyCollection<string> TestCodes { get; init; } = [];
    public IReadOnlyCollection<Guid> Scenarios { get; init; } = [];
    public RuntimeConfig? Runtime { get; init; }
    public int MaxTests { get; init; } = GeneratedTests.Max;

    public const string Format =
        " Rules for the answer: plan: exactly one entry per criterion code listed; scenarioIds only from the listed scenarios (else []); note: what is missing when no scenario and no test covers it, else null. " +
        "generated: tests you write (or []); each test: code (a listed criterion or finding code, or PAGE for a screenshot only), name, kind playwright|http|command, and only the fields of its kind (others null): " +
        "playwright: route (an app path starting with /), viewport [width,height] (240-2560), role (a listed role or null), readySelector (a CSS selector for the specific loaded content, never the generic page shell; required for PAGE), expectedRoute (the final app path after the steps, or null if unchanged), captureSelector (the section to inspect in detail, or null for only page context), visualPurpose (what issue, criterion or change the screenshot should demonstrate), steps (action, selector for click|fill|select|expectHidden|expectDownload|expectText|expectVisibleInViewport, value for fill|select, text for expectText, pattern/level for expectNoConsole, ms for wait, initialViewport=true only when the requirement demands visibility before scrolling, name); " +
        "http: method GET|POST|PUT|PATCH|DELETE, path (app path), body (a JSON text or null), expectStatus 100-599; command: command (one line), stdin or null, expectOutput or null. " +
        "mocks: [{mockId, scenario}] only from the listed mocks, else []. " +
        "Common mistakes the app rejects: a full URL as route or path (use /groups, not http://localhost/groups); a role that is not listed; a scenarioId you made up; " +
        "a code that is not listed; a step without the field its action needs. Example of one playwright test: " +
        "{\"code\":\"R-1\",\"name\":\"Thêm nhóm hiện trong danh sách\",\"kind\":\"playwright\",\"route\":\"/groups\",\"viewport\":[1280,800],\"role\":null," +
        "\"steps\":[{\"action\":\"click\",\"selector\":\"[data-testid=add-group]\",\"value\":null,\"text\":null,\"pattern\":null,\"level\":null,\"ms\":null,\"name\":\"Bấm Thêm nhóm\"}," +
        "{\"action\":\"expectText\",\"selector\":\"[data-testid=group-list]\",\"value\":null,\"text\":\"Nhóm mới\",\"pattern\":null,\"level\":null,\"ms\":null,\"name\":\"Thấy nhóm mới\"}]," +
        "\"method\":null,\"path\":null,\"body\":null,\"expectStatus\":null,\"command\":null,\"stdin\":null,\"expectOutput\":null,\"mocks\":[],\"readySelector\":\"[data-testid=group-list]\",\"visualPurpose\":\"Nhóm mới hiện trong danh sách\"}.";

    /// <summary>The enums of the plan's schema, from this run's data (criteria, codes, scenarios, roles, mocks).</summary>
    public Dictionary<string, IReadOnlyCollection<string>> Enums()
    {
        var rc = Runtime ?? new RuntimeConfig();
        return new()
        {
            ["plan.code"] = Criteria, ["generated.code"] = TestCodes, ["plan.scenarioIds"] = Scenarios.Select(s => s.ToString()).ToList(),
            ["generated.role"] = rc.BrowserRoles.Keys.ToList(), ["generated.mocks.mockId"] = rc.Mocks.Select(m => m.Id).ToList(),
            ["generated.mocks.scenario"] = rc.Mocks.SelectMany(m => m.Scenarios.Select(s => s.Name)).Distinct().ToList(),
        };
    }

    private static readonly string[] NeedSelector = ["click", "fill", "select", "expectHidden", "expectDownload", "expectText", "expectVisibleInViewport"];

    public List<string> Check(PlannerAnswer a)
    {
        var errors = new List<string>();
        var criteria = Criteria.ToHashSet();
        foreach (var g in a.Plan.GroupBy(p => p.Code))
        {
            if (!criteria.Contains(g.Key)) errors.Add($"plan: \"{g.Key}\" không phải tiêu chí cần kế hoạch ({(criteria.Count == 0 ? "không có" : string.Join(", ", criteria))}).");
            else if (g.Count() > 1) errors.Add($"plan: {g.Key} xuất hiện {g.Count()} lần, chỉ được một.");
        }
        foreach (var missing in criteria.Except(a.Plan.Select(p => p.Code))) errors.Add($"plan: thiếu mục cho tiêu chí {missing}.");
        foreach (var p in a.Plan)
        {
            foreach (var id in p.ScenarioIds)
                if (!Guid.TryParse(id, out var g) || !Scenarios.Contains(g)) errors.Add($"plan {p.Code}: scenarioId \"{id}\" không có trong danh sách kịch bản (không được tự đặt id; {(Scenarios.Count == 0 ? "không có kịch bản nào, dùng []" : "chỉ dùng: " + string.Join(", ", Scenarios.Take(20)))}).");
            if (p.ScenarioIds.Count == 0 && !a.Generated.Any(t => t.Code == p.Code) && string.IsNullOrWhiteSpace(p.Note))
                errors.Add($"plan {p.Code}: không có kịch bản hay test nào, cần note nói còn thiếu gì.");
        }
        if (a.Generated.Count > MaxTests) errors.Add($"generated: tối đa {MaxTests} test, đang có {a.Generated.Count}.");
        for (var i = 0; i < a.Generated.Count; i++) errors.AddRange(TestErrors(a.Generated[i], i));
        return errors;
    }

    private List<string> TestErrors(GeneratedAnswer t, int i)
    {
        var errors = new List<string>();
        var codes = TestCodes.ToHashSet();
        var rc = Runtime ?? new RuntimeConfig();
        var at = $"generated[{i}] \"{t.Name}\"";
        if (!codes.Contains(t.Code)) errors.Add($"{at}: code \"{t.Code}\" phải là một mã được liệt kê ({string.Join(", ", codes)}).");
        if (string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 120) errors.Add($"{at}: name cần 1-120 ký tự.");
        foreach (var m in t.Mocks.Where(m => !rc.Mocks.Any(x => x.Id == m.MockId && x.Scenarios.Any(s => s.Name == m.Scenario))))
            errors.Add($"{at}: mock {m.MockId}/{m.Scenario} không có trong danh sách mock ({(rc.Mocks.Count == 0 ? "không có mock nào, dùng []" : "chỉ dùng: " + string.Join(", ", rc.Mocks.SelectMany(x => x.Scenarios.Select(sc => $"{x.Id}/{sc.Name}")).Take(30)))}).");
        switch (t.Kind)
        {
            case "playwright":
                if (!AppPath(t.Route)) errors.Add($"{at}: route phải là đường dẫn trong app, bắt đầu bằng / (không phải URL đầy đủ).");
                if (t.ExpectedRoute is not null && !AppPath(t.ExpectedRoute)) errors.Add($"{at}: expectedRoute phải là đường dẫn trong app.");
                if (t.Code == GeneratedTests.Page &&
                    (string.IsNullOrWhiteSpace(t.ReadySelector) || t.ReadySelector.Trim() is "html" or "body" or "main" or "#root" or "[role=main]"))
                    errors.Add($"{at}: PAGE cần readySelector của nội dung đã tải.");
                if (t.ReadySelector?.Length > 240 || t.CaptureSelector?.Length > 240) errors.Add($"{at}: selector tối đa 240 ký tự.");
                if (t.Viewport is not { Count: 2 } vp || vp.Any(v => v is < 240 or > 2560)) errors.Add($"{at}: viewport phải là [rộng, cao] trong 240-2560.");
                // Without sign-in roles every test runs signed out: a role named anyway is ignored, not a reason to redo the whole plan.
                if (rc.BrowserRoles.Count > 0 && t.Role is { } role && !rc.BrowserRoles.ContainsKey(role)) errors.Add($"{at}: role \"{role}\" không có (dùng null hoặc {string.Join(", ", rc.BrowserRoles.Keys)}).");
                if (t.Steps.Count > 20) errors.Add($"{at}: tối đa 20 bước.");
                for (var k = 0; k < t.Steps.Count; k++)
                {
                    var s = t.Steps[k];
                    if (NeedSelector.Contains(s.Action) && string.IsNullOrWhiteSpace(s.Selector)) errors.Add($"{at}.steps[{k}] {s.Action}: cần selector.");
                    if (s.Action is "fill" or "select" && s.Value is null) errors.Add($"{at}.steps[{k}] {s.Action}: cần value.");
                    if (s.Action == "expectText" && string.IsNullOrWhiteSpace(s.Text)) errors.Add($"{at}.steps[{k}] expectText: cần text.");
                    if (string.IsNullOrWhiteSpace(s.Name)) errors.Add($"{at}.steps[{k}]: cần name mô tả bước.");
                }
                break;
            case "http":
                if (t.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")) errors.Add($"{at}: method phải là GET|POST|PUT|PATCH|DELETE.");
                if (!AppPath(t.Path)) errors.Add($"{at}: path phải là đường dẫn trong app, bắt đầu bằng /.");
                if (t.ExpectStatus is not (>= 100 and <= 599)) errors.Add($"{at}: expectStatus phải trong 100-599.");
                if (!string.IsNullOrWhiteSpace(t.Body))
                {
                    if (t.Body.Length > 20_000) errors.Add($"{at}: body tối đa 20000 ký tự.");
                    else try { System.Text.Json.JsonDocument.Parse(t.Body).Dispose(); } catch (System.Text.Json.JsonException) { errors.Add($"{at}: body phải là chuỗi JSON hợp lệ."); }
                }
                break;
            case "command":
                if (string.IsNullOrWhiteSpace(t.Command) || t.Command.Length > 500 || t.Command.Contains('\n')) errors.Add($"{at}: command cần một dòng, tối đa 500 ký tự.");
                break;
        }
        return errors;
    }

    /// <summary>
    /// After the last correction: the plan without the written tests that still break a rule and without scenario ids that do
    /// not exist; a criterion left with nothing says so in its note. Null when the plan itself is still wrong.
    /// </summary>
    public PlannerAnswer? Salvage(PlannerAnswer a)
    {
        var tests = a.Generated.Where((t, i) => TestErrors(t, i).Count == 0).Take(MaxTests).ToList();
        var plan = a.Plan.Select(p =>
        {
            var ids = p.ScenarioIds.Where(id => Guid.TryParse(id, out var g) && Scenarios.Contains(g)).ToList();
            var note = ids.Count == 0 && !tests.Any(t => t.Code == p.Code) && string.IsNullOrWhiteSpace(p.Note) ? "Test tự viết cho tiêu chí này không hợp lệ nên đã bỏ; chưa có cách kiểm chứng." : p.Note;
            return p with { ScenarioIds = ids, Note = note };
        }).ToList();
        if (tests.Count == a.Generated.Count && plan.SequenceEqual(a.Plan, EqualityComparer<PlanAnswer>.Create((x, y) => x!.ScenarioIds.SequenceEqual(y!.ScenarioIds) && x.Note == y.Note))) return null;
        var rest = new PlannerAnswer(plan, tests);
        return Check(rest).Count == 0 ? rest : null;
    }

    private static bool AppPath(string? p) => p is { Length: > 0 and <= 500 } && p.StartsWith('/') && !p.StartsWith("//") && !p.Contains("://");
}
