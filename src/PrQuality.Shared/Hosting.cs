using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared.Data;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Platform;
using PrQuality.Shared.Storage;

namespace PrQuality.Shared;

public static class SharedRegistration
{
    /// <summary>
    /// Database group of each module, so a deployment can give each group its own database (e.g. one Neon project
    /// per group) with four connection strings instead of one per module.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ModuleGroups = new Dictionary<string, string>
    {
        ["Access"] = "Identity", ["Usage"] = "Identity", ["Costs"] = "Identity",
        ["Projects"] = "Projects", ["AI"] = "Projects", ["FakeGit"] = "Projects",
        ["Review"] = "Review", ["Fixes"] = "Review",
        ["Execution"] = "Execution", ["Jobs"] = "Execution", ["Platform"] = "Execution",
    };

    /// <summary>
    /// Registers a module DbContext. Connection lookup: "ConnectionStrings:{module}", then the module's group
    /// ("ConnectionStrings:Identity|Projects|Review|Execution"), then "ConnectionStrings:Postgres".
    /// </summary>
    public static IServiceCollection AddModuleDb<T>(this IServiceCollection s, IConfiguration config, string module) where T : ModuleDbContext
    {
        var cs = config.GetConnectionString(module)
            ?? (ModuleGroups.TryGetValue(module, out var group) && module != group ? config.GetConnectionString(group) : null)
            ?? config.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
        s.AddDbContext<T>((sp, o) => o.UseNpgsql(cs, n => n.MigrationsHistoryTable("__ef", module.ToLowerInvariant()))
            .AddInterceptors(sp.GetRequiredService<Realtime.ChangeFeedInterceptor>()));
        s.AddSingleton(new ModuleRegistration(module, typeof(T), typeof(T).Assembly));
        return s;
    }

    public static IServiceCollection AddShared(this IServiceCollection s, IConfiguration config)
    {
        s.AddSingleton<IClock, SystemClock>();
        s.AddSingleton<Realtime.ChangeFeed>();
        s.AddSingleton<Realtime.ChangeFeedInterceptor>();
        s.AddSingleton<Notifier>();
        s.AddSingleton<DbSecretStore>();
        s.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<DbSecretStore>());
        // Storage:Provider: s3 (an S3-compatible bucket such as Neon Object Storage), postgres (rows in the database), or local disk.
        switch (config["Storage:Provider"]?.ToLowerInvariant())
        {
            case "s3" or "neon": s.AddSingleton<IArtifactStore, Storage.S3ArtifactStore>(); break;
            case "postgres": s.AddSingleton<IArtifactStore, PostgresArtifactStore>(); break;
            default: s.AddSingleton<IArtifactStore, LocalArtifactStore>(); break;
        }
        s.AddSingleton<LinkSigner>();
        s.AddScoped<CurrentUserAccessor>();
        s.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserAccessor>());
        s.AddModuleDb<JobsDbContext>(config, "Jobs");
        s.AddModuleDb<PlatformDbContext>(config, "Platform");
        s.AddScoped<JobQueue>();
        s.AddScoped<Migrator>();
        return s;
    }
}
