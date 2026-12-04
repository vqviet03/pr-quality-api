using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;

namespace PrQuality.Tests;

/// <summary>
/// Managers shape agents (name, avatar, persona, model, groups) and their skills; each part has its own permission, skills keep
/// every version, and the persona and skills reach the agent's prompt while its contract stays in code.
/// </summary>
public sealed class AgentTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    public static object Body(JsonElement a, string? name = null, string? avatar = null, string? persona = null, Guid? providerId = null, string? model = null, bool? enabled = null, Guid? groupId = null) => new
    {
        name = name ?? a.GetProperty("name").GetString(),
        avatar = avatar ?? a.GetProperty("avatar").GetString(),
        description = a.GetProperty("description").GetString(),
        persona = persona ?? (a.GetProperty("persona").ValueKind == JsonValueKind.String ? a.GetProperty("persona").GetString() : null),
        providerId = providerId ?? (a.GetProperty("providerId").ValueKind == JsonValueKind.String ? a.GetProperty("providerId").GetGuid() : (Guid?)null),
        model = model ?? (a.GetProperty("model").ValueKind == JsonValueKind.String ? a.GetProperty("model").GetString() : null),
        enabled = enabled ?? a.GetProperty("enabled").GetBoolean(),
        groupId = groupId ?? (a.GetProperty("groupId").ValueKind == JsonValueKind.String ? a.GetProperty("groupId").GetGuid() : (Guid?)null),
    };

    private static JsonElement Agent(JsonElement d, string role) => d.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("role").GetString() == role);

    [Fact]
    public async Task Each_part_of_an_agent_has_its_own_permission_and_skills_keep_every_version()
    {
        var owner = await f.LoginAsync("minh-tran");
        var d = await owner.GetData("/v1/admin/agents");
        Assert.Equal(12, d.GetProperty("agents").GetArrayLength());
        var reviewer = Agent(d, "reviewer");
        Assert.Equal("Người review", reviewer.GetProperty("name").GetString());
        Assert.Contains(reviewer.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "Tiêu chí review");
        // What stays in code is shown, not editable: data, tools and the answer format.
        Assert.Contains("read_source", reviewer.GetProperty("locked").GetProperty("tools").GetRawText());
        Assert.Equal("ReviewAnswer", reviewer.GetProperty("locked").GetProperty("outputContract")[0].GetProperty("name").GetString());
        Assert.True(d.GetProperty("groups").GetArrayLength() >= 5);

        // A role that may only change persona.
        var key = (await (await owner.Post("/v1/admin/roles", new { name = "Biên tập AI", permissions = new[] { "agents.view", "agents.persona.edit", "skills.view" } })).Data()).GetProperty("key").GetString()!;
        var members = (await owner.GetData("/v1/admin/organization")).GetProperty("members").EnumerateArray()
            .ToDictionary(m => m.GetProperty("displayName").GetString()!, m => m.GetProperty("userId").GetString()!);
        await (await owner.PatchAsJsonAsync($"/v1/admin/members/{members["An Phạm"]}", new { role = key })).Data();
        var editor = await f.LoginAsync("an-pham");
        var mine = Agent(await editor.GetData("/v1/admin/agents"), "explainer");
        await (await editor.Put("/v1/admin/agents/explainer", Body(mine, persona: "Thân thiện, ngắn gọn, luôn xưng \"mình\"."))).Data();
        Assert.Equal("permission_denied", await (await editor.Put("/v1/admin/agents/explainer", Body(mine, name: "Khác"))).ErrorCode());
        Assert.Equal("permission_denied", await (await editor.Put("/v1/admin/agents/explainer", Body(mine, enabled: false))).ErrorCode());
        Assert.Equal("permission_denied", await (await editor.Post("/v1/admin/skills", new { name = "X", kind = "criteria", content = "x" })).ErrorCode());

        // Profile and avatar: presets or a small uploaded image only.
        Assert.Equal("invalid_avatar", await (await owner.Put("/v1/admin/agents/reviewer", Body(reviewer, avatar: "https://example.com/a.png"))).ErrorCode());
        await (await owner.Put("/v1/admin/agents/reviewer", Body(reviewer, name: "Chị Review", avatar: "data:image/png;base64,iVBORw0KGgo="))).Data();
        // A provider that may not receive the agent's data cannot be chosen.
        var providers = d.GetProperty("providers").EnumerateArray().ToList();
        var fixture = providers.First(p => p.GetProperty("kind").GetString() == "fixture").GetProperty("id").GetGuid();
        Assert.Equal("model_kind_mismatch", await (await owner.Put("/v1/admin/agents/reviewer", Body(reviewer, providerId: providers.First(p => p.GetProperty("kind").GetString() == "anthropic").GetProperty("id").GetGuid(), model: "gemini-3.8-flash"))).ErrorCode());
        Assert.Equal("provider_not_allowed", await (await owner.Put("/v1/admin/agents/visual_inspector", Body(Agent(d, "visual_inspector"), providerId: providers.First(p => p.GetProperty("kind").GetString() == "anthropic").GetProperty("id").GetGuid(), model: "claude-haiku-5-5"))).ErrorCode());
        await (await owner.Post("/v1/admin/agents/preset", new { providerId = fixture, preset = "balanced" })).Data();
        Assert.Equal("claude-sonnet-5-5", Agent(await owner.GetData("/v1/admin/agents"), "reviewer").GetProperty("model").GetString());

        // Skills: every edit is a version, restoring makes a new one, the app's own skills are only detached.
        var created = await (await owner.Post("/v1/admin/skills", new { name = "Quy ước API", kind = "criteria", content = "Mọi endpoint trả về { data }.", roles = new[] { "reviewer" } })).Data();
        var id = created.GetProperty("id").GetString();
        Assert.Equal(2, (await (await owner.Put($"/v1/admin/skills/{id}", new { name = "Quy ước API", kind = "criteria", content = "Mọi endpoint trả về { data } và lỗi có code.", note = "thêm lỗi" })).Data()).GetProperty("version").GetInt32());
        Assert.Equal(3, (await (await owner.Post($"/v1/admin/skills/{id}/restore", new { version = 1 })).Data()).GetProperty("version").GetInt32());
        var versions = await owner.GetData($"/v1/admin/skills/{id}/versions");
        Assert.Equal(3, versions.GetProperty("versions").GetArrayLength());
        Assert.Equal("Mọi endpoint trả về { data }.", versions.GetProperty("versions")[0].GetProperty("content").GetString());
        var builtin = (await owner.GetData("/v1/admin/skills")).GetProperty("skills").EnumerateArray().First(s => s.GetProperty("builtin").ValueKind == JsonValueKind.String).GetProperty("id").GetString();
        Assert.Equal("builtin_skill", await (await owner.DeleteAsync($"/v1/admin/skills/{builtin}")).ErrorCode());

        // Persona and skills follow the agent's core instructions in its prompt.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        var orgId = PrQuality.Api.DemoSeed.OrgId;
        var (text, _, skills) = await AgentProfiles.ComposeAsync(db, orgId, null, "explainer", default);
        Assert.Contains("luôn xưng \"mình\"", text);
        Assert.Contains("Cách giải thích", text);
        var (reviewText, _, reviewSkills) = await AgentProfiles.ComposeAsync(db, orgId, null, "reviewer", default);
        Assert.Contains("Mọi endpoint trả về { data }.", reviewText);
        Assert.Contains("Chị Review", reviewText);
        Assert.Equal(2, reviewSkills.Count);

        // Switched off, the agent does not run.
        await (await owner.Put("/v1/admin/agents/explainer", Body(Agent(await owner.GetData("/v1/admin/agents"), "explainer"), enabled: false))).Data();
        var runner = scope.ServiceProvider.GetRequiredService<AgentRunner>();
        var ex = await Assert.ThrowsAsync<PrQuality.Shared.AppException>(() => runner.RunAsync(orgId, null, AgentRole.Explainer, "s", "u", null, [], default));
        Assert.Equal("agent_disabled", ex.Code);
    }
}

