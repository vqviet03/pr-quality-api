using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PrQuality.Runner;

public sealed class RunnerUnavailableException(HttpStatusCode status, string message) : InvalidOperationException(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Client for a runner service (<see cref="RunnerService"/>). Configuration:
/// <c>Runner:Remote:Url</c> and either <c>Runner:Remote:Token</c> (shared token) or, with no token, a Google ID token for
/// that URL from the VM's metadata server (Cloud Run with IAM: the VM's service account has the invoker role).
/// </summary>
public sealed class RemoteRunner : IRunner, IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string? _token;
    private readonly ILogger<RemoteRunner> _log;
    private readonly IConfiguration _config;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _apps = new();
    private readonly SemaphoreSlim _idTokenGate = new(1, 1);
    private (string Token, DateTime Expires)? _idToken;
    private static readonly JsonSerializerOptions Json = RunnerService.Json;

    public RemoteRunner(IConfiguration config, ILogger<RemoteRunner> log, HttpMessageHandler? handler = null)
    {
        _config = config;
        _log = log;
        _base = new Uri((config["Runner:Remote:Url"] ?? throw new InvalidOperationException("Runner:Remote:Url is required when Runner:Mode=remote")).TrimEnd('/') + "/");
        _token = config["Runner:Remote:Token"] is { Length: > 0 } t ? t : null;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2) }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Id => _config["Runner:Id"] ?? $"remote:{_base.Host}";

    private Uri U(string path) => new(_base, "runner/v1/" + path);
    private static string W(string id) => "workspaces/" + Workspaces.Check(id);

    private async Task AuthorizeAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (_token is not null) { req.Headers.TryAddWithoutValidation(RunnerService.TokenHeader, _token); return; }
        req.Headers.TryAddWithoutValidation(RunnerService.IamHeader, "Bearer " + await IdTokenAsync(ct));
    }

    /// <summary>Google ID token for the runner URL from the metadata server, cached until shortly before it expires.</summary>
    private async Task<string> IdTokenAsync(CancellationToken ct)
    {
        if (_idToken is { } c && c.Expires > DateTime.UtcNow) return c.Token;
        await _idTokenGate.WaitAsync(ct);
        try
        {
            if (_idToken is { } c2 && c2.Expires > DateTime.UtcNow) return c2.Token;
            var audience = _base.GetLeftPart(UriPartial.Authority);
            var meta = _config["Runner:Remote:MetadataUrl"] ?? "http://metadata.google.internal";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{meta}/computeMetadata/v1/instance/service-accounts/default/identity?audience={Uri.EscapeDataString(audience)}&format=full");
            req.Headers.Add("Metadata-Flavor", "Google");
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"Could not get an ID token for the runner from the metadata server ({(int)res.StatusCode}). Set Runner:Remote:Token, or give the VM a service account.");
            var token = (await res.Content.ReadAsStringAsync(ct)).Trim();
            _idToken = (token, DateTime.UtcNow.AddMinutes(45));   // Google ID tokens last one hour
            return token;
        }
        finally { _idTokenGate.Release(); }
    }

    /// <summary>
    /// Sends with retries for a cold or briefly unavailable runner (connection errors, 429, 502-504).
    /// Every call routed here is safe to repeat.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, bool retry = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            var req = build();
            await AuthorizeAsync(req, ct);
            HttpResponseMessage res;
            try { res = await _http.SendAsync(req, completion, ct); }
            catch (HttpRequestException ex) when (retry && attempt < 4)
            {
                _log.LogWarning(ex, "Runner unreachable (attempt {Attempt})", attempt);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                continue;
            }
            // A busy or restarting runner (Cloud Run answers 429 "Rate exceeded" while its only instance is full or coming back):
            // wait up to about a minute in all before giving up.
            if (retry && attempt < 6 && res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                && !res.Headers.Contains("X-Runner-Error"))
            {
                var retryAfter = res.Headers.RetryAfter;
                var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(Math.Min(attempt * attempt * 2, 20));
                res.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 30)), ct);
                continue;
            }
            return res;
        }
    }

    private static async Task Ensure(HttpResponseMessage res, string workspace, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode == HttpStatusCode.NotFound && body.Contains("workspace_gone")) throw new WorkspaceGoneException(workspace);
        var message = $"Runner returned {(int)res.StatusCode}: {(body.Length > 300 ? body[..300] : body)}";
        if (!res.Headers.Contains("X-Runner-Error") && res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            throw new RunnerUnavailableException(res.StatusCode, message);
        throw new InvalidOperationException(message);
    }

    private async Task<T> CallAsync<T>(HttpMethod method, string path, object? body, string workspace, CancellationToken ct)
    {
        using var res = await SendAsync(() => new HttpRequestMessage(method, U(path)) { Content = body is null ? null : JsonContent.Create(body, options: Json) }, ct);
        await Ensure(res, workspace, ct);
        return typeof(T) == typeof(bool) && res.StatusCode == HttpStatusCode.NoContent ? default! : (await res.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private sealed record FilesReply<T>(Dictionary<string, T> Files);
    private sealed record ReadyReply(bool Ready);

    public async Task PrepareAsync(string ws, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var snapshot = files as WorkspaceSnapshot;
        if (snapshot is not null && (snapshot.BinaryFiles.Count > 0 || snapshot.ExecutableFiles.Count > 0))
        {
            var capabilities = await CallAsync<System.Text.Json.Nodes.JsonObject>(HttpMethod.Get, "capabilities", null, "", ct);
            if (capabilities["workspaceFileMetadata"]?.GetValue<bool>() != true)
                throw new RunnerUnavailableException(HttpStatusCode.ServiceUnavailable, "Runner chưa hỗ trợ tập tin nhị phân hoặc quyền thực thi của workspace.");
        }
        await CallAsync<bool>(HttpMethod.Post, W(ws), new { files, binaryFiles = snapshot?.BinaryFiles, executableFiles = snapshot?.ExecutableFiles }, ws, ct);
    }

    public Task<RunnerDiskCapacity> DiskCapacityAsync(CancellationToken ct) =>
        CallAsync<RunnerDiskCapacity>(HttpMethod.Get, "disk", null, "", ct);

    public Task WriteFilesAsync(string ws, IEnumerable<(string Path, string? Content)> files, CancellationToken ct) =>
        CallAsync<bool>(HttpMethod.Put, W(ws) + "/files", new { files = files.Select(f => new RunnerService.FileWrite(f.Path, f.Content)).ToList() }, ws, ct);

    public async Task<Dictionary<string, string?>> ReadFilesAsync(string ws, IEnumerable<string> paths, CancellationToken ct) =>
        (await CallAsync<FilesReply<string?>>(HttpMethod.Post, W(ws) + "/files/read", new { paths = paths.ToList() }, ws, ct)).Files;

    public async Task<Dictionary<string, string>> ListFilesAsync(string ws, string prefix, string suffix, int max, CancellationToken ct) =>
        (await CallAsync<FilesReply<string>>(HttpMethod.Post, W(ws) + "/files/list", new { prefix, suffix, max }, ws, ct)).Files;

    public async Task<ExecResult> ExecAsync(string ws, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct)
    {
        // Not retried: a command is not safe to run twice.
        using var res = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, U(W(ws) + "/exec")) { Content = JsonContent.Create(new { command, config = rc }, options: Json) },
            ct, HttpCompletionOption.ResponseHeadersRead, retry: false);
        await Ensure(res, ws, ct);
        ExecResult? result = null;
        await foreach (var line in Lines(res, ct))
        {
            if (line.TryGetProperty("result", out var r)) result = r.Deserialize<ExecResult>(Json);
            else onOutput?.Invoke(line.GetProperty("stream").GetString()!, line.GetProperty("text").GetString() ?? "");
        }
        return result ?? throw new InvalidOperationException("Runner closed the command stream without a result.");
    }

    private static async IAsyncEnumerable<JsonElement> Lines(HttpResponseMessage res, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            yield return doc.RootElement.Clone();
        }
    }

    public async Task StartAppAsync(string ws, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct)
    {
        await StopStreamAsync(ws);
        var cts = new CancellationTokenSource();
        var res = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, U(W(ws) + "/app")) { Content = JsonContent.Create(new { config = rc }, options: Json) },
            ct, HttpCompletionOption.ResponseHeadersRead, retry: false);
        try { await Ensure(res, ws, ct); }
        catch { res.Dispose(); cts.Dispose(); throw; }
        var lines = Lines(res, cts.Token).GetAsyncEnumerator(cts.Token);
        // The first line confirms the app process started; the rest of the stream is its output.
        if (!await lines.MoveNextAsync() || !lines.Current.TryGetProperty("started", out _))
        {
            await lines.DisposeAsync(); res.Dispose(); cts.Dispose();
            throw new InvalidOperationException("Runner did not start the app.");
        }
        _apps[ws] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                while (await lines.MoveNextAsync())
                    if (lines.Current.TryGetProperty("stream", out var s)) onOutput(s.GetString()!, lines.Current.GetProperty("text").GetString() ?? "");
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException) { }
            finally
            {
                await lines.DisposeAsync();
                res.Dispose();
                if (_apps.TryGetValue(ws, out var current) && current == cts) _apps.TryRemove(ws, out _);
            }
        }, CancellationToken.None);
    }

    /// <summary>What the runner reports in its capabilities: workspaces apart, other workspaces' processes hidden.</summary>
    public async Task<bool> IsolatedAsync(string workspace, CancellationToken ct)
    {
        try
        {
            using var capability = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, U("capabilities")), ct, retry: true);
            if (!capability.IsSuccessStatusCode) return false;
            var body = await capability.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(ct);
            return body?["isolation"]?.GetValue<string>() == "linux" && body["agentCommands"]?.GetValue<bool>() == true;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    public async Task WaitHealthyAsync(CancellationToken ct)
    {
        // Docker may briefly serve the previous container while the VM boot script pulls the replacement.
        var isolationGrace = TimeSpan.FromSeconds(90);
        long? firstWithoutIsolation = null;
        while (true)
        {
            try
            {
                using var res = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "/healthz")), ct, retry: false);
                if (res.IsSuccessStatusCode)
                {
                    using var capability = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, U("capabilities")), ct, retry: false);
                    await Ensure(capability, "", ct);
                    var body = await capability.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(ct);
                    if (body?["isolation"]?.GetValue<string>() == "linux") return;
                    firstWithoutIsolation ??= System.Diagnostics.Stopwatch.GetTimestamp();
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(firstWithoutIsolation.Value) >= isolationGrace)
                        throw new InvalidOperationException("Runner VM must use Linux network isolation.");
                }
            }
            catch (HttpRequestException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private Task StopStreamAsync(string ws)
    {
        if (_apps.TryRemove(ws, out var cts)) { cts.Cancel(); cts.Dispose(); }
        return Task.CompletedTask;
    }

    public async Task StopAppAsync(string ws, CancellationToken ct)
    {
        await StopStreamAsync(ws);
        using var res = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, U(W(ws) + "/app")), ct);
        if (res.StatusCode != HttpStatusCode.NotFound) await Ensure(res, ws, ct);
    }

    public async Task<bool> WaitReadyAsync(string ws, string path, TimeSpan timeout, CancellationToken ct) =>
        (await CallAsync<ReadyReply>(HttpMethod.Post, W(ws) + "/ready", new { path, timeoutMs = (int)timeout.TotalMilliseconds }, ws, ct)).Ready;

    public async Task<HttpResponseMessage> SendToAppAsync(string ws, HttpRequestMessage request, CancellationToken ct)
    {
        var target = request.RequestUri!.OriginalString.TrimStart('/');
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        var res = await SendAsync(() =>
        {
            var m = new HttpRequestMessage(request.Method, U(W(ws) + "/app-http/" + target));
            if (body is not null)
            {
                m.Content = new ByteArrayContent(body);
                foreach (var h in request.Content!.Headers) m.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
            foreach (var h in request.Headers) m.Headers.TryAddWithoutValidation(h.Key, h.Value);
            return m;
        }, ct, retry: request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
        if (res.Headers.Contains("X-Runner-Error"))
        {
            try { await Ensure(res, ws, ct); }
            finally { res.Dispose(); }
        }
        return res;
    }

    public Task<BrowserResult> BrowseAsync(string ws, BrowserRequest request, CancellationToken ct) =>
        CallAsync<BrowserResult>(HttpMethod.Post, W(ws) + "/browse", request, ws, ct);

    public async Task DestroyAsync(string ws, CancellationToken ct)
    {
        await StopStreamAsync(ws);
        await CallAsync<bool>(HttpMethod.Delete, W(ws), null, ws, ct);
    }

    private sealed record RestoredReply(bool Restored);

    public async Task<bool> RestoreCacheAsync(string ws, string key, string[] paths, CancellationToken ct) =>
        (await CallAsync<RestoredReply>(HttpMethod.Post, W(ws) + "/cache/restore", new { key, paths }, ws, ct)).Restored;

    public Task SaveCacheAsync(string ws, string key, string[] paths, CancellationToken ct) =>
        CallAsync<bool>(HttpMethod.Post, W(ws) + "/cache/save", new { key, paths }, ws, ct);

    public async Task ResetAsync(CancellationToken ct)
    {
        foreach (var ws in _apps.Keys.ToList()) await StopStreamAsync(ws);
        await CallAsync<bool>(HttpMethod.Delete, "workspaces", null, "", ct);
    }

    public void Dispose()
    {
        foreach (var cts in _apps.Values) { cts.Cancel(); cts.Dispose(); }
        _http.Dispose();
    }
}
