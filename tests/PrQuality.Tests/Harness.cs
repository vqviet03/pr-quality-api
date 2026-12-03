using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PrQuality.Api;
using PrQuality.Runner;
using PrQuality.Shared.Data;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PrQuality.Tests;

/// <summary>
/// Boots the real API against a throwaway PostgreSQL database (PRQ_TEST_PG, default localhost:5433),
/// applies module migrations and the demo seed. Uses the fake Git server, fixture AI provider and the local sandbox runner.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public static readonly string Admin = Environment.GetEnvironmentVariable("PRQ_TEST_PG_ADMIN") ?? "Host=localhost;Port=5433;Username=postgres;Database=postgres";
    public readonly string Database = $"prq_test_{Guid.NewGuid():N}"[..24];

    /// <summary>
    /// PRQ_TEST_DB_LAYOUT=split runs every module group in its own database, like the production layout of separate
    /// Neon projects (identity, projects, review, execution). Default: one database with a schema per module.
    /// </summary>
    public static readonly bool Split = Environment.GetEnvironmentVariable("PRQ_TEST_DB_LAYOUT") == "split";
    private static readonly string[] Groups = ["identity", "projects", "review", "execution"];
    private IEnumerable<string> Databases => Split ? Groups.Select(g => $"{Database}_{g}") : [Database];
    private string ConnectionFor(string db) => $"Host=localhost;Port=5433;Database={db};Username=prq;Password=prq-dev-only";
    public string ConnectionString => $"Host=localhost;Port=5433;Database={Database};Username=prq;Password=prq-dev-only";
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "prq-tests-" + Guid.NewGuid().ToString("N")[..8]);

    protected virtual Dictionary<string, string?> Overrides => new();

    /// <summary>
    /// PRQ_TEST_RUNNER=remote runs workspaces through a runner service (started here on a local port, shared-token auth),
    /// as in production where the runner is a separate Cloud Run service. Default: the in-process local runner.
    /// </summary>
    public static readonly bool RemoteRunner = Environment.GetEnvironmentVariable("PRQ_TEST_RUNNER") == "remote";
    private RunnerHost? _runnerHost;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // UseSetting feeds host configuration early enough for service registration (ConfigureAppConfiguration runs too late).
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Split ? ConnectionFor($"{Database}_execution") : ConnectionString,
            ["App:PublicApiUrl"] = "http://localhost",
            ["App:FrontendUrl"] = "http://localhost",
            // Same storage as the Cloud Run deployment: artifacts and the key ring live in PostgreSQL.
            ["Storage:Provider"] = "postgres",
            ["DataProtection:Store"] = "postgres",
            ["Runner:Root"] = Path.Combine(Root, "runner"),
            ["Runbox:ViewerGraceSeconds"] = "6",
            ["Runbox:LeaveGraceSeconds"] = "2",
            ["Runbox:FirstViewerGraceSeconds"] = "8",
            ["Runbox:ReaperSeconds"] = "1",
            ["Review:CiWaitMinutes"] = "1",
            ["Review:DebounceSeconds"] = "0",
        };
        if (RemoteRunner)
        {
            _runnerHost = RunnerHost.Start(Path.Combine(Root, "runner"));
            settings["Runner:Mode"] = "remote";
            settings["Runner:Remote:Url"] = _runnerHost.Url;
            settings["Runner:Remote:Token"] = _runnerHost.Token;
        }
        if (Split)   // the documented production keys: one connection string per group
            foreach (var g in Groups) settings[$"ConnectionStrings:{char.ToUpperInvariant(g[0])}{g[1..]}"] = ConnectionFor($"{Database}_{g}");
        foreach (var (k, v) in settings.Concat(Overrides)) builder.UseSetting(k, v);
    }

    public async Task InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Admin))
        {
            await conn.OpenAsync();
            foreach (var db in Databases) await new NpgsqlCommand($"CREATE DATABASE {db} OWNER prq", conn).ExecuteNonQueryAsync();
        }
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Migrator>().MigrateAsync();
        await DemoSeed.RunAsync(scope.ServiceProvider);
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_runnerHost is not null) await _runnerHost.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(Admin);
        await conn.OpenAsync();
        foreach (var db in Databases) await new NpgsqlCommand($"DROP DATABASE IF EXISTS {db} WITH (FORCE)", conn).ExecuteNonQueryAsync();
        try { Directory.Delete(Root, true); } catch { }
    }

    public HttpClient Anonymous() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>Signs in through the real OAuth endpoints against the fake Git server consent page.</summary>
    public async Task<HttpClient> LoginAsync(string login, Guid? serverId = null)
    {
        var c = Anonymous();
        var start = await c.GetAsync($"/v1/auth/github/start?serverId={serverId ?? DemoSeed.FakeServerId}&returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var consent = await c.GetStringAsync(start.Headers.Location!.PathAndQuery);
        var href = WebUtility.HtmlDecode(Regex.Match(consent, $"data-login='{login}'[^>]*href='([^']*)'").Groups[1].Value);
        var basePath = start.Headers.Location!.AbsolutePath[..start.Headers.Location!.AbsolutePath.LastIndexOf('/')];
        var approve = await c.GetAsync($"{basePath}/{href}");
        var callback = await c.GetAsync(approve.Headers.Location!.PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        c.DefaultRequestHeaders.Add("X-PRQ-CSRF", "1");
        return c;
    }
}

/// <summary>A runner service (the same endpoints as the Cloud Run runner) on a free local port.</summary>
public sealed class RunnerHost : IAsyncDisposable
{
    private readonly Microsoft.AspNetCore.Builder.WebApplication _app;
    public string Url { get; }
    public string Token { get; }

    private RunnerHost(Microsoft.AspNetCore.Builder.WebApplication app, string url, string token) { _app = app; Url = url; Token = token; }

    public static RunnerHost Start(string root, Dictionary<string, string?>? extra = null)
    {
        var token = Guid.NewGuid().ToString("N");
        var b = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Runner:Root"] = root, ["Runner:Service:Token"] = token });
        if (extra is not null) b.Configuration.AddInMemoryCollection(extra);
        b.Services.AddRunnerService();
        var app = b.Build();
        app.MapRunnerService();
        app.StartAsync().GetAwaiter().GetResult();
        var url = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();
        return new RunnerHost(app, url, token);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public static class Http
{
    public static async Task<JsonElement> Data(this HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {r.RequestMessage?.RequestUri}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("data");
    }

    public static async Task<string> ErrorCode(this HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.False(r.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    public static Task<HttpResponseMessage> Post(this HttpClient c, string url, object? body = null) => c.PostAsJsonAsync(url, body ?? new { });
    public static Task<HttpResponseMessage> Put(this HttpClient c, string url, object? body = null) => c.PutAsJsonAsync(url, body ?? new { });
    public static async Task<JsonElement> GetData(this HttpClient c, string url) => await (await c.GetAsync(url)).Data();

    public static async Task<T> Eventually<T>(Func<Task<T>> probe, Func<T, bool> done, int seconds = 90)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        T last;
        do { last = await probe(); if (done(last)) return last; await Task.Delay(700); } while (DateTime.UtcNow < until);
        throw new TimeoutException($"Condition not met; last value: {last}");
    }
}

public sealed class NoWorkerFactory : ApiFactory
{
    protected override Dictionary<string, string?> Overrides => new() { ["Worker:Enabled"] = "false" };
}

/// <summary>Runner with configured (personal/secret) mode re-enabled, for the tests of that mode.</summary>
public sealed class ConfiguredRunnerFactory : ApiFactory
{
    protected override Dictionary<string, string?> Overrides => new() { ["Runbox:AllowConfigured"] = "true" };
}
