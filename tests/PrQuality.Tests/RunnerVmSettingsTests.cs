using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Execution;

namespace PrQuality.Tests;

public sealed class RunnerVmSettingsTests(NoWorkerFactory f) : IClassFixture<NoWorkerFactory>
{
    [Fact]
    public async Task The_idle_setting_is_stored_and_read_back()
    {
        using var scope = f.Services.CreateScope();
        var settings = new RunnerVmSettings(f.Services.GetRequiredService<IServiceScopeFactory>(), new PrQuality.Shared.SystemClock());
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        db.RunnerSettings.RemoveRange(db.RunnerSettings);
        await db.SaveChangesAsync();
        Assert.Null(await settings.IdleMinutesAsync(default));

        db.RunnerSettings.Add(new RunnerSetting { Key = "vm", IdleMinutes = 0, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        Assert.Null(await settings.IdleMinutesAsync(default));   // cached for a few seconds
        settings.Forget();
        Assert.Equal(0, await settings.IdleMinutesAsync(default));
        Assert.Null(await settings.MaxSessionsAsync(default));
        db.RunnerSettings.Single().MaxSessions = 3;
        await db.SaveChangesAsync();
        settings.Forget();
        Assert.Equal(3, await settings.MaxSessionsAsync(default));
    }

    [Fact]
    public async Task Without_a_runner_VM_the_setting_says_so_and_cannot_be_changed()
    {
        var admin = await f.LoginAsync("minh-tran");
        var get = await admin.GetData("/v1/admin/runner-vm");
        Assert.False(get.GetProperty("enabled").GetBoolean());
        var put = await admin.PutAsJsonAsync("/v1/admin/runner-vm", new { idleMinutes = 0 });
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
    }
}
