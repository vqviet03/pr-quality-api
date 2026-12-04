using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.AI;
using PrQuality.Shared;

namespace PrQuality.Tests;

/// <summary>
/// Users see one clean pass of each agent and the system's errors only as a code; managers who see operations get every attempt
/// and look the code up.
/// </summary>
public sealed class SystemErrorTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Users_see_one_pass_and_a_code_managers_see_every_attempt()
    {
        var subject = $"review_run:{Guid.NewGuid()}";
        var now = DateTimeOffset.UtcNow;
        Guid retried = Guid.NewGuid(), passed = Guid.NewGuid(), failed = Guid.NewGuid();
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
            AgentRun Run(Guid id, string role, int minutes, string? error = null) => new()
            {
                Id = id, OrgId = PrQuality.Api.DemoSeed.OrgId, RepoId = PrQuality.Api.DemoSeed.RepoId, Role = role, ProviderName = "fixture", Model = "m",
                Status = "Succeeded", Error = error, CreatedAt = now.AddMinutes(minutes), Subject = subject,
            };
            db.AgentRuns.AddRange(Run(retried, "reviewer", 0, "Kết quả không đúng mẫu"), Run(passed, "reviewer", 1), Run(failed, "verification_planner", 2, "Kết quả không đúng mẫu"));
            db.AgentSteps.AddRange(
                new AgentStep { RunId = retried, Seq = 1, Kind = "error", Name = "invalid_output", Detail = "Kết quả không đúng mẫu, đã yêu cầu AI làm lại:\n- path sai", At = now },
                new AgentStep { RunId = passed, Seq = 1, Kind = "done", Name = "done", Detail = "Hoàn tất", At = now },
                new AgentStep { RunId = failed, Seq = 1, Kind = "error", Name = "invalid_output", Detail = "Kết quả không đúng mẫu, hết lượt làm lại:\n- role \"admin\" không có", At = now });
            await db.SaveChangesAsync();
        }

        var member = await f.LoginAsync("linh-nguyen");
        var seen = (await member.GetData($"/v1/agent-runs?subject={Uri.EscapeDataString(subject)}")).EnumerateArray().ToList();
        Assert.DoesNotContain(seen, r => r.GetProperty("id").GetGuid() == retried);
        var hidden = seen.Single(r => r.GetProperty("id").GetGuid() == failed);
        Assert.Equal("SystemError", hidden.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("error").ValueKind);
        Assert.DoesNotContain("admin", hidden.GetRawText());
        var code = hidden.GetProperty("errorCode").GetString()!;
        Assert.Equal(SystemErrors.Code(failed), code);
        Assert.Equal("permission_denied", await (await member.GetAsync($"/v1/admin/errors/{code}")).ErrorCode());

        var owner = await f.LoginAsync("minh-tran");
        var all = (await owner.GetData($"/v1/agent-runs?subject={Uri.EscapeDataString(subject)}")).EnumerateArray().ToList();
        Assert.Equal(3, all.Count);
        Assert.Contains("role \\\"admin\\\"", all.Single(r => r.GetProperty("id").GetGuid() == failed).GetRawText());
        var found = await owner.GetData($"/v1/admin/errors/{code}");
        Assert.Contains("role \\\"admin\\\"", found.GetProperty("agentRuns").GetRawText());

        // The managers' view of how well agents follow their contracts counts these attempts.
        Assert.Equal("permission_denied", await (await member.GetAsync("/v1/admin/ai-quality")).ErrorCode());
        var quality = await owner.GetData("/v1/admin/ai-quality?days=7");
        Assert.True(quality.GetProperty("retried").GetInt32() >= 1);
        Assert.True(quality.GetProperty("gaveUp").GetInt32() >= 1);
        Assert.Contains(quality.GetProperty("roles").EnumerateArray(), r => r.GetProperty("retryRate").GetDouble() > 0 && r.GetProperty("topErrors").GetArrayLength() > 0);
    }

    [Fact]
    public void A_code_reads_back_to_its_id()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id.ToString("N")[..8], SystemErrors.Prefix(SystemErrors.Code(id)));
        Assert.Null(SystemErrors.Prefix("not a code"));
    }
}

public sealed class AiQualityFoldTests
{
    [Fact]
    public void The_same_mistake_counts_once_whatever_its_index_value_or_list()
    {
        var a = PrQuality.Api.AiQuality.Fold("findings[3] \"Log thừa\": path \"src/a.ts\" không có trong các file được cung cấp (chép đúng đường dẫn; các file: x, y).");
        var b = PrQuality.Api.AiQuality.Fold("findings[0] \"Sai\": path \"lib/b.ts\" không có trong các file được cung cấp (chép đúng đường dẫn; các file: z).");
        Assert.Equal(a, b);
        Assert.Equal(["x: thiếu"], PrQuality.Api.AiQuality.Reasons("Kết quả không đúng mẫu, đã yêu cầu AI làm lại:\n- x: thiếu").ToList());
        Assert.Contains("condition (khi nào xảy ra) không được trống", PrQuality.Api.AiQuality.Fold("findings[1] \"t\": condition (khi nào xảy ra) không được trống."));
    }
}
