using System.Net;
using System.Net.Http.Json;
using PrQuality.Api;

namespace PrQuality.Tests;

public sealed class AccessTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Login_page_lists_servers_with_capabilities()
    {
        var servers = await f.Anonymous().GetData("/v1/auth/servers");
        var legacy = servers.EnumerateArray().First(s => s.GetProperty("id").GetGuid() == DemoSeed.LegacyServerId);
        Assert.False(legacy.GetProperty("capabilities").GetProperty("inlineComments").GetBoolean());
        var internalServer = servers.EnumerateArray().First(s => s.GetProperty("id").GetGuid() == DemoSeed.FakeServerId);
        Assert.True(internalServer.GetProperty("capabilities").GetProperty("login").GetBoolean());
    }

    [Fact]
    public async Task GitHub_login_resolves_identity_by_server_and_user_id()
    {
        var c = await f.LoginAsync("linh-nguyen");
        var me = await c.GetData("/v1/me");
        Assert.Equal("Linh Nguyễn", me.GetProperty("displayName").GetString());
        Assert.Equal("github", me.GetProperty("authKind").GetString());
        Assert.Equal("member", me.GetProperty("role").GetString());
        Assert.True(me.GetProperty("gitLinked").GetBoolean());
    }

    [Fact]
    public async Task Manager_password_login_locks_after_repeated_failures_and_needs_git_link_for_repos()
    {
        var c = f.Anonymous();
        c.DefaultRequestHeaders.Add("X-PRQ-CSRF", "1");
        Assert.Equal("invalid_credentials", await (await c.PostAsJsonAsync("/v1/auth/manager/login", new { username = "nobody", password = "x" })).ErrorCode());
        Assert.True((await c.PostAsJsonAsync("/v1/auth/manager/login", new { username = "quanly", password = "Quanly-dev-2026!" })).IsSuccessStatusCode);
        var me = await c.GetData("/v1/me");
        Assert.Equal("password", me.GetProperty("authKind").GetString());
        Assert.False(me.GetProperty("gitLinked").GetBoolean());
        Assert.True((await c.GetAsync("/v1/admin/organization")).IsSuccessStatusCode); // administers by role
        Assert.Empty((await c.GetData("/v1/pulls")).GetProperty("items").EnumerateArray()); // but sees no repository content

        var attacker = f.Anonymous();
        attacker.DefaultRequestHeaders.Add("X-PRQ-CSRF", "1");
        for (var i = 0; i < 5; i++) await attacker.PostAsJsonAsync("/v1/auth/manager/login", new { username = "quanly", password = "wrong" });
        Assert.Equal("account_locked", await (await attacker.PostAsJsonAsync("/v1/auth/manager/login", new { username = "quanly", password = "Quanly-dev-2026!" })).ErrorCode());
    }

    [Fact]
    public async Task State_changing_requests_require_csrf_header()
    {
        var c = await f.LoginAsync("minh-tran");
        c.DefaultRequestHeaders.Remove("X-PRQ-CSRF");
        var r = await c.PostAsJsonAsync("/v1/ask", new { text = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal("csrf", await r.ErrorCode());
    }

    [Fact]
    public async Task Read_only_operate_and_denied_states_and_revocation_on_next_access()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var reader = await f.LoginAsync("an-pham");
        var outsider = await f.LoginAsync("khoa-le");

        Assert.Equal("operate", (await owner.GetData($"/v1/pulls/{prId}")).GetProperty("access").GetProperty("state").GetString());
        Assert.Equal("read_only", (await reader.GetData($"/v1/pulls/{prId}")).GetProperty("access").GetProperty("state").GetString());
        Assert.Equal("action_denied", await (await reader.Post("/v1/runbox", new { prId, findingId = Guid.NewGuid() })).ErrorCode());

        // Outsider: no list entries, no search hits, deep links answer like a missing PR (no content leaks).
        Assert.Empty((await outsider.GetData("/v1/pulls")).GetProperty("items").EnumerateArray());
        Assert.Empty((await outsider.GetData("/v1/search?q=nh%C3%B3m")).GetProperty("pulls").EnumerateArray());
        var denied = await outsider.GetAsync($"/v1/pulls/{prId}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.DoesNotContain("Nhóm câu hỏi", await denied.Content.ReadAsStringAsync());
        var findingId = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items")[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/v1/findings/{findingId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync($"/v1/findings/{findingId}/agent", new { text = "?" })).StatusCode);

        // Signed artifact link issued to the reader stops working after revocation.
        var evidence = await reader.GetData($"/v1/pulls/{prId}/evidence");
        var artifactUrl = evidence.GetProperty("runs")[0].GetProperty("artifacts")[0].GetProperty("url").GetString()!;
        Assert.True((await reader.GetAsync(artifactUrl)).IsSuccessStatusCode);

        await owner.Post("/v1/dev/fake-git/grant", new { serverId = Flows.Server, repo = Flows.Repo, login = "an-pham", permission = (string?)null });
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/v1/pulls/{prId}")).StatusCode);
        Assert.Empty((await reader.GetData("/v1/pulls")).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(artifactUrl)).StatusCode);

        await owner.Post("/v1/dev/fake-git/grant", new { serverId = Flows.Server, repo = Flows.Repo, login = "an-pham", permission = "read" });
        Assert.True((await reader.GetAsync($"/v1/pulls/{prId}")).IsSuccessStatusCode);
    }
}
