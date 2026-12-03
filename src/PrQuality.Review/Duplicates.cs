using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PrQuality.Access;
using PrQuality.Projects;
using PrQuality.Projects.Code;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Review;

/// <summary>A file of the pull request at its head commit, with the line numbers the pull request added or changed.</summary>
public sealed record PrFile(string Path, string Content, HashSet<int> AddedLines);

/// <summary>New code in <see cref="Path"/> that repeats <see cref="TargetPath"/> (in the repository or elsewhere in the pull request).</summary>
public sealed record CodeClone(string Path, int Start, int End, string TargetPath, int TargetStart, int TargetEnd, string TargetSha, int Lines, bool InPullRequest, long Hash);

/// <summary>
/// Finds copied code without AI: candidates come from the repository's winnowed fingerprints, then each candidate file is
/// aligned shingle by shingle to measure the exact copied range. Only copies that include lines this pull request adds are
/// reported, and only when they are at least <see cref="Fingerprints.MinCloneLines"/> significant lines long.
/// </summary>
public sealed record DuplicateResult(List<CodeClone> Clones, List<SimilarRegion> Similar);

public sealed class DuplicateFinder(ProjectsDbContext projects)
{
    /// <summary>Fingerprints found in more files than this are boilerplate (license headers, generated patterns).</summary>
    private const int CommonHashFiles = 8;
    private const int MaxCandidateFiles = 10;

    public async Task<DuplicateResult> FindAsync(Repository repo, GitServer server, IGitHost host, GitRepoRef gref, IReadOnlyList<PrFile> files, string headSha, CancellationToken ct)
    {
        var prPaths = files.Select(f => f.Path).ToHashSet();
        var sources = files.Where(f => CodeFiles.Eligible(f.Path, f.Content.Length))
            .Select(f => (File: f, Lines: Fingerprints.Normalize(f.Content))).Select(x => (x.File, x.Lines, Shingles: Fingerprints.Shingles(x.Lines))).ToList();
        var relevant = sources.SelectMany(s => s.Shingles.Where(sh => Touches(s.Lines, sh, s.File.AddedLines)).Select(sh => sh.Hash)).ToHashSet();
        if (relevant.Count == 0) return new([], []);

        // Candidate files: indexed files (not changed by this PR) that share fingerprints with the new code.
        var index = await projects.CodeIndexes.AsNoTracking().FirstOrDefaultAsync(s => s.RepoId == repo.Id, ct);
        var hits = new List<(long Hash, string Path, int Start, int End)>();
        if (index is { Status: "Ready" })
            foreach (var chunk in relevant.Chunk(1000))
            {
                var c = chunk.ToList();
                hits.AddRange((await projects.CodeFingerprints.AsNoTracking().Where(f => f.RepoId == repo.Id && c.Contains(f.Hash)).Select(f => new { f.Hash, f.Path, f.StartLine, f.EndLine }).ToListAsync(ct))
                    .Select(x => (x.Hash, x.Path, x.StartLine, x.EndLine)));
            }
        var common = hits.GroupBy(h => h.Hash).Where(g => g.Select(x => x.Path).Distinct().Count() > CommonHashFiles).Select(g => g.Key).ToHashSet();
        var candidates = hits.Where(h => !common.Contains(h.Hash) && !prPaths.Contains(h.Path))
            .GroupBy(h => h.Path).OrderByDescending(g => g.Count()).Take(MaxCandidateFiles).Select(g => g.Key).ToList();

        var targets = new List<(string Path, string Sha, bool InPr, List<CodeLine> Lines, List<Shingle> Shingles)>();
        foreach (var path in candidates)
        {
            var content = await host.GetFileAsync(server, gref, index!.CommitSha, path, ct);
            if (content is null) continue;
            var lines = Fingerprints.Normalize(content);
            targets.Add((path, index.CommitSha, false, lines, Fingerprints.Shingles(lines)));
        }
        targets.AddRange(sources.Select(s => (s.File.Path, headSha, true, s.Lines, s.Shingles)));

        var clones = new List<CodeClone>();
        foreach (var s in sources)
            foreach (var t in targets)
                clones.AddRange(Align(s.File, s.Lines, s.Shingles, t.Path, t.Sha, t.InPr, t.Lines, t.Shingles, common));
        // One report per copied range: keep the longest match for overlapping source ranges.
        var kept = new List<CodeClone>();
        foreach (var c in clones.OrderByDescending(c => c.Lines).ThenBy(c => c.InPullRequest))
            if (!kept.Any(k => k.Path == c.Path && k.Start <= c.End && c.Start <= k.End)
                && !kept.Any(k => k.InPullRequest && c.InPullRequest && k.Path == c.TargetPath && k.TargetPath == c.Path && k.Start <= c.TargetEnd && c.TargetStart <= k.End))
                kept.Add(c);
        var reported = kept.OrderBy(c => c.Path).ThenBy(c => c.Start).Take(10).ToList();
        // Shared fingerprints that are not a reported copy: similar code the reviewer should see (pattern to follow, or a near copy).
        var similar = hits.Where(h => !common.Contains(h.Hash) && !prPaths.Contains(h.Path) && !reported.Any(c => c.TargetPath == h.Path && c.TargetStart <= h.End && h.Start <= c.TargetEnd))
            .GroupBy(h => h.Path).OrderByDescending(g => g.Count())
            .Select(g => new SimilarRegion(g.Key, g.Min(x => x.Start), Math.Min(g.Max(x => x.End), g.Min(x => x.Start) + 50), index!.CommitSha)).Take(5).ToList();
        return new(reported, similar);
    }

