using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PrQuality.Runner;

/// <summary>
/// The runner service: <see cref="LocalSandboxRunner"/> exposed over HTTP for an API on another machine
/// (Cloud Run next to an e2-micro VM, or a separate box on-prem). It has no database, Git, AI or user data:
/// only workspace files the API sends, the commands it asks for and their output.
///
/// Callers authenticate with one of:
/// <list type="bullet">
/// <item><c>Runner:Service:Token</c> — shared token in <c>X-Runner-Token</c> (compose, on-prem, tests).</item>
/// <item><c>Runner:Service:AllowedCallers</c> — on Cloud Run with IAM (no unauthenticated access): Cloud Run checks the
/// Google ID token in <c>X-Serverless-Authorization</c> and the invoker role; the service then requires the token's
/// service-account email to be one of these. Honoured only when running on Cloud Run (<c>K_SERVICE</c> set).</item>
/// </list>
/// With neither configured every runner call is refused. The <c>Authorization</c> header is left to the app under test.
/// </summary>
public static class RunnerService
{
    public const string TokenHeader = "X-Runner-Token";
    public const string IamHeader = "X-Serverless-Authorization";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddRunnerService(this IServiceCollection s)
    {
        s.AddSingleton<LocalSandboxRunner>();
        s.AddHostedService<IdleWorkspaceJanitor>();
        return s;
    }

    private sealed record PrepareBody(Dictionary<string, string> Files, Dictionary<string, byte[]>? BinaryFiles, HashSet<string>? ExecutableFiles);
    private sealed record WriteBody(List<FileWrite> Files);
    public sealed record FileWrite(string Path, string? Content);
    private sealed record ReadBody(List<string> Paths);
    private sealed record CacheBody(string Key, string[] Paths);
    private sealed record ListBody(string Prefix, string Suffix, int Max);
    private sealed record ExecBody(string Command, RuntimeConfig Config);
    private sealed record AppBody(RuntimeConfig Config);
    private sealed record ReadyBody(string Path, int TimeoutMs);

