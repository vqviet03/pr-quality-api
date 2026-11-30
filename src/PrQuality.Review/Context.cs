using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Projects;
using PrQuality.Projects.Code;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Review;

/// <summary>Code shown to the reviewer next to the diff. <see cref="Kind"/>: test | definition | caller | similar.</summary>
public sealed record ContextSnippet(string Kind, string Path, int Start, int End, string Sha, string Text, string Reason)
{
    public int Tokens => ReviewContext.EstimateTokens(Text);
}

/// <summary>A region of the repository that shares fingerprints with the new code without being a full copy.</summary>
public sealed record SimilarRegion(string Path, int Start, int End, string Sha);

public static partial class ReviewContext
{
    /// <summary>About four characters per token for code; close enough to keep a budget without calling the API.</summary>
    public static int EstimateTokens(string text) => (text.Length + 3) / 4;

    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "const", "let", "var", "function", "return", "this", "self", "null", "true", "false", "new", "class", "public", "private", "static",
        "async", "await", "import", "export", "from", "require", "module", "exports", "string", "number", "boolean", "void", "int", "bool",
        "else", "for", "while", "switch", "case", "break", "continue", "try", "catch", "finally", "throw", "typeof", "undefined", "console",
        "document", "window", "Math", "JSON", "Object", "Array", "String", "Promise", "length", "push", "map", "filter", "value", "data",
    };

    [GeneratedRegex(@"[A-Za-z_$][\w$]{2,}")] private static partial Regex Identifier();

    /// <summary>Identifiers the added lines use, most frequent first.</summary>
    public static List<string> UsedNames(IEnumerable<PrFile> files) =>
        files.SelectMany(f => LineDiff(f).Where(l => f.AddedLines.Contains(l.No)).SelectMany(l => Identifier().Matches(l.Text).Select(m => m.Value)))
            .Where(n => !Common.Contains(n)).GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(200).ToList();

    private static IEnumerable<(int No, string Text)> LineDiff(PrFile f) => f.Content.Replace("\r\n", "\n").Split('\n').Select((t, i) => (i + 1, t));

    /// <summary>Numbered lines <paramref name="start"/>..<paramref name="end"/> (1-based, inclusive).</summary>
    public static string Numbered(string content, int start, int end)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        start = Math.Max(1, start); end = Math.Min(lines.Length, end);
        var sb = new StringBuilder();
        for (var i = start; i <= end; i++) sb.Append(i).Append(": ").AppendLine(lines[i - 1]);
        return sb.ToString();
    }

    public static string Render(IEnumerable<ContextSnippet> snippets) => string.Join("\n", snippets.Select(s =>
        $"### {s.Path}:{s.Start}-{s.End} ({s.Kind}: {s.Reason})\n```\n{s.Text}```"));

    /// <summary>Compact repository summary from the latest project map, used as the cached prompt prefix.</summary>
    public static string Summary(Repository repo, MapContent? map)
    {
        var sb = new StringBuilder($"Repository {repo.FullName} (default branch {repo.DefaultBranch}).\n");
        if (map is null) return sb.ToString();
        if (map.EntryPoints.Count > 0) sb.AppendLine("Entry points: " + string.Join(", ", map.EntryPoints.Take(15)));
        foreach (var s in map.Sections)
        {
            sb.AppendLine($"## {s.Title}: {s.Summary}");
            foreach (var i in s.Items.Take(12))
                sb.AppendLine($"- {i.Title}: {i.Description}" + (i.Sources.Count > 0 ? $" [{string.Join(", ", i.Sources.Take(3).Select(x => x.Path))}]" : ""));
        }
        var text = sb.ToString();
        return text.Length > 12_000 ? text[..12_000] : text;
    }
}

/// <summary>
/// Chooses the code the reviewer sees besides the diff, within a token budget, without AI and without reading the whole
/// repository: tests of the changed functions, definitions of what the new code calls, places that call the changed
/// functions, and code similar to the new code. Uses the code index (symbols, identifier references, fingerprints).
/// </summary>
public sealed class ReviewContextBuilder(ProjectsDbContext projects)
{
    private const int MaxFetchedFiles = 10, MaxSnippetLines = 60;