    /// <summary>A shingle counts as new code when one of its significant lines was added by the pull request.</summary>
    private static bool Touches(List<CodeLine> lines, Shingle sh, HashSet<int> added) =>
        lines.Skip(sh.Index).Take(Fingerprints.K).Any(l => added.Contains(l.Line));

    private static IEnumerable<CodeClone> Align(PrFile file, List<CodeLine> lines, List<Shingle> shingles, string targetPath, string targetSha, bool inPr,
        List<CodeLine> tLines, List<Shingle> tShingles, HashSet<long> common)
    {
        var byHash = tShingles.Where(t => !common.Contains(t.Hash)).GroupBy(t => t.Hash).ToDictionary(g => g.Key, g => g.Select(x => x.Index).ToList());
        var used = new HashSet<(int, int)>();
        for (var i = 0; i < shingles.Count; i++)
        {
            if (!byHash.TryGetValue(shingles[i].Hash, out var js)) continue;
            foreach (var j0 in js)
            {
                if (used.Contains((i, j0))) continue;
                // Within the same file, a range never matches itself.
                if (inPr && targetPath == file.Path && Math.Abs(j0 - i) < Fingerprints.K) continue;
                var len = 0;
                while (i + len < shingles.Count && j0 + len < tShingles.Count && shingles[i + len].Hash == tShingles[j0 + len].Hash)
                {
                    used.Add((i + len, j0 + len));
                    len++;
                }
                var count = len + Fingerprints.K - 1;
                if (count < Fingerprints.MinCloneLines) continue;
                var srcLines = lines.Skip(i).Take(count).ToList();
                if (!srcLines.Any(l => file.AddedLines.Contains(l.Line))) continue;
                var tgt = tLines.Skip(j0).Take(count).ToList();
                // In the PR itself, report a copy once (from the later range) and only when the other range is not also all new.
                if (inPr && targetPath == file.Path && j0 > i) continue;
                yield return new CodeClone(file.Path, srcLines[0].Line, srcLines[^1].Line, targetPath, tgt[0].Line, tgt[^1].Line, targetSha, count, inPr, shingles[i].Hash);
            }
        }
    }

    /// <summary>Line numbers added on the right or removed on the left of a unified patch.</summary>
    public static HashSet<int> AddedFromPatch(string patch, bool removed = false)
    {
        var changed = new HashSet<int>();
        var line = 0;
        var marker = removed ? '-' : '+';
        var other = removed ? '+' : '-';
        foreach (var raw in patch.Replace("\r\n", "\n").Split('\n'))
        {
            var h = Regex.Match(raw, @"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@");
            if (h.Success) { line = int.Parse(h.Groups[removed ? 1 : 2].Value); continue; }
            if (line == 0 || raw.Length == 0 || raw[0] == other || raw[0] == '\\') continue;
            if (raw[0] == marker) changed.Add(line);
            if (raw[0] == marker || raw[0] == ' ') line++;
        }
        return changed;
    }

    public static Finding ToFinding(CodeClone c, ReviewRun run, PullRequest pr, Repository repo, int number, DateTimeOffset now)
    {
        var where = c.InPullRequest ? "cũng trong PR này" : "đã có trên nhánh chính";
        return new Finding
        {
            Id = Guid.NewGuid(), ReviewRunId = run.Id, PrId = pr.Id, RepoId = repo.Id, Code = $"F-{number:00}",
            Title = $"Code lặp lại: {c.Path}:{c.Start}–{c.End} giống {c.TargetPath}:{c.TargetStart}–{c.TargetEnd}",
            Summary = $"{c.Lines} dòng code mới ở {c.Path} (dòng {c.Start}–{c.End}) gần như trùng với {c.TargetPath} (dòng {c.TargetStart}–{c.TargetEnd}, {where}). " +
                      "So sánh bỏ qua khác biệt về tên biến, giá trị, khoảng trắng và chú thích. Phát hiện tự động, không dùng AI.",
            Impact = "Hai bản sao dễ lệch nhau khi một bên được sửa lỗi sau này.",
            Condition = "Dùng lại đoạn code sẵn có hoặc tách phần chung thành một hàm.",
            Severity = c.Lines >= 25 ? "medium" : "low", Verification = "verified", Category = "duplication",
            FilePath = c.Path, Line = c.Start, EndLine = c.End, CommitSha = run.HeadSha,
            SourcesJson = Json.Serialize(new[] { new SourceRef(c.Path, c.Start, c.End, run.HeadSha), new SourceRef(c.TargetPath, c.TargetStart, c.TargetEnd, c.TargetSha) }),
            EvidenceJson = Json.Serialize(new[]
            {
                new EvidenceRef("source", null, null, $"{c.Path}:{c.Start}-{c.End}", "observed", [], run.HeadSha[..7]),
                new EvidenceRef("source", null, null, $"{c.TargetPath}:{c.TargetStart}-{c.TargetEnd}", "observed", [], c.TargetSha[..Math.Min(7, c.TargetSha.Length)]),
            }),
            Fingerprint = Hashing.Sha256Hex($"duplication|{c.Path}|{c.TargetPath}|{c.Hash}"), CreatedAt = now,
        };
    }
}