    public static IEndpointRouteBuilder MapRunnerService(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/runner/v1").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            // Marks the runner's own refusals, so clients do not mistake them for the app's responses or retry them.
            IResult Own(IResult r) { http.Response.Headers["X-Runner-Error"] = "1"; return r; }
            var denied = Authorize(http);
            if (denied is not null) return Own(denied);
            try { return await next(ctx); }
            catch (WorkspaceGoneException ex) when (!http.Response.HasStarted) { return Own(Results.Json(new { error = "workspace_gone", message = ex.Message }, statusCode: 404)); }
            catch (ArgumentException ex) when (!http.Response.HasStarted) { return Own(Results.Json(new { error = "bad_request", message = ex.Message }, statusCode: 400)); }
        });

        g.MapGet("/capabilities", (LocalSandboxRunner runner) => Results.Json(new { isolation = runner.Isolation, workspaceFileMetadata = true, agentCommands = runner.Isolated }));

        g.MapGet("/disk", (LocalSandboxRunner runner) => Results.Json(runner.DiskCapacity(), Json));

        g.MapPost("/workspaces/{id}", async (string id, PrepareBody body, LocalSandboxRunner r, CancellationToken ct) =>
        {
            var files = new WorkspaceSnapshot { BinaryFiles = body.BinaryFiles ?? [], ExecutableFiles = body.ExecutableFiles ?? [] };
            foreach (var (path, content) in body.Files) files.Add(path, content);
            await r.PrepareAsync(id, files, ct);
            return Results.NoContent();
        });
        g.MapPut("/workspaces/{id}/files", async (string id, WriteBody body, LocalSandboxRunner r, CancellationToken ct) =>
        {
            await r.WriteFilesAsync(id, body.Files.Select(f => (f.Path, f.Content)), ct);
            return Results.NoContent();
        });
        g.MapPost("/workspaces/{id}/files/read", async (string id, ReadBody body, LocalSandboxRunner r, CancellationToken ct) =>
            Results.Json(new { files = await r.ReadFilesAsync(id, body.Paths, ct) }, Json));
        g.MapPost("/workspaces/{id}/files/list", async (string id, ListBody body, LocalSandboxRunner r, CancellationToken ct) =>
            Results.Json(new { files = await r.ListFilesAsync(id, body.Prefix, body.Suffix, Math.Clamp(body.Max, 1, 500), ct) }, Json));

        // Output lines stream as NDJSON ({stream,text}); the last line is {result}. A dropped connection kills the command.
        g.MapPost("/workspaces/{id}/exec", async (string id, ExecBody body, LocalSandboxRunner r, HttpContext http) =>
        {
            r.EnsureExists(id);
            var lines = Channel.CreateUnbounded<object>();
            var pump = Pump(http, lines.Reader);
            ExecResult result;
            try { result = await r.ExecAsync(id, body.Command, body.Config, (s, t) => lines.Writer.TryWrite(new { stream = s, text = t }), http.RequestAborted); }
            catch (Exception) { lines.Writer.TryComplete(); await pump; throw; }
            lines.Writer.TryWrite(new { result });
            lines.Writer.TryComplete();
            await pump;
            return Results.Empty;
        });

        // Starts the app and streams its output while it runs. The app lives as long as this request: when the API goes
        // away (or stops the app) the connection drops and the app is stopped, so nothing keeps running unowned.
        g.MapPost("/workspaces/{id}/app", async (string id, AppBody body, LocalSandboxRunner r, HttpContext http) =>
        {
            var lines = Channel.CreateBounded<object>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });
            await r.StartAppAsync(id, body.Config, (s, t) => lines.Writer.TryWrite(new { stream = s, text = t }), http.RequestAborted);
            lines.Writer.TryWrite(new { started = true });
            var pump = Pump(http, lines.Reader);
            try { await r.WaitAppExitAsync(id, http.RequestAborted); lines.Writer.TryWrite(new { exited = true }); }
            catch (OperationCanceledException) { await r.StopAppAsync(id, CancellationToken.None); }
            lines.Writer.TryComplete();
            await pump;
            return Results.Empty;
        });
        g.MapDelete("/workspaces/{id}/app", async (string id, LocalSandboxRunner r, CancellationToken ct) =>
        {
            await r.StopAppAsync(id, ct);
            return Results.NoContent();
        });
        g.MapPost("/workspaces/{id}/ready", async (string id, ReadyBody body, LocalSandboxRunner r, CancellationToken ct) =>
            Results.Json(new { ready = await r.WaitReadyAsync(id, body.Path, TimeSpan.FromMilliseconds(Math.Clamp(body.TimeoutMs, 0, 900_000)), ct) }, Json));
        g.MapPost("/workspaces/{id}/browse", async (string id, BrowserRequest body, LocalSandboxRunner r, CancellationToken ct) =>
            Results.Json(await r.BrowseAsync(id, body, ct), Json));

        // Reverse proxy to the workspace's app (preview, HTTP tool, HTTP scenarios).
        g.Map("/workspaces/{id}/app-http/{**path}", async (string id, string? path, HttpContext http, LocalSandboxRunner r) =>
        {
            // The app root has an empty path; keep a leading slash so the request always has a URI.
            using var req = new HttpRequestMessage(new HttpMethod(http.Request.Method), "/" + (path ?? "") + http.Request.QueryString);
            if (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count > 0)
            {
                var ms = new MemoryStream();
                await http.Request.Body.CopyToAsync(ms, http.RequestAborted);
                ms.Position = 0;
                req.Content = new StreamContent(ms);
            }
            foreach (var (k, v) in http.Request.Headers)
            {
                if (Skipped(k)) continue;
                if (!req.Headers.TryAddWithoutValidation(k, (IEnumerable<string>)v!)) req.Content?.Headers.TryAddWithoutValidation(k, (IEnumerable<string>)v!);
            }
            using var res = await r.SendToAppAsync(id, req, http.RequestAborted);
            http.Response.StatusCode = (int)res.StatusCode;
            foreach (var (k, v) in res.Headers.Concat(res.Content.Headers))
                if (!Skipped(k)) http.Response.Headers[k] = v.ToArray();
            await res.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
            return Results.Empty;
        });

        g.MapPost("/workspaces/{id}/cache/restore", async (string id, CacheBody body, LocalSandboxRunner r, CancellationToken ct) =>
            Results.Json(new { restored = await r.RestoreCacheAsync(id, body.Key, body.Paths, ct) }, Json));
        g.MapPost("/workspaces/{id}/cache/save", async (string id, CacheBody body, LocalSandboxRunner r, CancellationToken ct) =>
        {
            await r.SaveCacheAsync(id, body.Key, body.Paths, ct);
            return Results.NoContent();
        });
        g.MapDelete("/workspaces/{id}", async (string id, LocalSandboxRunner r, CancellationToken ct) =>
        {
            await r.DestroyAsync(id, ct);
            return Results.NoContent();
        });
        g.MapDelete("/workspaces", async (LocalSandboxRunner r, CancellationToken ct) =>
        {
            await r.ResetAsync(ct);
            return Results.NoContent();
        });
        return app;
    }

    private static readonly HashSet<string> Hop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Authorization", "Proxy-Connection",
        "Content-Length", TokenHeader, IamHeader, "Forwarded", "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Cloud-Trace-Context", "Traceparent",
    };
    private static bool Skipped(string header) => Hop.Contains(header);

    private static async Task Pump(HttpContext http, ChannelReader<object> lines)
    {
        http.Response.ContentType = "application/x-ndjson";
        http.Response.Headers.CacheControl = "no-store";
        await http.Response.Body.FlushAsync();
        try
        {
            await foreach (var line in lines.ReadAllAsync())
            {
                await http.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(line, Json));
                await http.Response.Body.WriteAsync("\n"u8.ToArray());
                if (lines.Count == 0) await http.Response.Body.FlushAsync();
            }
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested) { }
    }

    /// <summary>Returns a refusal, or null when the caller may use the runner.</summary>
    public static IResult? Authorize(HttpContext http)
    {
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        var token = config["Runner:Service:Token"];
        var callers = (config["Runner:Service:AllowedCallers"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var onCloudRun = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("K_SERVICE"));
        if (string.IsNullOrEmpty(token) && !(callers.Length > 0 && onCloudRun))
            return Results.Json(new { error = "runner_auth_not_configured", message = "Set Runner:Service:Token, or Runner:Service:AllowedCallers on Cloud Run." }, statusCode: 503);

        if (!string.IsNullOrEmpty(token) && http.Request.Headers[TokenHeader].ToString() is { Length: > 0 } given
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(token)))
            return null;

        if (callers.Length > 0 && onCloudRun && CallerEmail(http.Request.Headers[IamHeader].ToString()) is { } email
            && callers.Contains(email, StringComparer.OrdinalIgnoreCase))
            return null;

        return Results.Json(new { error = "runner_unauthorized" }, statusCode: 401);
    }

    /// <summary>
    /// Service-account email of a Google ID token that Cloud Run already verified (signature, audience, invoker role).
    /// Cloud Run strips the signature before the request reaches the container, so only the claims are read here.
    /// </summary>
    public static string? CallerEmail(string header)
    {
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = header[7..].Trim().Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            var root = doc.RootElement;
            if (root.TryGetProperty("exp", out var exp) && DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()) < DateTimeOffset.UtcNow) return null;
            if (!root.TryGetProperty("iss", out var iss) || iss.GetString() is not ("https://accounts.google.com" or "accounts.google.com")) return null;
            if (root.TryGetProperty("email_verified", out var ev) && ev.ValueKind == JsonValueKind.False) return null;
            return root.TryGetProperty("email", out var e) ? e.GetString() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException) { return null; }
    }
}

/// <summary>
/// Removes workspaces nobody used for <c>Runner:Service:IdleMinutes</c> (default 30) and whose app is not running —
/// leftovers of an API that went away. Only in-memory checks; nothing touches disk while there is nothing to remove.
/// </summary>
public sealed class IdleWorkspaceJanitor(LocalSandboxRunner runner, IConfiguration config, ILogger<IdleWorkspaceJanitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var idle = TimeSpan.FromMinutes(config.GetValue("Runner:Service:IdleMinutes", 30));
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stop).ContinueWith(_ => { });
            foreach (var (id, last) in runner.LastUsed.ToArray())
            {
                if (DateTime.UtcNow - last < idle || runner.IsAppRunning(id)) continue;
                log.LogInformation("Removing idle workspace {Id}", id);
                await runner.DestroyAsync(id, CancellationToken.None);
            }
        }
    }
}