/// <summary>Projects add skills to their agents; repository admins manage them by default and cannot switch off mandatory skills.</summary>
public sealed class ProjectSkillTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Repository_admins_add_project_skills_and_switch_off_optional_organization_skills()
    {
        var repo = PrQuality.Api.DemoSeed.RepoId;
        var admin = await f.LoginAsync("minh-tran");     // Git admin
        var writer = await f.LoginAsync("linh-nguyen");  // Git write
        var d = await admin.GetData($"/v1/repos/{repo}/skills");
        Assert.True(d.GetProperty("canManage").GetBoolean());
        Assert.False((await writer.GetData($"/v1/repos/{repo}/skills")).GetProperty("canManage").GetBoolean());
        Assert.Contains("ai_skills", (await admin.GetData($"/v1/repos/{repo}/access-control")).GetProperty("me").GetProperty("actions").GetRawText());

        Assert.Equal("action_denied", await (await writer.Post($"/v1/repos/{repo}/skills", new { name = "X", kind = "knowledge", content = "x", roles = new[] { "reviewer" } })).ErrorCode());
        var sid = (await (await admin.Post($"/v1/repos/{repo}/skills", new { name = "Quy ước repo", kind = "knowledge", content = "Repo này dùng pnpm và Vitest.", roles = new[] { "reviewer" } })).Data()).GetProperty("id").GetString();
        await (await admin.Put($"/v1/repos/{repo}/skills/{sid}", new { name = "Quy ước repo", kind = "knowledge", content = "Repo này dùng pnpm, Vitest và Playwright.", roles = new[] { "reviewer", "fix_proposer" } })).Data();

        // The organization's review criteria: optional, so the project may switch it off; once mandatory, it may not.
        var reviewer = d.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("role").GetString() == "reviewer");
        var criteria = reviewer.GetProperty("orgSkills")[0].GetProperty("id").GetString();
        await (await admin.Put($"/v1/repos/{repo}/skills/off", new { role = "reviewer", skillId = criteria, off = true })).Data();

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        var org = PrQuality.Api.DemoSeed.OrgId;
        var (inRepo, _, _) = await AgentProfiles.ComposeAsync(db, org, repo, "reviewer", default);
        Assert.Contains("Playwright", inRepo);
        Assert.Contains("(this project)", inRepo);
        Assert.DoesNotContain("Tiêu chí review", inRepo);
        var (elsewhere, _, _) = await AgentProfiles.ComposeAsync(db, org, null, "reviewer", default);
        Assert.DoesNotContain("Playwright", elsewhere);
        Assert.Contains("Tiêu chí review", elsewhere);

        await (await admin.Put($"/v1/admin/skills/{criteria}/mandatory", new { mandatory = true })).Data();
        var (again, _, _) = await AgentProfiles.ComposeAsync(db, org, repo, "reviewer", default);
        Assert.Contains("Tiêu chí review", again);
        Assert.Equal("skill_mandatory", await (await admin.Put($"/v1/repos/{repo}/skills/off", new { role = "reviewer", skillId = criteria, off = true })).ErrorCode());
    }
}