    public async Task<List<ContextSnippet>> BuildAsync(Repository repo, GitServer server, IGitHost host, GitRepoRef gref, IReadOnlyList<PrFile> files,
        IReadOnlyList<SimilarRegion> similar, int budgetTokens, CancellationToken ct)
    {
        if (budgetTokens <= 0) return [];
        var index = await projects.CodeIndexes.AsNoTracking().FirstOrDefaultAsync(s => s.RepoId == repo.Id && s.Status == "Ready", ct);
        if (index is null) return [];
        var prPaths = files.Select(f => f.Path).ToHashSet();
        var fetched = new Dictionary<string, string?>();
        async Task<string?> Content(string path)
        {
            if (fetched.TryGetValue(path, out var c)) return c;
            if (fetched.Count >= MaxFetchedFiles) return null;
            return fetched[path] = await host.GetFileAsync(server, gref, index.CommitSha, path, ct);
        }

        var candidates = new List<(int Priority, ContextSnippet Snippet)>();

        // Functions the pull request changes (their names find tests and callers).
        var changedNames = files.SelectMany(f => CodeFiles.Symbols(f.Content).Where(s => Enumerable.Range(s.Line, Math.Max(1, s.EndLine - s.Line + 1)).Any(f.AddedLines.Contains)))
            .Select(s => s.Name).Distinct().Take(20).ToList();
        if (changedNames.Count > 0)
        {
            var hashes = changedNames.ToDictionary(Fingerprints.NameHash, n => n);
            var keys = hashes.Keys.ToList();
            var refs = await projects.CodeRefs.AsNoTracking().Where(r => r.RepoId == repo.Id && keys.Contains(r.NameHash) && !prPaths.Contains(r.Path)).ToListAsync(ct);
            foreach (var g in refs.GroupBy(r => r.Path).OrderByDescending(g => CodeFiles.IsTest(g.Key)).ThenByDescending(g => g.Count()).Take(6))
            {
                var content = await Content(g.Key);
                if (content is null) continue;
                var names = g.Select(r => hashes[r.NameHash]).ToList();
                foreach (var (start, end) in Mentions(content, names))
                {
                    var test = CodeFiles.IsTest(g.Key);
                    candidates.Add((test ? 1 : 3, new ContextSnippet(test ? "test" : "caller", g.Key, start, end, index.CommitSha, ReviewContext.Numbered(content, start, end),
                        $"{(test ? "tests" : "uses")} {string.Join(", ", names.Where(n => Regex.IsMatch(ReviewContext.Numbered(content, start, end), $@"\b{Regex.Escape(n)}\b")))}")));
                }
            }
        }

        // Definitions of what the new code uses, when they live outside the pull request.
        var used = ReviewContext.UsedNames(files).Except(changedNames).ToList();
        if (used.Count > 0)
        {
            var defs = await projects.CodeSymbols.AsNoTracking().Where(s => s.RepoId == repo.Id && used.Contains(s.Name) && !prPaths.Contains(s.Path)).ToListAsync(ct);
            foreach (var d in defs.GroupBy(d => d.Name).Where(g => g.Count() <= 2).SelectMany(g => g).OrderBy(d => used.IndexOf(d.Name)).Take(12))
            {
                var content = await Content(d.Path);
                if (content is null) continue;
                var end = Math.Min(d.EndLine, d.Line + MaxSnippetLines - 1);
                candidates.Add((2, new ContextSnippet("definition", d.Path, d.Line, end, index.CommitSha, ReviewContext.Numbered(content, d.Line, end), $"defines {d.Name}")));
            }
        }

        // Code that looks like the new code (shares fingerprints) without being a full copy.
        foreach (var s in similar.Take(5))
        {
            var content = await Content(s.Path);
            if (content is null) continue;
            var (start, end) = (Math.Max(1, s.Start - 3), Math.Min(s.Start - 3 + MaxSnippetLines, s.End + 3));
            candidates.Add((4, new ContextSnippet("similar", s.Path, start, end, s.Sha, ReviewContext.Numbered(content, start, end), "similar to the new code")));
        }

        // Highest priority first; a snippet that does not fit is skipped so smaller ones can still use the budget.
        var chosen = new List<ContextSnippet>();
        var left = budgetTokens;
        foreach (var (_, s) in candidates.OrderBy(c => c.Priority))
        {
            if (chosen.Any(c => c.Path == s.Path && c.Start <= s.End && s.Start <= c.End)) continue;
            if (s.Tokens > left) continue;
            chosen.Add(s);
            left -= s.Tokens;
        }
        return chosen;
    }

