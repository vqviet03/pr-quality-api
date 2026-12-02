using System.Text;
using Microsoft.EntityFrameworkCore;
using PrQuality.Execution;

namespace PrQuality.Review;

/// <summary>The latest review of a pull request (criteria with verdicts, findings), for the Runbox agent.</summary>
public sealed class ReviewPullContext(ReviewDbContext db) : IPullContextSource
{
    public string Topic => "review";

    public async Task<string> DescribeAsync(Guid prId, string? focus, CancellationToken ct)
    {
        var run = await db.Runs.AsNoTracking().Where(r => r.PrId == prId && r.Status == "Completed").OrderByDescending(r => r.CompletedAt).FirstOrDefaultAsync(ct)
            ?? await db.Runs.AsNoTracking().Where(r => r.PrId == prId).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
        if (run is null) return "This pull request has not been reviewed yet.";
        var reqs = await db.Requirements.AsNoTracking().Where(r => r.ReviewRunId == run.Id).OrderBy(r => r.Order).ToListAsync(ct);
        var findings = await db.Findings.AsNoTracking().Where(f => f.ReviewRunId == run.Id).OrderBy(f => f.Code).ToListAsync(ct);
        if (focus is { Length: > 0 })
        {
            if (findings.FirstOrDefault(f => f.Code.Equals(focus, StringComparison.OrdinalIgnoreCase)) is { } f)
                return $"{f.Code} · {f.Title} ({f.Severity}, {f.Verification}, {f.Status}) at {f.FilePath}:{f.Line} on {f.CommitSha[..Math.Min(7, f.CommitSha.Length)]}\n" +
                       $"Summary: {f.Summary}\nCondition: {f.Condition}\nImpact: {f.Impact}\nEvidence: {f.EvidenceJson}";
            if (reqs.FirstOrDefault(r => r.Code.Equals(focus, StringComparison.OrdinalIgnoreCase)) is { } r)
                return $"{r.Code} [{r.Kind}] {r.Text}\nVerdict: {r.Status}. {r.Rationale}\nSource: {r.Source}\nEvidence: {r.EvidenceJson}";
            return $"No finding or criterion {focus} in the latest review.";
        }
        var sb = new StringBuilder();
        sb.AppendLine($"Review of commit {run.HeadSha[..Math.Min(7, run.HeadSha.Length)]} (description v{run.DescVersion}), {run.Status}{(run.StatusDetail is null ? "" : $": {run.StatusDetail}")}.");
        if (!string.IsNullOrWhiteSpace(run.Summary)) sb.AppendLine($"Summary: {run.Summary}");
        if (!string.IsNullOrWhiteSpace(run.TestGuide)) sb.AppendLine($"Test guide: {run.TestGuide}");
        sb.AppendLine(reqs.Count == 0 ? "Criteria: none." : "Criteria:");
        foreach (var r in reqs) sb.AppendLine($"- {r.Code} [{r.Status}] {r.Text}{(string.IsNullOrWhiteSpace(r.Rationale) ? "" : $" — {r.Rationale}")}");
        sb.AppendLine(findings.Count == 0 ? "Findings: none." : "Findings:");
        foreach (var f in findings) sb.AppendLine($"- {f.Code} [{f.Severity}, {f.Status}] {f.Title} at {f.FilePath}:{f.Line} — {f.Summary}");
        return sb.ToString();
    }
}
