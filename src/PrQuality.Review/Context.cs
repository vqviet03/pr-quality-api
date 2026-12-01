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
    public static string Summary(Repository repo, MapContent? map) => RepoCode.Summary(repo, map);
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

/// <summary>The reviewer's tools: the shared repository tools at the pull request's head, with the pull request's own files.</summary>
public static class ReviewTools
{
    public static IReadOnlyList<AgentTool> Definitions => RepoTools.Definitions;

    public static RepoTools Create(ProjectsDbContext projects, Repository repo, GitServer server, IGitHost host, GitRepoRef gref, string headSha, IReadOnlyList<PrFile> files) =>
        new(projects, repo.Id, new GitRepoFiles(host, server, gref, headSha, files.ToDictionary(f => f.Path, f => f.Content)));
}
