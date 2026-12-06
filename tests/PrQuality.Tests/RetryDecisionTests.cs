using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrQuality.Api;
using PrQuality.Execution;
using PrQuality.Projects;
using PrQuality.Runner;

namespace PrQuality.Tests;

/// <summary>A runner whose next workspace preparations fail the way a restarting or misconfigured runner VM does.</summary>
public sealed class FlakyRunnerFactory : ApiFactory
{
    public int FailPrepares;
    public HttpStatusCode FailStatus = HttpStatusCode.ServiceUnavailable;
    public string FailMessage = "Runner VM đang khởi động lại.";

    protected override Dictionary<string, string?> Overrides => new() { ["Runner:DecisionMinutes"] = "0.25" };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            var original = s.Last(d => d.ServiceType == typeof(IRunner));
            s.Remove(original);
            s.AddSingleton<IRunner>(sp =>
            {
                var inner = original.ImplementationInstance as IRunner ?? (original.ImplementationFactory is { } make
                    ? (IRunner)make(sp) : (IRunner)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!));
                var proxy = DispatchProxy.Create<IRunner, FlakyProxy>();
                ((FlakyProxy)(object)proxy).Init(inner, this);
                return proxy;
            });
        });
    }

    public class FlakyProxy : DispatchProxy
    {
        private IRunner _inner = null!;
        private FlakyRunnerFactory _owner = null!;
        public void Init(IRunner inner, FlakyRunnerFactory owner) { _inner = inner; _owner = owner; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IRunner.PrepareAsync) && args?[0] is string ws && (ws.StartsWith("run-") || ws.StartsWith("rb-")) &&
                Interlocked.Decrement(ref _owner.FailPrepares) >= 0)
                return Task.FromException(new RunnerUnavailableException(_owner.FailStatus, _owner.FailMessage));
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException e) { throw e.InnerException!; }
        }
    }
}

public sealed class RetryDecisionTests(FlakyRunnerFactory f) : IClassFixture<FlakyRunnerFactory>
{
    [Fact]
    public async Task A_persons_run_retries_a_temporary_503_without_waiting_for_a_choice()
    {
        var (owner, pr) = await Flows.Reviewed(f);
        var scenario = await ScenarioAsync();
        f.FailMessage = "Runner VM đang khởi động lại.";
        f.FailStatus = HttpStatusCode.ServiceUnavailable;
        Interlocked.Exchange(ref f.FailPrepares, 1);
        var id = (await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data()).GetProperty("id").GetString();
        var done = await UntilAsync(owner, id, "Passed", "Error", "WaitingDecision");
        Assert.Equal("Passed", done.GetProperty("run").GetProperty("status").GetString());
        Assert.Contains(await LogsAsync(owner, id), line => line.Contains("tự thử lại"));
    }

