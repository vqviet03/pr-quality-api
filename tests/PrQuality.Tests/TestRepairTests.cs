using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Execution;
using PrQuality.Projects;

namespace PrQuality.Tests;

/// <summary>
/// An AI-written test that fails is suspected first: the agent corrects a wrong test and runs it again; a correction that would loosen
/// the test is refused; a test that never ran cleanly is "not verified", and only a sound test that fails stays a failure.
/// </summary>
public sealed class TestRepairTests(ConfiguredRunnerFactory f) : IClassFixture<ConfiguredRunnerFactory>
{
    private async Task<JsonElement> RunAsync(object config)
    {
        var (owner, prId) = await Flows.Reviewed(f);
        string id;
        using (var scope = f.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var projects = sp.GetRequiredService<ProjectsDbContext>();
            var pull = await projects.Pulls.FirstAsync(p => p.Id == Guid.Parse(prId));
            var repo = await projects.Repos.FirstAsync(r => r.Id == pull.RepoId);
            var test = new GeneratedScenario(Guid.NewGuid(), "F-01", "[AI] Tái hiện", "playwright", null, PrQuality.Shared.Json.Serialize(config), null);
            id = (await sp.GetRequiredService<RunService>().CreateAsync(repo, pull, pull.HeadSha, pull.HeadSha[..7], [], "review", null, null, null, default, generated: [test])).Id.ToString();
        }
        return await Http.Eventually(() => owner.GetData($"/v1/runs/{id}"),
            x => x.GetProperty("run").GetProperty("status").GetString() is "Passed" or "Failed" or "Error", 180);
    }

    private static JsonElement Result(JsonElement run) => run.GetProperty("run").GetProperty("results").GetArrayLength() > 0 ? run.GetProperty("run").GetProperty("results")[0]
        : throw new Xunit.Sdk.XunitException("Run không có kết quả: " + run.GetProperty("run").GetRawText());

    [Fact]
    public async Task A_wrong_selector_in_the_agents_test_is_corrected_and_the_test_runs_again()
    {
        var run = await RunAsync(new
        {
            route = "/exercises/new", viewport = new[] { 1280, 800 }, dataTimeoutMs = 5000, readySelector = "[data-testid=add-group]",
            steps = new object[] { new { action = "expectText", selector = "[data-testid=add-group-old]", text = "Thêm nhóm", name = "Có nút Thêm nhóm" } },
        });
        var result = Result(run);
        Assert.Equal("passed", result.GetProperty("status").GetString());
        var repair = Assert.Single(result.GetProperty("repairs").EnumerateArray());
        Assert.Equal("test", repair.GetProperty("cause").GetString());
        Assert.Equal("passed", repair.GetProperty("outcome").GetString());
        Assert.Contains("add-group-old", repair.GetProperty("before").GetString());
        Assert.DoesNotContain("add-group-old", repair.GetProperty("after").GetString());
    }

    [Fact]
    public void A_correction_that_drops_or_changes_a_check_without_a_reason_is_refused()
    {
        var original = new CheckScenario { Kind = "playwright", ConfigJson = """{"route":"/","steps":[{"action":"expectText","selector":"h1","text":"Đơn hàng"}]}""" };
        static TestRepairAnswer With(string config, string? why = null) => new() { Cause = "test", Change = "x", Config = config, ExpectationChange = why };
        Assert.Contains(TestDoctor.Guard(original, With("""{"route":"/","steps":[]}""")), e => e.Contains("không được bỏ bước kiểm tra"));
        Assert.Contains(TestDoctor.Guard(original, With("""{"route":"/","steps":[{"action":"expectText","selector":"h1","text":"Trang"}]}""")), e => e.Contains("không có lý do"));
        Assert.Empty(TestDoctor.Guard(original, With("""{"route":"/","steps":[{"action":"expectText","selector":"h1","text":"Trang"}]}""", "Yêu cầu ghi tiêu đề là Trang, test đọc nhầm.")));
        Assert.Empty(TestDoctor.Guard(original, With("""{"route":"/orders","steps":[{"action":"expectText","selector":"main h1","text":"Đơn hàng"}]}""")));
        Assert.Contains(TestDoctor.Guard(original, With("""{"route":"/","mocks":{"a":"b"},"steps":[{"action":"expectText","selector":"h1","text":"Đơn hàng"}]}""")), e => e.StartsWith("mocks"));
    }

    [Fact]
    public async Task A_test_the_agent_cannot_make_run_is_not_verified_and_a_sound_failing_test_stays_failed()
    {
        // The fixture agent wants to drop the check ("loosen"): refused, so the result is "not verified", not a product failure.
        var loosened = Result(await RunAsync(new
        {
            route = "/exercises/new", dataTimeoutMs = 5000, readySelector = "[data-testid=add-group]", note = "loosen",
            steps = new object[] { new { action = "expectText", selector = "[data-testid=add-group]", text = "Không có chữ này", name = "Kiểm tra" } },
        }));
        Assert.Equal("error", loosened.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(Assert.Single(loosened.GetProperty("repairs").EnumerateArray()).GetProperty("rejected").GetString()));
        Assert.Contains(loosened.GetProperty("steps").EnumerateArray(), s => s.GetProperty("name").GetString() == "Chưa kiểm chứng được");

        // The agent reads it as the product's behaviour: the failure stands.
        var product = Result(await RunAsync(new
        {
            route = "/exercises/new", dataTimeoutMs = 5000, readySelector = "[data-testid=add-group]",
            steps = new object[] { new { action = "expectText", selector = "[data-testid=add-group]", text = "Không có chữ này", name = "Kiểm tra" } },
        }));
        Assert.Equal("failed", product.GetProperty("status").GetString());
        Assert.Equal("product", Assert.Single(product.GetProperty("repairs").EnumerateArray()).GetProperty("cause").GetString());
        // Counted only because it failed again, then compared with the pull request's base commit (which lacks that text too).
        Assert.Equal([2, 2], product.GetProperty("reproduced").EnumerateArray().Select(x => x.GetInt32()));
        var baseline = product.GetProperty("baseline");
        Assert.Equal("fails_same", baseline.GetProperty("status").GetString());
        Assert.Contains("có từ trước PR", baseline.GetProperty("detail").GetString());
    }
}
