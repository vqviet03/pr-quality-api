using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PrQuality.Shared.Data;
using PrQuality.Shared.Storage;

namespace PrQuality.Shared.Platform;

/// <summary>
/// Platform storage kept in PostgreSQL so stateless hosts (Cloud Run) need no disk or extra services:
/// Data Protection key ring and artifact blobs.
/// </summary>
public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> o) : ModuleDbContext(o)
{
    public override string Schema => "platform";
    public DbSet<DataProtectionKeyRow> DataProtectionKeys => Set<DataProtectionKeyRow>();
    public DbSet<ArtifactBlob> Artifacts => Set<ArtifactBlob>();
    public DbSet<SecretRow> Secrets => Set<SecretRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasDefaultSchema(Schema);
        b.Entity<DataProtectionKeyRow>(e => { e.ToTable("data_protection_keys"); e.HasKey(x => x.Id); });
        b.Entity<ArtifactBlob>(e => { e.ToTable("artifacts"); e.HasKey(x => x.Key); });
        b.Entity<SecretRow>(e => { e.ToTable("secrets"); e.HasKey(x => x.Name); });
    }
}

public sealed class DataProtectionKeyRow
{
    public int Id { get; set; }
    public string? FriendlyName { get; set; }
    public string Xml { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ArtifactBlob
{
    public string Key { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = [];
    public long Size { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Key ring shared by every instance; keys survive restarts and redeploys.</summary>
public sealed class PostgresXmlRepository(IServiceScopeFactory scopes) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        return db.DataProtectionKeys.AsNoTracking().OrderBy(k => k.Id).Select(k => k.Xml).ToList().Select(XElement.Parse).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.DataProtectionKeys.Add(new DataProtectionKeyRow { FriendlyName = friendlyName, Xml = element.ToString(SaveOptions.DisableFormatting), CreatedAt = DateTimeOffset.UtcNow });
        db.SaveChanges();
    }
}

/// <summary>Artifacts as bytea rows. Suits evidence with short TTLs; large deployments can switch to object storage.</summary>
public sealed class PostgresArtifactStore(IServiceScopeFactory scopes) : IArtifactStore
{
    public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var row = await db.Artifacts.FirstOrDefaultAsync(a => a.Key == key, ct);
        if (row is null) db.Artifacts.Add(row = new ArtifactBlob { Key = key });
        row.ContentType = contentType; row.Data = ms.ToArray(); row.Size = ms.Length; row.CreatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return key;
    }

    public async Task<(Stream Content, string ContentType)?> OpenAsync(string key, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var row = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Key == key, ct);
        return row is null ? null : (new MemoryStream(row.Data, writable: false), row.ContentType);
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Artifacts.Where(a => a.Key == key).ExecuteDeleteAsync(ct);
    }

    public async Task<long> SizeAsync(string key, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Artifacts.Where(a => a.Key == key).Select(a => a.Size).FirstOrDefaultAsync(ct);
    }
}

public static class PlatformRegistration
{
    /// <summary>
    /// Data Protection key storage: <c>DataProtection:Store=postgres</c> (shared, durable — use on Cloud Run),
    /// else <c>DataProtection:KeysPath</c> on disk, else in-memory (dev only).
    /// </summary>
    public static IServiceCollection AddPrqDataProtection(this IServiceCollection s, IConfiguration c)
    {
        var dp = s.AddDataProtection().SetApplicationName("pr-quality");
        if (string.Equals(c["DataProtection:Store"], "postgres", StringComparison.OrdinalIgnoreCase))
            s.AddSingleton<IConfigureOptions<KeyManagementOptions>>(sp => new ConfigureOptions<KeyManagementOptions>(o => o.XmlRepository = new PostgresXmlRepository(sp.GetRequiredService<IServiceScopeFactory>())));
        else if (c["DataProtection:KeysPath"] is { Length: > 0 } keys)
            dp.PersistKeysToFileSystem(new DirectoryInfo(keys));
        return s;
    }
}
