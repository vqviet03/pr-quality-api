using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using PrQuality.Execution;
using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class RunboxRecoveryTests
{
    [Theory]
    [InlineData("npx next dev --hostname 127.0.0.1 --port $PORT --strictPort", "npx next dev --hostname 127.0.0.1 --port $PORT")]
    [InlineData("npx next dev --strictPort --port $PORT", "npx next dev --port $PORT")]
    [InlineData("npx vite --host 127.0.0.1 --port $PORT --strictPort", null)]
    public void Only_next_commands_drop_the_unsupported_flag(string command, string? expected)
    {
        var failure = new BootResult(false, "start", "App exited", "[app] error: unknown option '--strictPort'", false);
        Assert.Equal(expected, RunboxEnvRunner.RepairStartCommand(command, failure));
        Assert.Null(RunboxEnvRunner.RepairStartCommand(command, failure with { LogTail = "Error loading next.config.js" }));
    }

    [Fact]
    public void A_repository_can_only_reference_its_own_test_secrets_and_the_doctor_cannot_change_them()
    {
        var repo = Guid.NewGuid();
        var valid = $"runbox-{repo:N}-test-key";
        Assert.True(RunboxEnvRunner.IsRepositorySecret(repo, valid));
        Assert.False(RunboxEnvRunner.IsRepositorySecret(Guid.NewGuid(), valid));
        Assert.False(RunboxEnvRunner.IsRepositorySecret(repo, "ai-provider-key"));
        var saved = new RuntimeConfig { SecretEnv = new() { ["FIXTURE_KEY"] = valid } };
        var patch = new System.Text.Json.Nodes.JsonObject { ["SECRETENV"] = new System.Text.Json.Nodes.JsonObject { ["OTHER"] = "new-key" } };
        Assert.Equal(saved.SecretEnv, RunboxProfiles.Apply(saved, patch).SecretEnv);
    }

    [Fact]
    public async Task A_rate_limited_exec_is_reported_as_transient_without_replaying_the_command()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = "http://runner.test",
            ["Runner:Remote:Token"] = "test-runner",
        }).Build();
        using var handler = new RateLimitedRunner();
        using var runner = new RemoteRunner(config, NullLogger<RemoteRunner>.Instance, handler);
        var error = await Assert.ThrowsAsync<RunnerUnavailableException>(() =>
            runner.ExecAsync("test-workspace", "node --version", new RuntimeConfig(), null, default));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.Status);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task A_cold_vm_waits_for_the_isolated_runner_to_replace_an_old_container()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = "http://runner.test",
            ["Runner:Remote:Token"] = "test-runner",
        }).Build();
        using var handler = new WarmingRunner();
        using var runner = new RemoteRunner(config, NullLogger<RemoteRunner>.Instance, handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await runner.WaitHealthyAsync(deadline.Token);
        Assert.Equal(2, handler.CapabilityRequests);
    }

    private sealed class WarmingRunner : HttpMessageHandler
    {
        public int CapabilityRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath == "/healthz" ? """{"status":"ok"}""" :
                ++CapabilityRequests == 1 ? """{"isolation":"none"}""" : """{"isolation":"linux"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RateLimitedRunner : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("Rate exceeded.") });
        }
    }
}
