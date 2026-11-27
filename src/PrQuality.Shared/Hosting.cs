using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared.Data;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Storage;

namespace PrQuality.Shared;

public sealed class ConfigSecretStore(IConfiguration config) : ISecretStore
{
    public string? Get(string? secretRef) => string.IsNullOrWhiteSpace(secretRef) ? null : config[$"Secrets:{secretRef}"];
}

public static class SharedRegistration
{
    /// <summary>Registers a module DbContext. Connection "ConnectionStrings:{module}" falls back to "ConnectionStrings:Postgres".</summary>
    public static IServiceCollection AddModuleDb<T>(this IServiceCollection s, IConfiguration config, string module) where T : ModuleDbContext
    {
        var cs = config.GetConnectionString(module) ?? config.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
        s.AddDbContext<T>(o => o.UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef", module.ToLowerInvariant())));
        s.AddSingleton(new ModuleRegistration(module, typeof(T), typeof(T).Assembly));
        return s;
    }

    public static IServiceCollection AddShared(this IServiceCollection s, IConfiguration config)
    {
        s.AddSingleton<IClock, SystemClock>();
        s.AddSingleton<Notifier>();
        s.AddSingleton<ISecretStore, ConfigSecretStore>();
        s.AddSingleton<IArtifactStore, LocalArtifactStore>();
        s.AddSingleton<LinkSigner>();
        s.AddScoped<CurrentUserAccessor>();
        s.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserAccessor>());
        s.AddModuleDb<JobsDbContext>(config, "Jobs");
        s.AddScoped<JobQueue>();
        s.AddScoped<Migrator>();
        return s;
    }
}
