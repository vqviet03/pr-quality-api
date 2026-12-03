using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PrQuality.Access;
using PrQuality.Projects;
using PrQuality.Projects.Git;
using PrQuality.Shared;

namespace PrQuality.Review;

/// <summary>
/// Findings of a pull request live across its reviews: each review carries the findings of the last published one with their
/// codes and Git threads. An open finding the new commit fixed is resolved; numbering continues, so a code always means
/// the same problem on this pull request.
/// </summary>
public sealed partial class FindingCarry
{
    public ReviewRun? Previous { get; private init; }
    public List<Finding> Findings { get; private init; } = [];
    private Dictionary<Guid, string> _requirementText = [];

    /// <summary>Open findings the reviewer itself reported: the reviewer says whether the new commit fixed them.</summary>
    public IEnumerable<Finding> OpenFromAi => Findings.Where(f => f.Origin == "ai" && FindingStatus.IsActive(f.Status));

    public static async Task<FindingCarry> LoadAsync(ReviewDbContext db, ReviewRun run, CancellationToken ct)
    {
        // The last review that finished; it is marked stale once the pull request gets a new commit, which is exactly when it is carried.
        var prev = await db.Runs.AsNoTracking().Where(r => r.PrId == run.PrId && r.Id != run.Id && r.CompletedAt != null)
            .OrderByDescending(r => r.CompletedAt).FirstOrDefaultAsync(ct);
        if (prev is null) return new FindingCarry();
        return new FindingCarry
        {
            Previous = prev,
            Findings = await db.Findings.AsNoTracking().Where(f => f.ReviewRunId == prev.Id).OrderBy(f => f.Code).ToListAsync(ct),
            _requirementText = await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == prev.Id).ToDictionaryAsync(r => r.Id, r => r.TextHash, ct),
        };
    }

    [GeneratedRegex(@"^F-(\d+)$")] private static partial Regex CodeNumber();

    /// <summary>Number for the next new finding of the pull request (codes are never reused).</summary>
    public static async Task<int> NextNumberAsync(ReviewDbContext db, Guid prId, CancellationToken ct)
    {
        var codes = await db.Findings.AsNoTracking().Where(f => f.PrId == prId).Select(f => f.Code).Distinct().ToListAsync(ct);
        codes.AddRange(db.Findings.Local.Where(f => f.PrId == prId).Select(f => f.Code));
        return codes.Select(c => CodeNumber().Match(c)).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max() + 1;
    }

    /// <summary>
    /// Copies the earlier findings into this review. An open one is resolved when the reviewer says it is fixed (reviewer's
    /// findings) or its copied code is gone (clones); runtime findings wait for their scenarios to pass again.
    /// </summary>
    public List<Finding> CarryInto(ReviewRun run, IReadOnlyList<Requirement> reqs, IReadOnlyList<PreviousStatus> verdicts, IReadOnlySet<string> cloneFingerprints, DateTimeOffset now)  // cloneFingerprints: clones and fixed-rule hits detected at this commit
    {
        var list = new List<Finding>();
        foreach (var f in Findings)
        {
            var c = Copy(f, run.Id, now);
            c.RequirementId = f.RequirementId is { } rid && _requirementText.TryGetValue(rid, out var hash) ? reqs.FirstOrDefault(r => r.TextHash == hash)?.Id : null;
            if (FindingStatus.IsActive(f.Status))
            {
                var isFixed = false;
                if (f.Origin == "ai" && verdicts.FirstOrDefault(v => v.Code == f.Code) is { } v)
                {
                    isFixed = v.Status == "fixed";
                    if (v.Status == "still_open" && v.Path is { Length: > 0 }) { c.FilePath = v.Path; c.Line = v.Line ?? c.Line; c.EndLine = c.Line; }
                }
                else if (f.Origin is "clone" or "rule") isFixed = !cloneFingerprints.Contains(f.Fingerprint);   // found without AI: fixed once no longer detected
                if (isFixed) { c.Status = "resolved"; c.ResolvedSha = run.HeadSha; c.ResolvedBy = "review"; }
                else if (f.Origin != "runtime") c.CommitSha = run.HeadSha;
            }
            list.Add(c);
        }
        return list;
    }

    public static Finding Copy(Finding f, Guid runId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), ReviewRunId = runId, PrId = f.PrId, RepoId = f.RepoId, Code = f.Code, Title = f.Title, Summary = f.Summary, Condition = f.Condition,
        Impact = f.Impact, Severity = f.Severity, Verification = f.Verification, Status = f.Status, FilePath = f.FilePath, Line = f.Line, EndLine = f.EndLine,
        CommitSha = f.CommitSha, RequirementId = f.RequirementId, Category = f.Category, EvidenceJson = f.EvidenceJson, SourcesJson = f.SourcesJson,
        Fingerprint = f.Fingerprint, GitCommentId = f.GitCommentId, GitCommentUrl = f.GitCommentUrl, Origin = f.Origin, ResolvedSha = f.ResolvedSha,
        ResolvedBy = f.ResolvedBy, GitInline = f.GitInline, GitThreadState = f.GitThreadState, SecurityJson = f.SecurityJson, CreatedAt = now,
    };
}