    /// <summary>Line ranges (with 3 lines of context, merged, at most 40 lines each) where any of <paramref name="names"/> appears.</summary>
    private static IEnumerable<(int Start, int End)> Mentions(string content, List<string> names)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var pattern = new Regex(@"\b(" + string.Join('|', names.Select(Regex.Escape)) + @")\b");
        var hits = lines.Select((l, i) => (l, i + 1)).Where(x => pattern.IsMatch(x.l)).Select(x => x.Item2).ToList();
        int? start = null, end = null;
        foreach (var h in hits)
        {
            if (start is not null && h - 3 <= end + 1 && h + 3 - start.Value < 40) { end = Math.Min(lines.Length, h + 3); continue; }
            if (start is not null) yield return (start.Value, end!.Value);
            start = Math.Max(1, h - 3); end = Math.Min(lines.Length, h + 3);
        }
        if (start is not null) yield return (start.Value, end!.Value);
    }
}

/// <summary>Tools the reviewer may call to read more code itself, within the organization's limit. Read-only, this commit only.</summary>
public sealed class ReviewTools(ProjectsDbContext projects, Repository repo, GitServer server, IGitHost host, GitRepoRef gref, string headSha, IReadOnlyList<PrFile> files)
{
    private const int MaxLines = 150;
    public List<string> Reads { get; } = [];

    public static readonly IReadOnlyList<AgentTool> Definitions =
    [
        new("read_file", "Read lines of a file of this repository at the pull request's head commit. Returns numbered lines (at most 150).",
            new Dictionary<string, object>
            {
                ["path"] = new { type = "string", description = "Path from the repository root" },
                ["start_line"] = new { type = "integer", description = "First line (1-based)" },
                ["end_line"] = new { type = "integer", description = "Last line (inclusive)" },
            }, ["path"]),
        new("find_symbol", "Find where a function, method, class or type is declared in this repository (and in the pull request). Returns path:line ranges.",
            new Dictionary<string, object> { ["name"] = new { type = "string", description = "Exact name" } }, ["name"]),
    ];

    public async Task<string> RunAsync(string tool, JsonElement input, CancellationToken ct)
    {
        switch (tool)
        {
            case "read_file":
            {
                var path = input.TryGetProperty("path", out var p) ? p.GetString()?.Trim().TrimStart('/') : null;
                if (string.IsNullOrEmpty(path) || path.Contains("..")) return "Error: give a path from the repository root.";
                var content = files.FirstOrDefault(f => f.Path == path)?.Content ?? await host.GetFileAsync(server, gref, headSha, path, ct);
                if (content is null) return $"Error: {path} does not exist at this commit.";
                var start = input.TryGetProperty("start_line", out var s) && s.TryGetInt32(out var si) ? Math.Max(1, si) : 1;
                var end = input.TryGetProperty("end_line", out var e) && e.TryGetInt32(out var ei) ? ei : start + MaxLines - 1;
                end = Math.Min(end, start + MaxLines - 1);
                Reads.Add($"{path}:{start}-{end}@{headSha[..7]}");
                var total = content.Count(c => c == '\n') + 1;
                return $"{path} (lines {start}-{Math.Min(end, total)} of {total})\n" + ReviewContext.Numbered(content, start, end);
            }
            case "find_symbol":
            {
                var name = input.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(name)) return "Error: give a name.";
                var prPaths = files.Select(f => f.Path).ToHashSet();
                var inRepo = await projects.CodeSymbols.AsNoTracking().Where(x => x.RepoId == repo.Id && x.Name == name && !prPaths.Contains(x.Path)).Take(20).ToListAsync(ct);
                var inPr = files.SelectMany(f => CodeFiles.Symbols(f.Content).Where(x => x.Name == name).Select(x => $"{f.Path}:{x.Line}-{x.EndLine} ({x.Kind}, changed in this pull request)"));
                var lines = inRepo.Select(x => $"{x.Path}:{x.Line}-{x.EndLine} ({x.Kind})").Concat(inPr).ToList();
                return lines.Count == 0 ? $"No declaration named {name} found." : string.Join("\n", lines);
            }
            default: return $"Error: unknown tool {tool}.";
        }
    }
}
