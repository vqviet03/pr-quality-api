using System.Net.Http.Json;
using PrQuality.Api;

namespace PrQuality.Tests;

/// <summary>Every state-changing call leaves an audit entry, refused ones included, without duplicating detailed entries.</summary>
public sealed class AuditTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Mutating_calls_and_refusals_are_audited_once()
    {
        var owner = await f.LoginAsync("minh-tran");
        var member = await f.LoginAsync("linh-nguyen");

        // Refused: a member tries an admin change.
        await member.PatchAsJsonAsync("/v1/admin/organization", new { defaultRole = "admin" });
        // Plain action without its own detailed entry: refresh a repository from Git.
        Assert.True((await owner.Post($"/v1/projects/{DemoSeed.RepoId}/sync")).IsSuccessStatusCode);
        // Action with a detailed entry: must not be logged a second time as a generic request.
        Assert.True((await owner.PatchAsJsonAsync("/v1/admin/organization", new { defaultRole = "member" })).IsSuccessStatusCode);

        var denied = await owner.GetData("/v1/admin/audit?action=request.denied");
        Assert.Contains(denied.GetProperty("items").EnumerateArray(), e => e.GetProperty("details").GetString()!.Contains("/v1/admin/organization"));
        var completed = await owner.GetData("/v1/admin/audit?action=request.completed");
        Assert.Contains(completed.GetProperty("items").EnumerateArray(), e => e.GetProperty("details").GetString()!.Contains("/sync"));
        Assert.DoesNotContain(completed.GetProperty("items").EnumerateArray(), e => e.GetProperty("details").GetString()!.Contains("/v1/admin/organization"));
        Assert.Equal(1, (await owner.GetData("/v1/admin/audit?action=organization.updated")).GetProperty("total").GetInt32());
    }
}
