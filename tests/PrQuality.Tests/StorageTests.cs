using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using PrQuality.Shared.Storage;

namespace PrQuality.Tests;

/// <summary>Artifacts in an S3-compatible bucket (Neon Object Storage), against a local stand-in for the S3 API.</summary>
public sealed class StorageTests
{
    [Fact]
    public async Task Artifacts_round_trip_through_an_s3_compatible_bucket_with_path_style_addressing()
    {
        var (app, objects, paths) = await FakeS3Async();
        await using var _ = app;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:S3:Endpoint"] = app.Urls.First(), ["Storage:S3:Region"] = "us-east-2", ["Storage:S3:Bucket"] = "prq-artifacts",
            ["Storage:S3:AccessKeyId"] = "nak_test", ["Storage:S3:SecretAccessKey"] = "nsk_test",
        }).Build();
        using var store = new S3ArtifactStore(config);
        var png = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        await store.PutAsync("runs/r1/shot.png", new MemoryStream(png), "image/png");

        Assert.Contains("PUT /prq-artifacts/runs/r1/shot.png", paths);   // path-style: bucket in the path, as Neon requires
        var opened = await store.OpenAsync("runs/r1/shot.png");
        Assert.NotNull(opened);
        Assert.Equal("image/png", opened.Value.ContentType);
        using (var read = new MemoryStream()) { await opened.Value.Content.CopyToAsync(read); Assert.Equal(png, read.ToArray()); }
        Assert.Equal(png.Length, await store.SizeAsync("runs/r1/shot.png"));
        await store.DeleteAsync("runs/r1/shot.png");
        Assert.Null(await store.OpenAsync("runs/r1/shot.png"));
        Assert.Equal(0, await store.SizeAsync("runs/r1/shot.png"));
    }

    [Fact]
    public async Task Artifacts_spread_over_several_buckets_and_skip_a_full_or_read_only_one()
    {
        var (a, aObjects, _) = await FakeS3Async();
        var (b, bObjects, _) = await FakeS3Async(full: true);   // refuses writes, as a bucket over its quota does
        var (c, cObjects, _) = await FakeS3Async();
        await using var _a = a; await using var _b = b; await using var _c = c;
        cObjects["/old/legacy/shot.png"] = ([1, 2, 3], "image/png");
        var settings = new Dictionary<string, string?>();
        void Target(int i, string name, WebApplication app, bool readOnly = false)
        {
            settings[$"Storage:S3:Targets:{i}:Name"] = name; settings[$"Storage:S3:Targets:{i}:Endpoint"] = app.Urls.First();
            settings[$"Storage:S3:Targets:{i}:Region"] = "us-east-2"; settings[$"Storage:S3:Targets:{i}:Bucket"] = name;
            settings[$"Storage:S3:Targets:{i}:AccessKeyId"] = "nak_test"; settings[$"Storage:S3:Targets:{i}:SecretAccessKey"] = "nsk_test";
            if (readOnly) settings[$"Storage:S3:Targets:{i}:ReadOnly"] = "true";
        }
        Target(0, "old", c, readOnly: true); Target(1, "s1", a); Target(2, "s2", b);
        using var store = new S3ArtifactStore(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        var keys = new List<string>();
        for (var i = 0; i < 12; i++) keys.Add(await store.PutAsync($"org/repo/run/{i}.png", new MemoryStream([(byte)i]), "image/png"));

        Assert.All(keys, k => Assert.StartsWith("@s1/", k));   // the full bucket passed every write on, the read-only one took none
        Assert.Equal(12, aObjects.Count);
        Assert.Empty(bObjects);
        Assert.Single(cObjects);
        var opened = await store.OpenAsync(keys[5]);
        using (var read = new MemoryStream()) { await opened!.Value.Content.CopyToAsync(read); Assert.Equal(new byte[] { 5 }, read.ToArray()); }
        Assert.Equal(1, await store.SizeAsync(keys[5]));
        Assert.Equal(3, await store.SizeAsync("legacy/shot.png"));   // no prefix: the first bucket (the single-bucket layout)
        Assert.Equal(3, await store.SizeAsync("@old/legacy/shot.png"));
        await store.DeleteAsync(keys[5]);
        Assert.Null(await store.OpenAsync(keys[5]));
    }

    [Fact]
    public async Task Healthy_buckets_share_new_artifacts()
    {
        var (a, aObjects, _) = await FakeS3Async();
        var (b, bObjects, _) = await FakeS3Async();
        await using var _a = a; await using var _b = b;
        var settings = new Dictionary<string, string?>();
        foreach (var (i, app) in new[] { (0, a), (1, b) })
        {
            settings[$"Storage:S3:Targets:{i}:Endpoint"] = app.Urls.First(); settings[$"Storage:S3:Targets:{i}:Region"] = "us-east-2";
            settings[$"Storage:S3:Targets:{i}:Bucket"] = "prq-artifacts"; settings[$"Storage:S3:Targets:{i}:AccessKeyId"] = "k"; settings[$"Storage:S3:Targets:{i}:SecretAccessKey"] = "s";
        }
        using var store = new S3ArtifactStore(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var keys = new List<string>();
        for (var i = 0; i < 40; i++) keys.Add(await store.PutAsync($"org/repo/run/{Guid.NewGuid()}.png", new MemoryStream([1]), "image/png"));
        Assert.InRange(aObjects.Count, 8, 32);
        Assert.Equal(40, aObjects.Count + bObjects.Count);
        Assert.Equal(aObjects.Count, keys.Count(k => k.StartsWith("@0/")));   // unnamed targets are named by position
    }

    /// <summary>A local stand-in for the S3 API (path-style). <paramref name="full"/> refuses every write.</summary>
    private static async Task<(WebApplication App, ConcurrentDictionary<string, (byte[] Data, string Type)> Objects, ConcurrentBag<string> Paths)> FakeS3Async(bool full = false)
    {
        var objects = new ConcurrentDictionary<string, (byte[] Data, string Type)>();
        var paths = new ConcurrentBag<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        app.Run(async http =>
        {
            var path = Uri.UnescapeDataString(http.Request.Path.Value!);
            paths.Add($"{http.Request.Method} {path}");
            switch (http.Request.Method)
            {
                case "PUT" when full:
                    http.Response.StatusCode = 403; http.Response.ContentType = "application/xml";
                    await http.Response.WriteAsync("<?xml version=\"1.0\"?><Error><Code>QuotaExceeded</Code><Message>storage limit reached</Message></Error>");
                    return;
                case "PUT":
                    using (var ms = new MemoryStream()) { await http.Request.Body.CopyToAsync(ms); objects[path] = (ms.ToArray(), http.Request.ContentType ?? ""); }
                    http.Response.Headers.ETag = $"\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(objects[path].Data))}\"";
                    return;
                case "GET" or "HEAD" when objects.TryGetValue(path, out var o):
                    http.Response.ContentType = o.Type; http.Response.ContentLength = o.Data.Length; http.Response.Headers.ETag = $"\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(o.Data))}\"";
                    if (http.Request.Method == "GET") await http.Response.Body.WriteAsync(o.Data);
                    return;
                case "DELETE":
                    objects.TryRemove(path, out _); http.Response.StatusCode = 204; return;
                default:
                    http.Response.StatusCode = 404; http.Response.ContentType = "application/xml";
                    if (http.Request.Method == "GET") await http.Response.WriteAsync("<?xml version=\"1.0\"?><Error><Code>NoSuchKey</Code><Message>missing</Message></Error>");
                    return;
            }
        });
        await app.StartAsync();
        return (app, objects, paths);
    }
}
