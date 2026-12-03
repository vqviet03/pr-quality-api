using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Runner;
using PrQuality.Shared;

namespace PrQuality.Execution;

/// <summary>Reads the runner VM settings from the database, cached for a few seconds (the idle check runs every 15 seconds).</summary>
public sealed class RunnerVmSettings(IServiceScopeFactory scopes, IClock clock) : IRunnerVmSettings
{
    private (int? Minutes, DateTimeOffset At)? cached;

    public async Task<int?> IdleMinutesAsync(CancellationToken ct)
    {
        if (cached is { } c && clock.UtcNow - c.At < TimeSpan.FromSeconds(10)) return c.Minutes;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var minutes = (await db.RunnerSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "vm", ct))?.IdleMinutes;
        cached = (minutes, clock.UtcNow);
        return minutes;
    }

    public void Forget() => cached = null;
}
