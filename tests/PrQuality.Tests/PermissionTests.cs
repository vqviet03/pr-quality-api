using System.Net.Http.Json;
using System.Text.Json;

namespace PrQuality.Tests;

/// <summary>
/// Fine-grained permissions: managing permissions needs permissions, nobody gives what they do not have or changes their own
/// role, the owner's reserved permissions stay the owner's, and the owner's templates bind every repository's roles.
/// </summary>
public sealed class PermissionTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static Task<HttpResponseMessage> Patch(HttpClient c, string url, object body) => c.PatchAsJsonAsync(url, body);

    private async Task<HttpClient> Manager()
    {
        var c = f.Anonymous();
        c.DefaultRequestHeaders.Add("X-PRQ-CSRF", "1");
        Assert.True((await c.PostAsJsonAsync("/v1/auth/manager/login", new { username = "quanly", password = "Quanly-dev-2026!" })).IsSuccessStatusCode);
        return c;
    }

    [Fact]
    public async Task Managing_roles_is_itself_permissioned_without_escalation_and_reserved_permissions_stay_the_owners()
    {
        var owner = await f.LoginAsync("minh-tran");
        var admin = await Manager();   // the seeded manager account has the admin role

        var roles = await owner.GetData("/v1/admin/roles");
        var catalog = roles.GetProperty("catalog").EnumerateArray().ToList();
        Assert.Contains(catalog, p => p.GetProperty("key").GetString() == "system.secrets" && p.GetProperty("reserved").GetBoolean());
        Assert.True(catalog.Count > 30);
        var ownerRole = roles.GetProperty("roles").EnumerateArray().First(r => r.GetProperty("key").GetString() == "owner");
        Assert.True(ownerRole.GetProperty("locked").GetBoolean());
        Assert.Equal(catalog.Count, ownerRole.GetProperty("permissions").GetArrayLength());

        // Reserved: an admin has everything else but not these, and nobody can be given them.
        var adminPerms = (await admin.GetData("/v1/me")).GetProperty("permissions").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("roles.edit", adminPerms);
        Assert.DoesNotContain("system.secrets", adminPerms);
        Assert.Equal("permission_denied", await (await admin.GetAsync("/v1/admin/secrets")).ErrorCode());
        Assert.Equal("permission_denied", await (await admin.Post("/v1/admin/manager-accounts", new { username = "x2", password = "long-enough-pass-1", displayName = "X", role = "viewer" })).ErrorCode());
        Assert.Equal("reserved_permission", await (await owner.Put("/v1/admin/roles/operator", new { permissions = new[] { "audit.view", "system.secrets" } })).ErrorCode());
        Assert.Equal("owner_locked", await (await owner.Put("/v1/admin/roles/owner", new { permissions = Array.Empty<string>() })).ErrorCode());
        Assert.Equal("self_role", await (await admin.Put("/v1/admin/roles/admin", new { permissions = new[] { "audit.view" } })).ErrorCode());

        var members = (await owner.GetData("/v1/admin/organization")).GetProperty("members").EnumerateArray()
            .ToDictionary(m => m.GetProperty("displayName").GetString()!, m => m.GetProperty("userId").GetString()!);
        // Making or unmaking an owner is the owner's alone.
        Assert.Equal("permission_denied", await (await Patch(admin, $"/v1/admin/members/{members["Minh Trần"]}", new { role = "admin" })).ErrorCode());

        // A custom role that manages roles a little: it can only pass on what it has.
        var key = (await (await owner.Post("/v1/admin/roles", new { name = "Điều phối", permissions = new[] { "roles.view", "roles.edit", "roles.assign", "audit.view" } })).Data()).GetProperty("key").GetString()!;
        Assert.Equal("name_taken", await (await owner.Post("/v1/admin/roles", new { name = "Điều phối", permissions = Array.Empty<string>() })).ErrorCode());
        await (await Patch(owner, $"/v1/admin/members/{members["An Phạm"]}", new { role = key })).Data();
        var coordinator = await f.LoginAsync("an-pham");
        Assert.Equal("grant_exceeds_own", await (await coordinator.Put("/v1/admin/roles/viewer", new { permissions = new[] { "costs.view" } })).ErrorCode());
        await (await coordinator.Put("/v1/admin/roles/viewer", new { permissions = new[] { "audit.view" } })).Data();
        Assert.Equal("self_role", await (await coordinator.Put($"/v1/admin/roles/{key}", new { permissions = new[] { "audit.view" } })).ErrorCode());
        Assert.Equal("self_role", await (await Patch(coordinator, $"/v1/admin/members/{members["An Phạm"]}", new { role = "admin" })).ErrorCode());
        Assert.Equal("permission_denied", await (await coordinator.Post("/v1/admin/roles", new { name = "Khác", permissions = Array.Empty<string>() })).ErrorCode());
        // A member (with project permissions the coordinator lacks) cannot be moved by them; a viewer can, to a role within theirs.
        Assert.Equal("grant_exceeds_own", await (await Patch(coordinator, $"/v1/admin/members/{members["Linh Nguyễn"]}", new { role = "viewer" })).ErrorCode());
        await (await Patch(owner, $"/v1/admin/members/{members["Linh Nguyễn"]}", new { role = "viewer" })).Data();
        Assert.Equal("grant_exceeds_own", await (await Patch(coordinator, $"/v1/admin/members/{members["Linh Nguyễn"]}", new { role = "admin" })).ErrorCode());
        await (await Patch(coordinator, $"/v1/admin/members/{members["Linh Nguyễn"]}", new { role = key })).Data();

        // A role in use cannot be deleted; built-in roles never.
        Assert.Equal("role_in_use", await (await owner.DeleteAsync($"/v1/admin/roles/{key}")).ErrorCode());
        Assert.Equal("builtin_role", await (await owner.DeleteAsync("/v1/admin/roles/viewer")).ErrorCode());
        await (await Patch(owner, $"/v1/admin/members/{members["Linh Nguyễn"]}", new { role = "member" })).Data();
        await (await Patch(owner, $"/v1/admin/members/{members["An Phạm"]}", new { role = "member" })).Data();
        await (await owner.DeleteAsync($"/v1/admin/roles/{key}")).Data();
        Assert.Contains((await owner.GetData("/v1/admin/audit?action=role.created")).GetProperty("items").EnumerateArray(), _ => true);
    }

    [Fact]
    public async Task The_owners_project_role_templates_bind_every_repository()
    {
        var owner = await f.LoginAsync("minh-tran");
        var admin = await Manager();
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";

        var templates = await admin.GetData("/v1/admin/project-roles");
        Assert.False(templates.GetProperty("canEdit").GetBoolean());
        Assert.Contains(templates.GetProperty("actionGroups").EnumerateArray(), g => g.GetProperty("group").GetString() == "fixes");
        Assert.Equal("permission_denied", await (await admin.Put("/v1/admin/project-roles/developer", new { actions = new[] { "read" } })).ErrorCode());

        var setup = await owner.GetData($"{url}/access-control");
        var developer = setup.GetProperty("roles").EnumerateArray().First(r => r.GetProperty("builtin").GetString() == "developer");
        var actions = developer.GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains("check", actions);
        Assert.DoesNotContain("publish", actions);

        // The owner locks "publish" on for developers: every repository's developer role gets it and cannot drop it.
        await (await owner.Put("/v1/admin/project-roles/developer", new { actions = actions.Append("publish"), locked = new[] { "publish" } })).Data();
        string[] DevActions(JsonElement s) => s.GetProperty("roles").EnumerateArray().First(r => r.GetProperty("builtin").GetString() == "developer").GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("publish", DevActions(await owner.GetData($"{url}/access-control")));
        await (await owner.Put($"{url}/roles/{developer.GetProperty("id").GetString()}", new { actions = new[] { "read", "comment" } })).Data();
        var now = DevActions(await owner.GetData($"{url}/access-control"));
        Assert.Equal(["read", "comment", "publish"], now);

        // Custom repository roles may only hold what the template allows them.
        await (await owner.Put("/v1/admin/project-roles/custom", new { actions = new[] { "comment", "ai_chat" } })).Data();
        Assert.Equal("action_locked", await (await owner.Post($"{url}/roles", new { name = "Sửa tay", actions = new[] { "edit_code" } })).ErrorCode());
        await (await owner.Post($"{url}/roles", new { name = "Thảo luận", actions = new[] { "comment" } })).Data();
    }
}
