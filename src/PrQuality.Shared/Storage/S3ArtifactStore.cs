using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;

namespace PrQuality.Shared.Storage;

/// <summary>
/// Artifacts (screenshots, traces, logs) in one or more S3-compatible buckets, e.g. Neon Object Storage.
/// <para>One bucket: <c>Storage:S3:{Endpoint,Region,Bucket,AccessKeyId,SecretAccessKey}</c> (or the standard <c>AWS_*</c>
/// variables Neon hands out). Several buckets (each Neon project has its own Object Storage allowance):
/// <c>Storage:S3:Targets:{i}:{Name,Endpoint,Region,Bucket,AccessKeyId,SecretAccessKey,ReadOnly}</c>.</para>
/// <para>New objects are spread over the writable buckets by key; when a bucket refuses a write (full, quota) the next one
/// takes it. A bucket marked <c>ReadOnly</c> keeps serving what it holds but takes no new objects. The returned storage key
/// is <c>@{Name}/{key}</c> so reads and deletes go to the bucket that holds the object; a key without the prefix belongs to
/// the first bucket (the single-bucket layout). Buckets stay private: the app streams objects through its own signed links.</para>
/// </summary>
public sealed class S3ArtifactStore : IArtifactStore, IDisposable
{
    private sealed record Target(string Name, string Bucket, bool ReadOnly, AmazonS3Client Client);

    private readonly List<Target> _targets = [];

    public S3ArtifactStore(IConfiguration config)
    {
        var listed = config.GetSection("Storage:S3:Targets").GetChildren().ToList();
        if (listed.Count == 0)
        {
            string Get(string key, string env) => config[$"Storage:S3:{key}"] is { Length: > 0 } v ? v
                : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e
                : throw new InvalidOperationException($"Storage:Provider=s3 needs Storage:S3:{key} (or {env}).");
            _targets.Add(Create(config["Storage:S3:Name"] ?? "", Get("Bucket", "PRQ_STORAGE_BUCKET"), Get("Endpoint", "AWS_ENDPOINT_URL_S3"),
                Get("Region", "AWS_REGION"), Get("AccessKeyId", "AWS_ACCESS_KEY_ID"), Get("SecretAccessKey", "AWS_SECRET_ACCESS_KEY"), false));
        }
        foreach (var t in listed)
        {
            string Need(string key) => t[key] is { Length: > 0 } v ? v
                : throw new InvalidOperationException($"Storage:S3:Targets:{t.Key} needs {key}.");
            var name = t["Name"] is { Length: > 0 } n ? n : t.Key;
            if (name.Contains('/') || _targets.Any(x => x.Name == name)) throw new InvalidOperationException($"Storage:S3:Targets: invalid or duplicate name '{name}'.");
            _targets.Add(Create(name, Need("Bucket"), Need("Endpoint"), Need("Region"), Need("AccessKeyId"), Need("SecretAccessKey"),
                bool.TryParse(t["ReadOnly"], out var ro) && ro));
        }
        if (_targets.All(t => t.ReadOnly)) throw new InvalidOperationException("Storage:S3: every bucket is ReadOnly; new artifacts have nowhere to go.");
    }

    private static Target Create(string name, string bucket, string endpoint, string region, string keyId, string secret, bool readOnly) =>
        new(name, bucket, readOnly, new AmazonS3Client(new BasicAWSCredentials(keyId, secret), new AmazonS3Config
        {
            ServiceURL = endpoint,
            AuthenticationRegion = region,
            ForcePathStyle = true,   // required by Neon (custom endpoint)
            // Neon (like most S3-compatible stores) does not take the newer default checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        }));

    /// <summary>Which bucket holds a stored key, and the object key inside it.</summary>
    private (Target Target, string Key) Locate(string storageKey)
    {
        if (storageKey.StartsWith('@') && storageKey.IndexOf('/') is var slash and > 1
            && _targets.FirstOrDefault(t => t.Name == storageKey[1..slash]) is { } t)
            return (t, storageKey[(slash + 1)..]);
        if (storageKey.StartsWith('@')) throw new InvalidOperationException($"No storage bucket configured for '{storageKey.Split('/')[0]}'.");
        return (_targets[0], storageKey);
    }

    private string StorageKey(Target t, string key) => t.Name.Length == 0 ? key : $"@{t.Name}/{key}";

    public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        // A seekable copy lets the client compute the payload hash (and retry on another bucket); artifacts are a few MB.
        using var body = new MemoryStream();
        await content.CopyToAsync(body, ct);
        var writable = _targets.Where(t => !t.ReadOnly).ToList();
        var start = (int)(StableHash(key) % (uint)writable.Count);
        AmazonS3Exception? last = null;
        for (var i = 0; i < writable.Count; i++)
        {
            var t = writable[(start + i) % writable.Count];
            body.Position = 0;
            try
            {
                await t.Client.PutObjectAsync(new PutObjectRequest { BucketName = t.Bucket, Key = key, InputStream = body, ContentType = contentType, UseChunkEncoding = false, AutoCloseStream = false }, ct);
                return StorageKey(t, key);
            }
            catch (AmazonS3Exception ex) { last = ex; }   // full or unavailable: the next bucket takes it
        }
        throw last!;
    }

    public async Task<(Stream Content, string ContentType)?> OpenAsync(string key, CancellationToken ct = default)
    {
        var (t, k) = Locate(key);
        try
        {
            using var res = await t.Client.GetObjectAsync(t.Bucket, k, ct);
            var copy = new MemoryStream();
            await res.ResponseStream.CopyToAsync(copy, ct);
            copy.Position = 0;
            return (copy, res.Headers.ContentType ?? "application/octet-stream");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var (t, k) = Locate(key);
        await t.Client.DeleteObjectAsync(t.Bucket, k, ct);
    }

    public async Task<long> SizeAsync(string key, CancellationToken ct = default)
    {
        var (t, k) = Locate(key);
        try { return (await t.Client.GetObjectMetadataAsync(t.Bucket, k, ct)).ContentLength; }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return 0; }
    }

    /// <summary>FNV-1a: the same key lands on the same bucket across processes (string.GetHashCode is randomized).</summary>
    private static uint StableHash(string s)
    {
        var h = 2166136261u;
        foreach (var c in s) { h ^= c; h *= 16777619u; }
        return h;
    }

    public void Dispose() { foreach (var t in _targets) t.Client.Dispose(); }
}
