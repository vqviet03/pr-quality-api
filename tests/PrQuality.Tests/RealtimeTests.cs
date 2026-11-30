using System.Net;
using System.Net.Http.Json;
using PrQuality.Api;

namespace PrQuality.Tests;

/// <summary>Open pages learn about changes from one stream instead of polling.</summary>
public sealed class RealtimeTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Stream_pushes_change_notices_and_requires_a_member()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Anonymous().GetAsync("/v1/stream")).StatusCode);

        var owner = await f.LoginAsync("minh-tran");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var res = await owner.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/v1/stream"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token));
        Assert.Equal("retry: 3000", await reader.ReadLineAsync(cts.Token));

        // A change made by someone else arrives as a notice with the record's id.
        var admin = await f.LoginAsync("minh-tran");
        Assert.True((await admin.PatchAsJsonAsync("/v1/admin/organization", new { defaultRole = "viewer" })).IsSuccessStatusCode);
        string? line;
        while ((line = await reader.ReadLineAsync(cts.Token)) is not null && !(line.StartsWith("data: {\"changes\"") && line.Contains("\"Organization\""))) { }
        Assert.NotNull(line);
        Assert.Contains("\"Organization\"", line);
        Assert.Contains(DemoSeed.OrgId.ToString(), line);
        await admin.PatchAsJsonAsync("/v1/admin/organization", new { defaultRole = "member" });
    }
}
