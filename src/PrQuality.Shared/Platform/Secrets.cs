using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PrQuality.Shared.Platform;

public sealed class SecretRow
{
    public string Name { get; set; } = "";
    public string ValueProtected { get; set; } = "";
    public string Hint { get; set; } = "";
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record SecretInfo(string Name, string Source, string? Hint, Guid? UpdatedBy, DateTimeOffset? UpdatedAt);

/// <summary>
/// Secrets staff manage in the portal (AI API keys, OAuth client secrets, webhook secrets): encrypted with the Data
/// Protection key ring and stored in the database. A value set in the portal wins over configuration
/// (<c>Secrets:{name}</c>, e.g. environment variables), which stays as the fallback. Values are never returned by the API.
/// </summary>
public sealed partial class DbSecretStore(IServiceScopeFactory scopes, IDataProtectionProvider dp, IConfiguration config) : ISecretStore
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private readonly IDataProtector _protector = dp.CreateProtector("prq.secrets.v1");
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _cache;
    private DateTimeOffset _loadedAt;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    public static partial Regex ValidName();

    public string? Get(string? secretRef)
    {
        if (string.IsNullOrWhiteSpace(secretRef)) return null;
        return Load().TryGetValue(secretRef, out var v) ? v : config[$"Secrets:{secretRef}"];
    }

    public async Task SetAsync(string name, string value, Guid? by, CancellationToken ct)
    {
        if (!ValidName().IsMatch(name)) throw AppException.BadRequest("invalid_secret_name", "Tên khóa chỉ gồm chữ thường, số và dấu gạch ngang (tối đa 64 ký tự).");
        if (string.IsNullOrEmpty(value) || value.Length > 8000) throw AppException.BadRequest("invalid_secret_value", "Giá trị khóa trống hoặc quá dài.");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var row = await db.Secrets.FirstOrDefaultAsync(s => s.Name == name, ct);
        if (row is null) db.Secrets.Add(row = new SecretRow { Name = name });
        row.ValueProtected = _protector.Protect(value);
        row.Hint = value.Length >= 12 ? "…" + value[^4..] : "";
        row.UpdatedBy = by; row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        Invalidate();
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var n = await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Secrets.Where(s => s.Name == name).ExecuteDeleteAsync(ct);
        Invalidate();
        return n > 0;
    }

    /// <summary>Where each name's value comes from (portal, configuration or nowhere) without revealing it.</summary>
    public async Task<SecretInfo> DescribeAsync(string name, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Secrets.AsNoTracking().FirstOrDefaultAsync(s => s.Name == name, ct);
        if (row is not null) return new SecretInfo(name, "portal", row.Hint, row.UpdatedBy, row.UpdatedAt);
        return new SecretInfo(name, string.IsNullOrEmpty(config[$"Secrets:{name}"]) ? "missing" : "configuration", null, null, null);
    }

    public async Task<List<string>> StoredNamesAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Secrets.AsNoTracking().Select(s => s.Name).ToListAsync(ct);
    }

    private void Invalidate() { lock (_gate) _cache = null; }

    private Dictionary<string, string> Load()
    {
        lock (_gate)
        {
            if (_cache is not null && DateTimeOffset.UtcNow - _loadedAt < Ttl) return _cache;
        }
        Dictionary<string, string> fresh = new();
        try
        {
            using var scope = scopes.CreateScope();
            foreach (var row in scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Secrets.AsNoTracking().ToList())
            {
                try { fresh[row.Name] = _protector.Unprotect(row.ValueProtected); }
                catch (System.Security.Cryptography.CryptographicException) { /* key ring lost: fall back to configuration */ }
            }
        }
        catch (Exception) when (_cache is not null) { return _cache; } // database briefly unavailable: keep last known values
        catch (Exception) { return fresh; } // e.g. before migrations ran: configuration only
        lock (_gate) { _cache = fresh; _loadedAt = DateTimeOffset.UtcNow; }
        return fresh;
    }
}
