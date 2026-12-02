using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PrQuality.Access;
using PrQuality.Projects.Git;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;

namespace PrQuality.Projects.Code;

/// <summary>State of a repository's code index (one row per repository).</summary>
public sealed class CodeIndexState
{
    public Guid RepoId { get; set; }
    public string CommitSha { get; set; } = "";
    /// <summary>Indexing | Ready | Failed</summary>
    public string Status { get; set; } = "Indexing";
    public int Files { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class CodeFile
{
    public Guid RepoId { get; set; }
    public string Path { get; set; } = "";
    public string BlobSha { get; set; } = "";
    public int Lines { get; set; }
}

public sealed class CodeFingerprint
{
    public long Id { get; set; }
    public Guid RepoId { get; set; }
    public long Hash { get; set; }
    public string Path { get; set; } = "";
    public int StartLine { get; set; }
    public int EndLine { get; set; }
}

public sealed class CodeSymbol
{
    public long Id { get; set; }
    public Guid RepoId { get; set; }
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>function | method | class | type</summary>
    public string Kind { get; set; } = "function";
    public int Line { get; set; }
    public int EndLine { get; set; }
}

/// <summary>"<see cref="Path"/> mentions the identifier whose hash is <see cref="NameHash"/>" — finds callers without storing source.</summary>
public sealed class CodeRef
{
    public Guid RepoId { get; set; }
    public long NameHash { get; set; }
    public string Path { get; set; } = "";
}

public sealed record SymbolDef(string Name, string Kind, int Line, int EndLine);

/// <summary>Which files are worth indexing and the cheap, regex-based symbol extraction used for them.</summary>
public static partial class CodeFiles
{
    public const long MaxBytes = 200_000;

    [GeneratedRegex(@"\.(cs|java|kt|kts|scala|go|rs|swift|c|cc|cpp|h|hpp|m|js|jsx|mjs|cjs|ts|tsx|vue|svelte|py|rb|php|lua|dart|sql|sh)$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeExtension();
    [GeneratedRegex(@"(^|/)(node_modules|vendor|third_party|dist|build|out|bin|obj|target|coverage|\.git|\.next|\.nuxt|__pycache__|Pods|packages)/|\.min\.(js|css)$|\.(g|generated|designer|pb)\.\w+$|(^|/)(package-lock\.json|yarn\.lock|pnpm-lock\.yaml)$", RegexOptions.IgnoreCase)]
    private static partial Regex Excluded();

    public static bool Eligible(string path, long size) => size <= MaxBytes && CodeExtension().IsMatch(path) && !Excluded().IsMatch(path);

    public static bool IsTest(string path) => RepoAnalyzer.IsTest(path) || Regex.IsMatch(path, @"(^|/)(Test|Tests|test_)\w*|_test\.\w+$|Tests?\.cs$");

    private static readonly (Regex Pattern, string Kind)[] Declarations =
    [
        (new Regex(@"^\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)\s*\(", RegexOptions.Compiled), "function"),
        (new Regex(@"^\s*(?:export\s+)?(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:\([^)]*\)|[A-Za-z_$][\w$]*)\s*(?::[^=]+)?=>", RegexOptions.Compiled), "function"),
        (new Regex(@"^\s*(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(?:public\s+|private\s+|internal\s+|protected\s+)*(?:sealed\s+|static\s+|partial\s+|abstract\s+|data\s+|open\s+)*(?:class|interface|struct|record|enum|trait|object)\s+([A-Za-z_]\w*)", RegexOptions.Compiled), "class"),
        (new Regex(@"^\s*(?:export\s+)?type\s+([A-Za-z_]\w*)\s*(?:<[^>]*>)?\s*=", RegexOptions.Compiled), "type"),
        (new Regex(@"^\s*(?:async\s+)?def\s+([A-Za-z_]\w*)\s*\(", RegexOptions.Compiled), "function"),
        (new Regex(@"^\s*func\s+(?:\([^)]*\)\s*)?([A-Za-z_]\w*)\s*[\[(]", RegexOptions.Compiled), "function"),
        (new Regex(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:async\s+)?fn\s+([A-Za-z_]\w*)", RegexOptions.Compiled), "function"),
        (new Regex(@"^\s*(?:public|private|protected|internal|static|async|override|virtual|abstract|sealed|final|synchronized|extern|unsafe|new|\s)+[\w<>\[\],.?\s]*?\s+([A-Za-z_]\w*)\s*(?:<[^>]*>)?\s*\([^;]*$", RegexOptions.Compiled), "method"),
        (new Regex(@"^\s+(?:async\s+)?(?:static\s+)?(?:get\s+|set\s+)?([A-Za-z_$][\w$]*)\s*\([^)]*\)\s*(?::\s*[^{]+)?\{\s*$", RegexOptions.Compiled), "method"),
    ];

    private static readonly HashSet<string> NotNames = ["if", "for", "while", "switch", "catch", "return", "new", "using", "lock", "foreach", "else", "function", "constructor", "super"];

    /// <summary>Declarations with the line range of their body (braces, or indentation for Python).</summary>
    public static List<SymbolDef> Symbols(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var result = new List<SymbolDef>();
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var (pattern, kind) in Declarations)
            {
                var m = pattern.Match(lines[i]);
                if (!m.Success || NotNames.Contains(m.Groups[1].Value) || m.Groups[1].Value.Length < 2) continue;
                result.Add(new SymbolDef(m.Groups[1].Value, kind, i + 1, EndOf(lines, i)));
                break;
            }
        }
        return result;
    }

    private static int EndOf(string[] lines, int start)
    {
        if (lines[start].TrimEnd().EndsWith(':'))   // Python-like block: ends where indentation returns
        {
            var indent = lines[start].Length - lines[start].TrimStart().Length;
            for (var j = start + 1; j < lines.Length && j < start + 400; j++)
                if (lines[j].Trim().Length > 0 && lines[j].Length - lines[j].TrimStart().Length <= indent) return j;
            return Math.Min(lines.Length, start + 400);
        }
        var depth = 0;
        var opened = false;
        for (var j = start; j < lines.Length && j < start + 400; j++)
        {
            foreach (var c in Regex.Replace(lines[j], @"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`|//.*$", ""))
            {
                if (c == '{') { depth++; opened = true; }
                else if (c == '}') depth--;
            }
            if (opened && depth <= 0) return j + 1;
            if (!opened && j > start + 2) return start + 1;   // declaration without a body (interface member, prototype)
        }
        return Math.Min(lines.Length, start + 1);
    }

    [GeneratedRegex(@"[A-Za-z_$][\w$]{3,}")] private static partial Regex Identifier();

    /// <summary>Distinct identifiers a file mentions (4+ characters), as hashes.</summary>
    public static IEnumerable<long> References(string content) =>
        Identifier().Matches(content).Select(m => m.Value).Distinct().Take(3000).Select(Fingerprints.NameHash);
}

public sealed class CodeIndexPayload { public Guid RepoId { get; set; } public string CommitSha { get; set; } = ""; }

/// <summary>Requests (idempotently) that a repository's code index be brought up to a commit.</summary>
public sealed class CodeIndexService(ProjectsDbContext db, JobQueue jobs)
{
    public async Task EnsureAsync(Repository repo, string sha, CancellationToken ct)
    {
        var state = await db.CodeIndexes.AsNoTracking().FirstOrDefaultAsync(s => s.RepoId == repo.Id, ct);
        if (state is { Status: "Ready" } && state.CommitSha == sha) return;
        await jobs.EnqueueAsync(repo.OrgId, "code.index", new CodeIndexPayload { RepoId = repo.Id, CommitSha = sha }, $"code:{repo.Id}:{sha}", $"code:{repo.Id}", ct: ct);
    }
}

/// <summary>
/// Brings the code index of a repository to a commit. Files are compared by content id (blob sha): unchanged files are never
/// downloaded or processed again, so after the first run only the files changed since the last indexed commit cost anything.
/// No AI is involved.
/// </summary>
public sealed class CodeIndexHandler(ProjectsDbContext db, AccessDbContext access, IEnumerable<IGitHost> hosts, IConfiguration config, IClock clock, ILogger<CodeIndexHandler> log) : IJobHandler
{
    public string Kind => "code.index";

    public async Task<JobOutcome> HandleAsync(JobContext ctx)
    {
        var ct = ctx.CancellationToken;
        var p = ctx.Payload<CodeIndexPayload>();
        var repo = await db.Repos.AsNoTracking().FirstOrDefaultAsync(r => r.Id == p.RepoId, ct);
        if (repo is null) return new JobOutcome.Done(new { skipped = "repo_missing" });
        var server = await access.GitServers.AsNoTracking().FirstAsync(s => s.Id == repo.GitServerId, ct);
        var host = hosts.First(h => h.Kind == server.Kind);
        var gref = new GitRepoRef(repo.Owner, repo.Name);
        var state = await db.CodeIndexes.FirstOrDefaultAsync(s => s.RepoId == repo.Id, ct);
        if (state is null) { state = new CodeIndexState { RepoId = repo.Id }; db.CodeIndexes.Add(state); }
        if (state.Status == "Ready" && state.CommitSha == p.CommitSha) return new JobOutcome.Done(new { upToDate = true });
        var previousReady = state.Status == "Ready";
        state.Status = previousReady ? "Ready" : "Indexing";   // a stale but complete index stays usable while it is updated
        state.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);

        try
        {
            var maxFiles = config.GetValue("Code:MaxFiles", 5000);
            var tree = (await host.GetTreeEntriesAsync(server, gref, p.CommitSha, ct)).Where(e => CodeFiles.Eligible(e.Path, e.Size)).Take(maxFiles).ToDictionary(e => e.Path);
            var known = await db.CodeFiles.AsNoTracking().Where(f => f.RepoId == repo.Id).ToDictionaryAsync(f => f.Path, ct);
            var removed = known.Keys.Where(k => !tree.ContainsKey(k)).ToList();
            var changed = tree.Values.Where(e => !known.TryGetValue(e.Path, out var f) || f.BlobSha != e.Sha).ToList();
            log.LogInformation("Code index {Repo}@{Sha}: {Changed} changed, {Removed} removed, {Total} files", repo.FullName, p.CommitSha[..Math.Min(7, p.CommitSha.Length)], changed.Count, removed.Count, tree.Count);

            await RemoveAsync(repo.Id, removed, ct);
            var done = 0;
            foreach (var batch in changed.Chunk(25))
            {
                await RemoveAsync(repo.Id, batch.Select(e => e.Path).ToList(), ct);
                foreach (var entry in batch)
                {
                    var content = await host.GetFileAsync(server, gref, p.CommitSha, entry.Path, ct);
                    if (content is null) continue;
                    Add(repo.Id, entry, content);
                }
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                done += batch.Length;
                // Progress is the index itself (files carry their blob sha), so a restarted job continues where it stopped.
                if (!await ctx.SaveCheckpointAsync(new { done, total = changed.Count })) return new JobOutcome.Cancelled();
            }

            state = await db.CodeIndexes.FirstAsync(s => s.RepoId == repo.Id, ct);
            state.CommitSha = p.CommitSha; state.Status = "Ready"; state.Files = tree.Count; state.Error = null; state.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct);
            return new JobOutcome.Done(new { changed = changed.Count, removed = removed.Count, files = tree.Count });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            state = await db.CodeIndexes.FirstAsync(s => s.RepoId == repo.Id, CancellationToken.None);
            if (state.Status != "Ready") state.Status = ctx.Job.Attempt >= ctx.Job.MaxAttempts ? "Failed" : "Indexing";
            state.Error = ex.Message.Length > 1900 ? ex.Message[..1900] : ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private void Add(Guid repoId, GitTreeEntry entry, string content)
    {
        var lines = Fingerprints.Normalize(content);
        db.CodeFiles.Add(new CodeFile { RepoId = repoId, Path = entry.Path, BlobSha = entry.Sha, Lines = content.Count(c => c == '\n') + 1 });
        foreach (var s in Fingerprints.Winnow(Fingerprints.Shingles(lines)))
            db.CodeFingerprints.Add(new CodeFingerprint { RepoId = repoId, Hash = s.Hash, Path = entry.Path, StartLine = s.StartLine, EndLine = s.EndLine });
        foreach (var s in CodeFiles.Symbols(content).Take(500))
            db.CodeSymbols.Add(new CodeSymbol { RepoId = repoId, Path = entry.Path, Name = s.Name.Length > 250 ? s.Name[..250] : s.Name, Kind = s.Kind, Line = s.Line, EndLine = s.EndLine });
        foreach (var h in CodeFiles.References(content))
            db.CodeRefs.Add(new CodeRef { RepoId = repoId, NameHash = h, Path = entry.Path });
    }

    private async Task RemoveAsync(Guid repoId, List<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return;
        await db.CodeFingerprints.Where(f => f.RepoId == repoId && paths.Contains(f.Path)).ExecuteDeleteAsync(ct);
        await db.CodeSymbols.Where(f => f.RepoId == repoId && paths.Contains(f.Path)).ExecuteDeleteAsync(ct);
        await db.CodeRefs.Where(f => f.RepoId == repoId && paths.Contains(f.Path)).ExecuteDeleteAsync(ct);
        await db.CodeFiles.Where(f => f.RepoId == repoId && paths.Contains(f.Path)).ExecuteDeleteAsync(ct);
    }
}
