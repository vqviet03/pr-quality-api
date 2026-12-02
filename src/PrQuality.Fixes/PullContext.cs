using System.Text;
using Microsoft.EntityFrameworkCore;
using PrQuality.Execution;
using PrQuality.Review;

namespace PrQuality.Fixes;

/// <summary>Fix options (solutions) of a pull request with their drafts and checks, for the Runbox agent.</summary>
public sealed class SolutionsPullContext(FixesDbContext db, ReviewDbContext review) : IPullContextSource
{
    public string Topic => "solutions";

    public async Task<string> DescribeAsync(Guid prId, string? focus, CancellationToken ct)
    {
        var sols = await db.Solutions.AsNoTracking().Where(s => s.PrId == prId).OrderBy(s => s.CreatedAt).ToListAsync(ct);
        if (sols.Count == 0) return "No fix options have been proposed for this pull request.";
        var ids = sols.Select(s => s.Id).ToList();
        var drafts = await db.Drafts.AsNoTracking().Where(d => ids.Contains(d.SolutionId)).ToListAsync(ct);
        var findingIds = sols.Select(s => s.FindingId).Distinct().ToList();
        var findings = await review.Findings.AsNoTracking().Where(f => findingIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => $"{f.Code} {f.Title}", ct);
        var sb = new StringBuilder();
        foreach (var s in sols.Where(s => focus is not { Length: > 0 } || s.Label.Equals(focus, StringComparison.OrdinalIgnoreCase)))
        {
            var latest = drafts.Where(d => d.SolutionId == s.Id).MaxBy(d => d.Version);
            sb.AppendLine($"- Option {s.Label} for {findings.GetValueOrDefault(s.FindingId, "?")}: {s.Title} [{s.Status}]" +
                (latest is null ? ", no draft" : $", draft v{latest.Version} checks {latest.VerificationStatus ?? "not run"}"));
            if (focus is { Length: > 0 })
            {
                sb.AppendLine($"  Rationale: {s.Rationale}");
                if (latest is not null) sb.AppendLine($"  Patch:\n{(latest.PatchText.Length > 8000 ? latest.PatchText[..8000] + "\n…" : latest.PatchText)}");
            }
        }
        return sb.Length == 0 ? $"No option {focus}." : sb.ToString();
    }
}
