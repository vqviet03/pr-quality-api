using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace PrQuality.Tests;

/// <summary>Repository admins give roles to people or groups; nobody exceeds their Git permission; no role = Git defaults.</summary>
public sealed class RepoRolesTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static string[] Actions(JsonElement me) => me.GetProperty("actions").EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public async Task Repo_admin_assigns_custom_and_builtin_roles_to_people_and_groups_capped_by_git_permission()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var dev = await f.LoginAsync("linh-nguyen");   // Git write
        var reader = await f.LoginAsync("an-pham");    // Git read
        var repo = Api.DemoSeed.RepoId;
        var url = $"/v1/repos/{repo}";

        // Defaults from Git: a writer can use AI and edit code; only admins manage roles.
        var devMe = (await dev.GetData($"{url}/access-control")).GetProperty("me");
        Assert.Equal("git", devMe.GetProperty("source").GetString());
        Assert.Contains("ai_edit", Actions(devMe));
        Assert.Equal("action_denied", await (await dev.Post($"{url}/roles", new { name = "x", actions = new[] { "read" } })).ErrorCode());

        var setup = await owner.GetData($"{url}/access-control");
        Assert.True(setup.GetProperty("canManage").GetBoolean());
        var roles = setup.GetProperty("roles").EnumerateArray().ToList();
        Assert.Equal(["viewer", "developer", "approver", "admin"], roles.Select(r => r.GetProperty("builtin").GetString()!));
        var adminRole = roles.First(r => r.GetProperty("builtin").GetString() == "admin").GetProperty("id").GetString();
        var viewer = roles.First(r => r.GetProperty("builtin").GetString() == "viewer").GetProperty("id").GetString();
        Assert.Equal("builtin_role", await (await owner.DeleteAsync($"{url}/roles/{viewer}")).ErrorCode());
        Assert.Equal("invalid_action", await (await owner.Post($"{url}/roles", new { name = "bad", actions = new[] { "rm_rf" } })).ErrorCode());

        // A custom role: may edit code by hand and discuss, but not use AI.
        var noAi = (await (await owner.Post($"{url}/roles", new { name = "Sửa tay, không AI", actions = new[] { "comment", "edit_code", "runbox" } })).Data()).GetProperty("id").GetString();
        var users = setup.GetProperty("members").EnumerateArray().ToDictionary(m => m.GetProperty("login").GetString() ?? "", m => m.GetProperty("id").GetString());
        // Only people with access to the repository on Git are listed: an organization member with none stays invisible here
        // and cannot be given a role or put in a group.
        Assert.Equal(["an-pham", "linh-nguyen", "minh-tran"], users.Keys.Order());
        Guid outsider;
        using (var scope = f.Services.CreateScope())
            outsider = scope.ServiceProvider.GetRequiredService<PrQuality.Access.AccessDbContext>().Identities.First(i => i.Login == "khoa-le").UserId;
        Assert.Equal("unknown_subject", await (await owner.Put($"{url}/assignments", new { items = new object[] { new { subjectKind = "user", subjectId = outsider, roleId = viewer } } })).ErrorCode());
        Assert.Equal("unknown_member", await (await owner.Post($"{url}/groups", new { name = "Ngoài repo", members = new[] { outsider } })).ErrorCode());
        await (await owner.Put($"{url}/assignments", new { items = new object[]
        {
            new { subjectKind = "user", subjectId = users["linh-nguyen"], roleId = noAi },
            new { subjectKind = "user", subjectId = users["an-pham"], roleId = adminRole },
        } })).Data();

        devMe = (await dev.GetData($"{url}/access-control")).GetProperty("me");
        Assert.Equal("roles", devMe.GetProperty("source").GetString());
        Assert.Equal(["read", "comment", "runbox", "edit_code"], Actions(devMe));
        var finding = (await dev.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items")[0].GetProperty("id").GetString();
        Assert.Equal("action_denied", await (await dev.Post($"/v1/findings/{finding}/agent", new { text = "Vì sao?" })).ErrorCode());
        Assert.Equal("action_denied", await (await dev.Post($"/v1/findings/{finding}/solutions", new { instruction = "khác" })).ErrorCode());

        // The admin role given to a Git reader stays within read access.
        var readerMe = (await reader.GetData($"{url}/access-control")).GetProperty("me");
        Assert.Equal(["read", "comment", "ai_chat"], Actions(readerMe));
        Assert.False(readerMe.GetProperty("actions").EnumerateArray().Any(x => x.GetString() is "publish" or "manage_roles"));

        // Through a group: the viewer role for a group with the writer in it.
        var group = (await (await owner.Post($"{url}/groups", new { name = "Frontend", members = new[] { users["linh-nguyen"] } })).Data()).GetProperty("id").GetString();
        await (await owner.Put($"{url}/assignments", new { items = new object[] { new { subjectKind = "group", subjectId = group, roleId = viewer } } })).Data();
        Assert.Equal(["read", "comment", "ai_chat"], Actions((await dev.GetData($"{url}/access-control")).GetProperty("me")));

        // No role any more: back to the Git defaults.
        await (await owner.Put($"{url}/assignments", new { items = Array.Empty<object>() })).Data();
        devMe = (await dev.GetData($"{url}/access-control")).GetProperty("me");
        Assert.Equal("git", devMe.GetProperty("source").GetString());
        Assert.Contains("ai_edit", Actions(devMe));
        Assert.Contains((await owner.GetData("/v1/admin/audit?action=repo_roles.assigned")).GetProperty("items").EnumerateArray(), _ => true);
    }
}
