using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Runner;
using PrQuality.Shared;

namespace PrQuality.Execution;

/// <summary>Reads the runner VM settings from the database, cached for a few seconds (the idle check runs every 15 seconds).</summary>
public sealed class RunnerVmSettings(IServiceScopeFactory scopes, IClock clock) : IRunnerVmSettings
{
    private (int? Minutes, int? Sessions, int? Retries, DateTimeOffset At)? cached;

    public async Task<int?> IdleMinutesAsync(CancellationToken ct) => (await ReadAsync(ct)).Minutes;

    public async Task<int?> MaxSessionsAsync(CancellationToken ct) => (await ReadAsync(ct)).Sessions;

    public async Task<int?> MaxRetriesAsync(CancellationToken ct) => (await ReadAsync(ct)).Retries;

    private async Task<(int? Minutes, int? Sessions, int? Retries, DateTimeOffset At)> ReadAsync(CancellationToken ct)
    {
        if (cached is { } c && clock.UtcNow - c.At < TimeSpan.FromSeconds(10)) return c;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        var row = await db.RunnerSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "vm", ct);
        var read = (row?.IdleMinutes, row?.MaxSessions, row?.MaxRetries, clock.UtcNow);
        cached = read;
        return read;
    }

    public void Forget() => cached = null;
}
