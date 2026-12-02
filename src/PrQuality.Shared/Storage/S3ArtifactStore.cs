using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;

namespace PrQuality.Shared.Storage;

/// <summary>
/// Artifacts (screenshots, traces, logs) in an S3-compatible bucket, e.g. Neon Object Storage. Configuration
/// (<c>Storage:S3:*</c>, or the standard <c>AWS_*</c> variables Neon hands out): Endpoint, Region, Bucket, AccessKeyId,
/// SecretAccessKey. The bucket stays private: the app streams objects to the browser through its own signed links.
/// </summary>
public sealed class S3ArtifactStore : IArtifactStore, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;

    public S3ArtifactStore(IConfiguration config)
    {
        string Get(string key, string env) => config[$"Storage:S3:{key}"] is { Length: > 0 } v ? v
            : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e
            : throw new InvalidOperationException($"Storage:Provider=s3 needs Storage:S3:{key} (or {env}).");
        _bucket = Get("Bucket", "PRQ_STORAGE_BUCKET");
        var s3 = new AmazonS3Config
        {
            ServiceURL = Get("Endpoint", "AWS_ENDPOINT_URL_S3"),
            AuthenticationRegion = Get("Region", "AWS_REGION"),
            ForcePathStyle = true,   // required by Neon (custom endpoint)
            // Neon (like most S3-compatible stores) does not take the newer default checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        _client = new AmazonS3Client(new BasicAWSCredentials(Get("AccessKeyId", "AWS_ACCESS_KEY_ID"), Get("SecretAccessKey", "AWS_SECRET_ACCESS_KEY")), s3);
    }

    public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        // A seekable copy lets the client compute the payload hash; artifacts are at most a few MB.
        using var body = new MemoryStream();
        await content.CopyToAsync(body, ct);
        body.Position = 0;
        await _client.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = key, InputStream = body, ContentType = contentType, UseChunkEncoding = false, AutoCloseStream = false }, ct);
        return key;
    }

    public async Task<(Stream Content, string ContentType)?> OpenAsync(string key, CancellationToken ct = default)
    {
        try
        {
            using var res = await _client.GetObjectAsync(_bucket, key, ct);
            var copy = new MemoryStream();
            await res.ResponseStream.CopyToAsync(copy, ct);
            copy.Position = 0;
            return (copy, res.Headers.ContentType ?? "application/octet-stream");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default) =>
        await _client.DeleteObjectAsync(_bucket, key, ct);

    public async Task<long> SizeAsync(string key, CancellationToken ct = default)
    {
        try { return (await _client.GetObjectMetadataAsync(_bucket, key, ct)).ContentLength; }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return 0; }
    }

    public void Dispose() => _client.Dispose();
}
