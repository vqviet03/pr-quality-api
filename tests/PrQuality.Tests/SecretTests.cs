using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>Staff set secrets in the portal; values are encrypted, never returned, and win over configuration.</summary>
public sealed class SecretTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Portal_secret_overrides_configuration_is_never_returned_and_is_audited()
    {
        var owner = await f.LoginAsync("minh-tran");
        var store = f.Services.GetRequiredService<ISecretStore>();
        Assert.Equal("dev-only-webhook-secret", store.Get("fakegit-webhook"));   // from appsettings

        var listed = (await owner.GetData("/v1/admin/secrets")).EnumerateArray().First(s => s.GetProperty("name").GetString() == "fakegit-webhook");
        Assert.Equal("configuration", listed.GetProperty("source").GetString());
        Assert.Contains(listed.GetProperty("usedBy").EnumerateArray(), u => u.GetString()!.EndsWith(":webhook"));

        var put = await owner.PutAsJsonAsync("/v1/admin/secrets/fakegit-webhook", new { value = "rotated-in-portal-0001" });
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
        Assert.Equal("rotated-in-portal-0001", store.Get("fakegit-webhook"));
        // Every repository using that secret had its Git webhook updated with the new value.
        var synced = (await put.Data()).GetProperty("webhooks").EnumerateArray().ToList();
        Assert.NotEmpty(synced);
        Assert.All(synced, w => Assert.Equal("updated", w.GetProperty("outcome").GetString()));
        // And one repository can be re-pointed by hand.
        var one = await (await owner.Post($"/v1/projects/{Api.DemoSeed.RepoId}/webhook")).Data();
        Assert.Equal("updated", one.GetProperty("outcome").GetString());
        var body = await (await owner.GetAsync("/v1/admin/secrets")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("rotated-in-portal-0001", body);
        Assert.Contains("…0001", body);

        // The webhook secret actually used for signature checks follows the portal value.
        Assert.False((await Flows.SendWebhook(owner, "ping", new { zen = "x" })).IsSuccessStatusCode);
        Assert.True((await Flows.SendWebhook(owner, "ping", new { zen = "x" }, secret: "rotated-in-portal-0001")).IsSuccessStatusCode);

        Assert.True((await owner.DeleteAsync("/v1/admin/secrets/fakegit-webhook")).IsSuccessStatusCode);
        Assert.Equal("dev-only-webhook-secret", store.Get("fakegit-webhook"));

        var audit = await owner.GetData("/v1/admin/audit?action=secret.");
        Assert.True(audit.GetProperty("total").GetInt32() >= 2);
        Assert.DoesNotContain("rotated-in-portal", audit.GetRawText());
    }

    [Fact]
    public async Task Only_secret_managers_can_read_or_change_secrets()
    {
        var member = await f.LoginAsync("linh-nguyen");
        Assert.Equal("permission_denied", await (await member.GetAsync("/v1/admin/secrets")).ErrorCode());
        Assert.Equal("permission_denied", await (await member.PutAsJsonAsync("/v1/admin/secrets/anthropic-api-key", new { value = "x" })).ErrorCode());
        var owner = await f.LoginAsync("minh-tran");
        Assert.Equal("invalid_secret_name", await (await owner.PutAsJsonAsync("/v1/admin/secrets/Bad Name", new { value = "x" })).ErrorCode());
    }
}
