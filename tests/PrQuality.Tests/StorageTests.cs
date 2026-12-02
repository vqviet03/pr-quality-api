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
        var objects = new ConcurrentDictionary<string, (byte[] Data, string Type)>();
        var paths = new ConcurrentBag<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = b.Build();
        app.Run(async http =>
        {
            var path = Uri.UnescapeDataString(http.Request.Path.Value!);
            paths.Add($"{http.Request.Method} {path}");
            switch (http.Request.Method)
            {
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
}
