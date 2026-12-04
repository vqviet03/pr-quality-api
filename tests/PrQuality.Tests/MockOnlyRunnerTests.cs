using System.Net;
using System.Text.Json.Nodes;
using PrQuality.Execution;

namespace PrQuality.Tests;

public sealed class MockOnlyRunnerTests(NoWorkerFactory f) : IClassFixture<NoWorkerFactory>
{
    [Fact]
    public async Task Personal_configuration_and_runner_secrets_are_refused_while_mock_only()
    {
        var owner = await f.LoginAsync("minh-tran");
        var policy = await owner.GetData("/v1/runbox/policy");
        Assert.False(policy.GetProperty("configuredAllowed").GetBoolean());

        var open = await owner.Post("/v1/runbox", new { prId = Guid.NewGuid(), findingId = Guid.NewGuid(), dataMode = "configured", confirm = true });
        Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        Assert.Contains("runner_mock_only", await open.Content.ReadAsStringAsync());

        var secret = await owner.Put($"/v1/admin/secrets/runbox-{Guid.NewGuid():N}-api-key", new { value = "test-only" });
        Assert.Equal(HttpStatusCode.Conflict, secret.StatusCode);
        Assert.Contains("runner_mock_only", await secret.Content.ReadAsStringAsync());
    }

    [Fact]
    public void A_needed_connection_that_cannot_be_mocked_stops_the_run_with_its_reason()
    {
        var covered = new EnvProposal
        {
            Profile = new JsonObject { ["startCommand"] = "npm start" },
            Dependencies =
            [
                new() { Name = "Payments API", Kind = "http", Handling = "mock", MockId = "payments" },
                new() { Name = "Analytics", Kind = "sdk", Handling = "not_needed" },
            ],
        };
        Assert.Null(MockCoverage.Blocker(covered));

        covered.Dependencies.Add(new() { Name = "Orders DB", Kind = "database", Target = "DATABASE_URL", Handling = "unmockable", Reason = "dùng driver Postgres trực tiếp, không có chế độ bộ nhớ" });
        var why = MockCoverage.Blocker(covered);
        Assert.NotNull(why);
        Assert.Contains("Orders DB (DATABASE_URL)", why);
        Assert.Contains("không có chế độ bộ nhớ", why);
        Assert.Contains("dữ liệu giả lập", MockCoverage.Blocker(new EnvProposal { Supported = false, Reason = "cần Docker" })!);
    }

    [Fact]
    public void Setup_answers_must_tie_mocked_connections_to_a_mock_and_explain_unmockable_ones()
    {
        var profile = new JsonObject { ["startCommand"] = "npx vite --port $PORT", ["listen"] = "tcp" };
        Assert.Empty(EnvRules.Setup(new EnvProposal { Profile = profile.DeepClone().AsObject(), Dependencies = [new() { Name = "Docs site", Handling = "not_needed" }] }));
        var errors = EnvRules.Setup(new EnvProposal
        {
            Profile = profile.DeepClone().AsObject(),
            Dependencies = [new() { Name = "Weather API", Handling = "mock", MockId = "nope" }, new() { Name = "Kafka", Handling = "unmockable" }],
        });
        Assert.Contains(errors, e => e.Contains("Weather API") && e.Contains("mockId"));
        Assert.Contains(errors, e => e.Contains("Kafka") && e.Contains("reason"));
    }
}