/// <summary>
/// Keeps Git review threads in step with findings: a resolved or dismissed finding resolves its thread (with a reply saying the
/// commit that fixed it, when a review found it fixed), an open one reopens it. Failures are logged; the next sync retries.
/// </summary>
public sealed class ReviewThreadSync(ReviewDbContext db, ILogger<ReviewThreadSync> log)
{
    public static string Marker(Guid prId, string code) => $"prq:finding:{prId}:{code}";

    public async Task SyncAsync(GitServer server, IGitHost host, GitRepoRef gref, int prNumber, IEnumerable<Finding> findings, CancellationToken ct)
    {
        foreach (var f in findings.Where(f => f.GitInline && f.GitCommentId is not null).GroupBy(f => f.Code).Select(g => g.First()))
        {
            var want = FindingStatus.IsClosed(f.Status) ? "resolved" : "open";
            if (f.GitThreadState == want || (want == "open" && f.GitThreadState is null)) continue;
            try
            {
                if (want == "resolved" && f.ResolvedBy == "review" && f.ResolvedSha is { Length: >= 7 } sha)
                    await host.ReplyToCommentAsync(server, gref, prNumber, f.GitCommentId!, $"Đã sửa ở commit `{sha[..7]}` (PR Quality đánh giá lại).\n\n<!-- {Marker(f.PrId, f.Code)}:resolved:{sha} -->", ct);
                if (!await host.SetThreadResolvedAsync(server, gref, prNumber, f.GitCommentId!, want == "resolved", ct)) continue;
                await SetThreadStateAsync(f.PrId, f.Code, want, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not {Action} the Git thread of {Code} on PR #{Number}", want == "resolved" ? "resolve" : "reopen", f.Code, prNumber);
            }
        }
    }

    /// <summary>Every copy of a finding (one per review) shares its Git thread state.</summary>
    private async Task SetThreadStateAsync(Guid prId, string code, string state, CancellationToken ct)
    {
        foreach (var x in db.Findings.Local.Where(x => x.PrId == prId && x.Code == code)) x.GitThreadState = state;
        await db.Findings.Where(x => x.PrId == prId && x.Code == code).ExecuteUpdateAsync(u => u.SetProperty(x => x.GitThreadState, state), ct);
    }

    /// <summary>
    /// Sets a finding's status on every copy of it (every review of the pull request), records the change in its history
    /// (who, from, to, reason) and returns the copies.
    /// </summary>
    public async Task<List<Finding>> SetStatusAsync(Guid prId, string code, string status, string by, string? sha, CancellationToken ct,
        string? reason = null, string? note = null, Guid? byUser = null, string? byName = null, DateTimeOffset? at = null)
    {
        var copies = await db.Findings.Where(x => x.PrId == prId && x.Code == code).ToListAsync(ct);
        var from = copies.OrderByDescending(x => x.CreatedAt).FirstOrDefault()?.Status;
        var now = at ?? DateTimeOffset.UtcNow;
        foreach (var x in copies)
        {
            x.Status = status;
            (x.ResolvedBy, x.ResolvedSha) = FindingStatus.IsClosed(status) ? (by, sha) : (null, null);
            x.IgnoreReason = status == FindingStatus.Ignored ? reason : null;
            x.StatusNote = note;
            if (by == "user") { x.StatusBy = byUser; x.StatusAt = now; }
        }
        if (from is not null && (from != status || reason is not null || note is not null))
            db.StatusChanges.Add(new FindingStatusChange { Id = Guid.NewGuid(), PrId = prId, Code = code, From = from, To = status, Reason = reason, Note = note, ByKind = by, ByUser = byUser, ByName = byName, At = now });
        await db.SaveChangesAsync(ct);
        return copies;
    }
}

/// <summary>A person resolved or reopened a review thread on Git: the finding follows.</summary>
public sealed class ReviewThreadListener(ReviewDbContext db, ProjectsDbContext projects, ReviewThreadSync sync, IAuditSink audit) : IReviewThreadListener
{
    public async Task OnThreadChangedAsync(Repository repo, int prNumber, IReadOnlyList<string> commentIds, bool resolved, CancellationToken ct)
    {
        var pr = await projects.Pulls.AsNoTracking().FirstOrDefaultAsync(p => p.RepoId == repo.Id && p.Number == prNumber, ct);
        if (pr is null) return;
        var state = resolved ? "resolved" : "open";
        var hits = await db.Findings.AsNoTracking().Where(f => f.PrId == pr.Id && f.GitCommentId != null && commentIds.Contains(f.GitCommentId))
            .Select(f => new { f.Code, f.Status, f.GitThreadState }).Distinct().ToListAsync(ct);
        foreach (var h in hits.GroupBy(h => h.Code).Select(g => g.First()))
        {
            await db.Findings.Where(f => f.PrId == pr.Id && f.Code == h.Code).ExecuteUpdateAsync(u => u.SetProperty(f => f.GitThreadState, state), ct);
            // Our own change of the thread comes back as a webhook: the finding already has the matching status.
            var isClosed = FindingStatus.IsClosed(h.Status);
            if (isClosed == resolved) continue;
            await sync.SetStatusAsync(pr.Id, h.Code, resolved ? "resolved" : "open", "git", resolved ? pr.HeadSha : null, ct);
            await audit.WriteAsync("finding.status_changed", "finding", h.Code, new { pr = prNumber, status = resolved ? "resolved" : "open", by = "git" }, repo.Id);
        }
    }
}
