using Microsoft.EntityFrameworkCore;
using PrQuality.Fixes;
using PrQuality.Shared;

namespace PrQuality.Api;

/// <summary>
/// One-time data repairs run shortly after start. Each has a key recorded in fixes.repairs, so it runs once, on one instance.
/// </summary>
public sealed class DataRepairs(IServiceScopeFactory scopes, IClock clock, ILogger<DataRepairs> log) : BackgroundService
{
    /// <summary>
    /// Solutions proposed before the answer contracts that came back without a usable answer ("Cần làm rõ hướng sửa", no version):
    /// proposed again from the start, so the new contract and its checks apply. The findings stay as they are.
    /// </summary>
    public const string LegacySolutions = "2026-12-legacy-solutions";
    public const string LegacyTitle = "Cần làm rõ hướng sửa";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), stop).ContinueWith(_ => { });
        if (stop.IsCancellationRequested) return;
        try { await RegenerateLegacySolutionsAsync(stop); }
        catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "Data repair {Key} failed", LegacySolutions); }
    }

    public async Task<int> RegenerateLegacySolutionsAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FixesDbContext>();
        var busy = new[] { "Proposing", "Reworking", "Checking", "Published", "ReadyToPublish" };
        var broken = await db.Solutions.Where(s => s.Title == LegacyTitle && s.CurrentVersion == 0 && !busy.Contains(s.Status) && !db.Drafts.Any(d => d.SolutionId == s.Id)).ToListAsync(ct);
        // Claim the repair first: another instance starting at the same time does nothing.
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO fixes.repairs (\"Key\", \"DoneAt\", \"Detail\") VALUES ({LegacySolutions}, {clock.UtcNow}, {string.Join(",", broken.Select(s => s.Id))}) ON CONFLICT DO NOTHING", ct);
        if (claimed == 0) return 0;
        var svc = scope.ServiceProvider.GetRequiredService<FixService>();
        var done = 0;
        foreach (var s in broken)
        {
            try { await svc.RetryAsync(s, ct); done++; }
            catch (Exception ex) { log.LogWarning(ex, "Could not regenerate solution {Id}", s.Id); }
        }
        log.LogInformation("Data repair {Key}: {Done} of {Count} solutions proposed again", LegacySolutions, done, broken.Count);
        return done;
    }
}
