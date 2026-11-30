using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PrQuality.Shared.Data;

/// <summary>
/// Applies versioned SQL files per module (<c>{schema}.schema_version</c>). Run explicitly
/// with <c>--migrate</c> (also as a container start argument). A PostgreSQL advisory lock makes concurrent
/// starts (several instances or revisions) apply each file exactly once.
/// </summary>
public sealed class Migrator(IServiceProvider sp, IEnumerable<ModuleRegistration> modules, ILogger<Migrator> log)
{
    private const long LockKey = 0x5052_515F_4D49_47; // "PRQ_MIG"

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        using var lockScope = sp.CreateScope();
        var lockDb = (ModuleDbContext)lockScope.ServiceProvider.GetRequiredService(modules.First().ContextType);
        await lockDb.Database.OpenConnectionAsync(ct);
        await lockDb.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_lock({LockKey})", ct);
        try { await ApplyAllAsync(ct); }
        finally { await lockDb.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_unlock({LockKey})", CancellationToken.None); }
    }

    private async Task ApplyAllAsync(CancellationToken ct)
    {
        foreach (var m in modules)
        {
            using var scope = sp.CreateScope();
            var db = (ModuleDbContext)scope.ServiceProvider.GetRequiredService(m.ContextType);
            var schema = db.Schema;
            await db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"; CREATE TABLE IF NOT EXISTS \"{schema}\".schema_version (version text primary key, applied_at timestamptz not null default now());", ct);
            var applied = await db.Database.SqlQueryRaw<string>($"SELECT version AS \"Value\" FROM \"{schema}\".schema_version").ToListAsync(ct);
            var prefix = m.Module.ToLowerInvariant() + ".";
            var files = m.Assembly.GetManifestResourceNames().Where(n => n.Contains(".Migrations." + prefix) && n.EndsWith(".sql")).OrderBy(n => n, StringComparer.Ordinal);
            foreach (var res in files)
            {
                var version = res.Split(".Migrations.")[1];
                if (applied.Contains(version)) continue;
                await using var s = m.Assembly.GetManifestResourceStream(res)!;
                var sql = await new StreamReader(s).ReadToEndAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var conn = db.Database.GetDbConnection();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx.GetDbTransaction();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await db.Database.ExecuteSqlRawAsync($"INSERT INTO \"{schema}\".schema_version(version) VALUES ({{0}})", [version], ct);
                await tx.CommitAsync(ct);
                log.LogInformation("Applied {Module} migration {Version}", m.Module, version);
            }
        }
    }

    /// <summary>Dev helper: prints the CREATE script of every module so a new migration can be committed.</summary>
    public IEnumerable<(string Module, string Sql)> GenerateScripts()
    {
        foreach (var m in modules)
        {
            using var scope = sp.CreateScope();
            var db = (ModuleDbContext)scope.ServiceProvider.GetRequiredService(m.ContextType);
            yield return (m.Module, db.Database.GenerateCreateScript());
        }
    }
}