    [Fact]
    public async Task A_persons_run_waits_for_a_choice_after_a_runner_failure_and_goes_on_when_asked()
    {
        var (owner, pr) = await Flows.Reviewed(f);
        var scenario = await ScenarioAsync();
        f.FailMessage = "Runner VM đang khởi động lại.";
        f.FailStatus = HttpStatusCode.Conflict;
        Interlocked.Exchange(ref f.FailPrepares, 1);
        var id = (await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data()).GetProperty("id").GetString();

        var waiting = await UntilAsync(owner, id, "WaitingDecision", "Passed", "Error");
        var run = waiting.GetProperty("run");
        Assert.Equal("WaitingDecision", run.GetProperty("status").GetString());
        var decision = run.GetProperty("decision");
        Assert.Equal(["wait_retry", "retry_now", "stop"], decision.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("id").GetString()).ToArray());
        Assert.Contains("tạm thời", decision.GetProperty("summary").GetString());
        using (var scope = f.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<PrQuality.Review.ReviewDbContext>().Notifications.AnyAsync(n => n.Kind == "run.decision" && n.Link == $"/runs/{id}"));

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Post($"/v1/runs/{id}/decision", new { choice = "later" })).StatusCode);
        (await owner.Post($"/v1/runs/{id}/decision", new { choice = "retry_now" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.Post($"/v1/runs/{id}/decision", new { choice = "stop" })).StatusCode);

        var done = await UntilAsync(owner, id, "Passed", "Error", "Failed");
        Assert.Equal("Passed", done.GetProperty("run").GetProperty("status").GetString());
        var logs = await LogsAsync(owner, id);
        Assert.Contains(logs, l => l.StartsWith("Phân tích:"));
        Assert.Contains(logs, l => l.Contains("thử lại ngay"));
    }

    [Fact]
    public async Task An_agents_run_tries_once_more_by_itself_then_stops_when_nobody_chooses()
    {
        var (owner, pr) = await Flows.Reviewed(f);
        var scenario = await ScenarioAsync();
        f.FailMessage = "Runner VM đang khởi động lại.";
        f.FailStatus = HttpStatusCode.Conflict;
        Interlocked.Exchange(ref f.FailPrepares, 2);
        string id;
        using (var scope = f.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var pull = await sp.GetRequiredService<ProjectsDbContext>().Pulls.AsNoTracking().FirstAsync(p => p.Id == Guid.Parse(pr));
            var repo = await sp.GetRequiredService<ProjectsDbContext>().Repos.AsNoTracking().FirstAsync(r => r.Id == pull.RepoId);
            id = (await sp.GetRequiredService<RunService>().CreateAsync(repo, pull, pull.HeadSha, pull.HeadSha[..7], [scenario], "review", null, null, null, default)).Id.ToString();
        }

        var waiting = await UntilAsync(owner, id, "WaitingDecision", "Passed", "Error");
        Assert.Equal("WaitingDecision", waiting.GetProperty("run").GetProperty("status").GetString());
        Assert.Contains(await LogsAsync(owner, id), l => l.Contains("tự chờ"));   // the one automatic retry came first

        var stopped = await UntilAsync(owner, id, "Error", "Passed");
        Assert.Equal("Error", stopped.GetProperty("run").GetProperty("status").GetString());
        Assert.Contains("Không ai chọn", stopped.GetProperty("run").GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_runner_that_needs_an_administrator_stops_at_once_with_who_must_act()
    {
        var (owner, pr) = await Flows.Reviewed(f);
        var scenario = await ScenarioAsync();
        f.FailMessage = "Runner VM must use Linux network isolation.";
        f.FailStatus = HttpStatusCode.ServiceUnavailable;
        Interlocked.Exchange(ref f.FailPrepares, 1);
        var id = (await (await owner.Post("/v1/runs", new { prId = pr, scenarioIds = new[] { scenario } })).Data()).GetProperty("id").GetString();

        var done = await UntilAsync(owner, id, "Error", "Passed", "WaitingDecision");
        Assert.Equal("Error", done.GetProperty("run").GetProperty("status").GetString());
        Assert.Contains("Quản trị viên", done.GetProperty("run").GetProperty("error").GetString());
        Interlocked.Exchange(ref f.FailPrepares, 0);
    }

    [Fact]
    public async Task A_runbox_session_asks_after_a_runner_failure_and_stops_when_the_person_says_so()
    {
        var (owner, pr) = await Flows.Reviewed(f);
        f.FailMessage = "Runner VM đang khởi động lại.";
        f.FailStatus = HttpStatusCode.Conflict;
        Interlocked.Exchange(ref f.FailPrepares, 1);
        var id = (await (await owner.Post("/v1/runbox", new { prId = pr, findingId = await Flows.UiFinding(f, pr) })).Data()).GetProperty("id").GetString();
        using var beat = new CancellationTokenSource();
        _ = Task.Run(async () => { while (!beat.IsCancellationRequested) { try { await owner.Post($"/v1/runbox/{id}/heartbeat"); await Task.Delay(2000, beat.Token); } catch { } } });
        try
        {
            var waiting = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"),
                s => s.GetProperty("session").GetProperty("status").GetString() is "WaitingDecision" or "Ready" or "Failed", 90);
            Assert.Equal("WaitingDecision", waiting.GetProperty("session").GetProperty("status").GetString());
            Assert.Equal(3, waiting.GetProperty("decision").GetProperty("options").GetArrayLength());

            (await owner.Post($"/v1/runbox/{id}/decision", new { choice = "stop" })).EnsureSuccessStatusCode();
            var failed = await Http.Eventually(() => owner.GetData($"/v1/runbox/{id}"), s => s.GetProperty("session").GetProperty("status").GetString() is "Failed" or "Ready", 30);
            Assert.Equal("Failed", failed.GetProperty("session").GetProperty("status").GetString());
            var events = (await owner.GetData($"/v1/runbox/{id}/events/history?after=0")).EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
            Assert.Contains("env.decision_required", events);
            Assert.Contains("env.decision_made", events);
            Assert.DoesNotContain(events, t => t == "env.ready");
        }
        finally { await beat.CancelAsync(); await owner.Post($"/v1/runbox/{id}/stop"); }
    }

    [Fact]
    public async Task The_advisor_stops_after_the_last_retry_and_its_answers_follow_the_rules()
    {
        var advisor = new RetryAdvisor(null!, null!, null!, null!);
        var last = await advisor.AdviseAsync(Guid.NewGuid(), null, new FailureFacts("runner", "busy", null, null, 5, 4, [], null), default);
        Assert.Equal("stop", last.Action);
        Assert.Contains("4 lần", last.Summary);

        Assert.Empty(RetryAdvisor.Rules(new RetryAdvice { Cause = "transient", Action = "ask", Summary = "Mạng chập chờn", WaitSeconds = 30 }));
        Assert.NotEmpty(RetryAdvisor.Rules(new RetryAdvice { Cause = "configuration", Action = "ask", Summary = "Sai cấu hình", WaitSeconds = 30 }));
        Assert.NotEmpty(RetryAdvisor.Rules(new RetryAdvice { Cause = "configuration", Action = "stop", Summary = "Sai cấu hình" }));
        Assert.Equal("2 phút", RetryAdvisor.Describe(120));
        Assert.Equal("45 giây", RetryAdvisor.Describe(45));
    }

    private async Task<Guid> ScenarioAsync()
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var scenario = new CheckScenario { Id = Guid.NewGuid(), RepoId = DemoSeed.RepoId, Name = "Retry check", Kind = "command", Command = "echo ok", ConfigJson = "{}" };
        db.Scenarios.Add(scenario);
        await db.SaveChangesAsync();
        return scenario.Id;
    }

    private static Task<JsonElement> UntilAsync(HttpClient client, string? id, params string[] statuses) =>
        Http.Eventually(() => client.GetData($"/v1/runs/{id}"), x => statuses.Contains(x.GetProperty("run").GetProperty("status").GetString()), 95);

    private static async Task<List<string>> LogsAsync(HttpClient client, string? id) =>
        (await client.GetData($"/v1/runs/{id}/logs")).GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("text").GetString() ?? "").ToList();
}
