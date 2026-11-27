using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace PrQuality.Shared.Storage;

/// <summary>Object storage boundary. Local disk for dev; a GCS/S3 adapter implements the same contract.</summary>
public interface IArtifactStore
{
    Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct = default);
    Task<(Stream Content, string ContentType)?> OpenAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
    Task<long> SizeAsync(string key, CancellationToken ct = default);
}

public sealed class LocalArtifactStore(IConfiguration config) : IArtifactStore
{
    private string Root => Path.GetFullPath(config["Storage:LocalRoot"] ?? Path.Combine(Path.GetTempPath(), "prq-artifacts"));

    private string PathFor(string key)
    {
        var full = Path.GetFullPath(Path.Combine(Root, key));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidOperationException("Invalid key");
        return full;
    }

    public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        var p = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        await using (var f = File.Create(p)) await content.CopyToAsync(f, ct);
        await File.WriteAllTextAsync(p + ".type", contentType, ct);
        return key;
    }

    public async Task<(Stream, string)?> OpenAsync(string key, CancellationToken ct = default)
    {
        var p = PathFor(key);
        if (!File.Exists(p)) return null;
        var type = File.Exists(p + ".type") ? await File.ReadAllTextAsync(p + ".type", ct) : "application/octet-stream";
        return (File.OpenRead(p), type);
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var p = PathFor(key);
        if (File.Exists(p)) File.Delete(p);
        if (File.Exists(p + ".type")) File.Delete(p + ".type");
        return Task.CompletedTask;
    }

    public Task<long> SizeAsync(string key, CancellationToken ct = default)
    {
        var p = PathFor(key);
        return Task.FromResult(File.Exists(p) ? new FileInfo(p).Length : 0L);
    }
}

/// <summary>Short-lived signed links bound to artifact and user. Permission is re-checked on every download as well.</summary>
public sealed class LinkSigner(IConfiguration config, IClock clock)
{
    private byte[] Key => Encoding.UTF8.GetBytes(config["Security:LinkSigningKey"] ?? throw new InvalidOperationException("Security:LinkSigningKey missing"));

    public (string Sig, long Exp) Sign(string resource, Guid userId, TimeSpan ttl)
    {
        var exp = clock.UtcNow.Add(ttl).ToUnixTimeSeconds();
        return (Compute(resource, userId, exp), exp);
    }

    public bool Verify(string resource, Guid userId, long exp, string sig) =>
        exp >= clock.UtcNow.ToUnixTimeSeconds() &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Compute(resource, userId, exp)), Encoding.ASCII.GetBytes(sig));

    private string Compute(string resource, Guid userId, long exp) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes($"{resource}|{userId}|{exp}")));
}
