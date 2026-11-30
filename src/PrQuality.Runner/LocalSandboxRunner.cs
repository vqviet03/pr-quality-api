using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PrQuality.Runner;

/// <summary>
/// Runs workspaces on this machine. Isolation uses Linux primitives: a private network namespace (no egress; the app
/// listens on a unix socket), an unprivileged uid per workspace and rlimits. Used by the API itself (single machine)
/// and by the runner service (remote mode).
/// </summary>
public sealed class LocalSandboxRunner(IConfiguration config, ILogger<LocalSandboxRunner> log) : IRunner, IDisposable
{
    public string Id => config["Runner:Id"] ?? $"server:{Environment.MachineName}";
    public string Root => Path.GetFullPath(config["Runner:Root"] ?? Path.Combine(Path.GetTempPath(), "prq-runner"));
    /// <summary>
    /// Runner:Sandbox — <c>linux</c>: own network namespace + per-workspace uid + resource limits (needs CAP_SYS_ADMIN);
    /// <c>linux-uid</c>: per-workspace uid + resource limits, shared network (hosts without namespaces, e.g. Cloud Run);
    /// <c>none</c>: no isolation, dev only. The uid modes need root.
    /// </summary>
    /// <c>auto</c>: <c>linux</c> when this host allows network namespaces, otherwise <c>linux-uid</c>.
    public string Mode => config.GetValue("Runner:Sandbox", "linux")!.ToLowerInvariant() switch
    {
        "auto" => NetNsAvailable.Value ? "linux" : "linux-uid",
        var m => m,
    };
    /// <summary>Isolation actually applied: <c>linux</c>, <c>linux-uid</c> or <c>none</c>.</summary>
    public string Isolation => Sandboxed ? Mode : "none";
    private bool Sandboxed => Mode is "linux" or "linux-uid" && OperatingSystem.IsLinux() && Environment.UserName == "root";
    private static readonly Lazy<bool> NetNsAvailable = new(() =>
    {
        try { using var p = Process.Start(new ProcessStartInfo("unshare", ["-n", "true"]) { RedirectStandardError = true })!; p.WaitForExit(5000); return p.ExitCode == 0; }
        catch { return false; }
    });

    private readonly ConcurrentDictionary<string, Process> _apps = new();
    /// <summary>Last time each workspace was used; the runner service removes workspaces nobody touched for a while.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _touched = new();

    /// <summary>Each workspace gets its own unprivileged uid so sessions cannot read each other's files.</summary>
    private static int UidFor(string id) => 200_000 + (int)(BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0) % 50_000);

    /// <summary>
    /// PATH for sandboxed commands: system directories plus wherever the host's node/npm live
    /// (nvm, setup-node tool cache, /opt/...), since the sandbox starts from an empty environment.
    /// </summary>
    private static readonly string SandboxPath = string.Join(':', new[] { "/usr/local/bin", "/usr/bin", "/bin" }
        .Concat(new[] { "node", "npm" }.Select(FindOnHostPath).Where(d => d is not null).Select(d => d!))
        .Append(Path.GetDirectoryName(Environment.ProcessPath ?? "/usr/bin")!)
        .Distinct());

    private static string? FindOnHostPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(dir => File.Exists(Path.Combine(dir, exe)));

    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "runner-scripts", "scenario.cjs");

    private string Dir(string id) => Path.Combine(Root, Workspaces.Check(id));

    private string Existing(string id)
    {
        var dir = Dir(id);
        if (!Directory.Exists(dir)) throw new WorkspaceGoneException(id);
        _touched[id] = DateTime.UtcNow;
        return dir;
    }

    public void EnsureExists(string id) => Existing(id);

    private static string SocketPath(string dir) => Path.Combine(dir, ".prq", "app.sock");

    private static string FileIn(string dir, string rel) => Path.Combine(dir, Workspaces.SafeRelative(rel));

    public IReadOnlyDictionary<string, DateTime> LastUsed => _touched;

    public async Task PrepareAsync(string id, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        await DestroyAsync(id, ct);
        var dir = Dir(id);
        Directory.CreateDirectory(Path.Combine(dir, ".prq"));
        _touched[id] = DateTime.UtcNow;
        await WriteFilesAsync(id, files.Select(kv => (kv.Key, (string?)kv.Value)), ct);
    }

    public async Task WriteFilesAsync(string id, IEnumerable<(string Path, string? Content)> files, CancellationToken ct)
    {
        var dir = Existing(id);
        foreach (var (rel, content) in files)
        {
            var p = FileIn(dir, rel);
            if (content is null) { if (File.Exists(p)) File.Delete(p); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            await File.WriteAllTextAsync(p, content, ct);
        }
        if (Sandboxed)
        {
            var uid = UidFor(id);
            await Run("chown", ["-R", $"{uid}:{uid}", dir], ct);
            await Run("chmod", ["700", dir], ct);
            await Run("chmod", ["711", Root], ct);
        }
    }

    public async Task<Dictionary<string, string?>> ReadFilesAsync(string id, IEnumerable<string> paths, CancellationToken ct)
    {
        var dir = Existing(id);
        var result = new Dictionary<string, string?>();
        foreach (var rel in paths.Distinct())
        {
            var p = FileIn(dir, rel);
            result[rel] = File.Exists(p) ? await File.ReadAllTextAsync(p, ct) : null;
        }
        return result;
    }

    public async Task<Dictionary<string, string>> ListFilesAsync(string id, string prefix, string suffix, int max, CancellationToken ct)
    {
        var dir = Existing(id);
        var start = prefix.Trim('/') is { Length: > 0 } pre ? FileIn(dir, pre) : dir;
        var result = new Dictionary<string, string>();
        if (!Directory.Exists(start)) return result;
        foreach (var f in Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
            if (rel.StartsWith(".prq/") || rel.StartsWith("node_modules/") || rel.Contains("/node_modules/") || !rel.EndsWith(suffix, StringComparison.Ordinal)) continue;
            if (new FileInfo(f).Length >= Workspaces.MaxListedFileBytes) continue;
            result[rel] = await File.ReadAllTextAsync(f, ct);
            if (result.Count >= max) break;
        }
        return result;
    }

    private static async Task Run(string file, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync(ct);
    }

    private ProcessStartInfo Wrap(string id, string dir, string command, RuntimeConfig rc)
    {
        var psi = new ProcessStartInfo { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        psi.Environment.Clear();
        psi.Environment["PATH"] = SandboxPath;
        psi.Environment["HOME"] = dir;
        psi.Environment["PORT"] = SocketPath(dir);
        psi.Environment["NODE_ENV"] = "test";
        psi.Environment["PRQ_RUNBOX"] = "1";
        if (Sandboxed)
        {
            var isolateNet = Mode == "linux";
            if (isolateNet && !NetNsAvailable.Value)
                throw new InvalidOperationException("Runner:Sandbox=linux needs network namespaces (unshare -n), which this host does not allow. Use Runner:Sandbox=linux-uid.");
            psi.FileName = isolateNet ? "unshare" : "setpriv";
            if (isolateNet) psi.ArgumentList.Add("-n");
            foreach (var a in new[] { "setpriv", $"--reuid={UidFor(id)}", $"--regid={UidFor(id)}", "--clear-groups", "prlimit",
                $"--cpu={rc.CpuSeconds}", $"--as={(long)rc.MemoryMb * 1024 * 1024 * 4}", "--nproc=256", "--fsize=67108864", "--", "bash", "-c", command }.Skip(isolateNet ? 0 : 1))
                psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = "bash";
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command);
        }
        return psi;
    }

    public async Task<ExecResult> ExecAsync(string id, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct)
    {
        var dir = Existing(id);
        var sw = Stopwatch.StartNew();
        using var p = new Process { StartInfo = Wrap(id, dir, command, rc) };
        var stdout = new StringBuilder(); var stderr = new StringBuilder();
        const int cap = 64 * 1024;
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; if (stdout.Length < cap) stdout.AppendLine(e.Data); onOutput?.Invoke("stdout", e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is null) return; if (stderr.Length < cap) stderr.AppendLine(e.Data); onOutput?.Invoke("stderr", e.Data); };
        p.Start(); p.StandardInput.Close();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(rc.CommandTimeoutSeconds));
        var timedOut = false;
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { timedOut = true; try { p.Kill(true); } catch { } await p.WaitForExitAsync(CancellationToken.None); }
        p.WaitForExit();
        return new ExecResult(timedOut ? 124 : p.ExitCode, timedOut, stdout.ToString(), stderr.ToString(), sw.ElapsedMilliseconds);
    }

    public async Task StartAppAsync(string id, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct)
    {
        var dir = Existing(id);
        await StopAppAsync(id, ct);
        var sock = SocketPath(dir);
        if (File.Exists(sock)) File.Delete(sock);
        var p = new Process { StartInfo = Wrap(id, dir, rc.StartCommand, rc), EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput("stdout", e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput("stderr", e.Data); };
        p.Start(); p.StandardInput.Close();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        _apps[id] = p;
        log.LogInformation("Started app pid {Pid} in {Ws}", p.Id, id);
    }

    public bool IsAppRunning(string id) => _apps.TryGetValue(id, out var p) && !p.HasExited;

    /// <summary>Completes when the workspace's current app exits (immediately when none runs).</summary>
    public Task WaitAppExitAsync(string id, CancellationToken ct) =>
        _apps.TryGetValue(id, out var p) ? p.WaitForExitAsync(ct) : Task.CompletedTask;

    public async Task StopAppAsync(string id, CancellationToken ct)
    {
        if (!_apps.TryRemove(id, out var p)) return;
        try { if (!p.HasExited) { p.Kill(true); await p.WaitForExitAsync(ct); } }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { p.Dispose(); }
    }

    private static HttpClient AppClient(string dir)
    {
        var sock = SocketPath(dir);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await s.ConnectAsync(new UnixDomainSocketEndPoint(sock), token);
                return new NetworkStream(s, true);
            },
            AllowAutoRedirect = false,
        };
        return new HttpClient(handler) { BaseAddress = new Uri("http://app.runbox/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<bool> WaitReadyAsync(string id, string path, TimeSpan timeout, CancellationToken ct)
    {
        var dir = Existing(id);
        var until = DateTime.UtcNow + timeout;
        using var client = AppClient(dir);
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            try { using var res = await client.GetAsync(path.TrimStart('/'), ct); if ((int)res.StatusCode < 500) return true; }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            await Task.Delay(200, ct);
        }
        return false;
    }

    public async Task<HttpResponseMessage> SendToAppAsync(string id, HttpRequestMessage request, CancellationToken ct)
    {
        var dir = Existing(id);
        using var client = AppClient(dir);
        request.RequestUri = new Uri(request.RequestUri!.OriginalString.TrimStart('/'), UriKind.Relative);
        // Buffered, so the response outlives the per-call client.
        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    public async Task<BrowserResult> BrowseAsync(string id, BrowserRequest req, CancellationToken ct)
    {
        var dir = Existing(id);
        var outDir = Path.Combine(dir, ".prq", "out", Guid.NewGuid().ToString("N"));
        var conf = new { socket = SocketPath(dir), route = req.Route, viewport = req.Viewport, steps = (object?)req.Steps ?? Array.Empty<object>(), outDir, trace = req.Trace };
        var confPath = Path.Combine(dir, ".prq", $"scenario-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(confPath, JsonSerializer.Serialize(conf), ct);
        try
        {
            var output = await RunNodeAsync(confPath, ct);
            var line = output.Split('\n').LastOrDefault(l => l.StartsWith("PRQ_RESULT ")) ?? "PRQ_RESULT {\"status\":\"error\",\"steps\":[{\"name\":\"runner\",\"status\":\"error\",\"error\":\"no result\"}],\"console\":[]}";
            var result = JsonDocument.Parse(line["PRQ_RESULT ".Length..]).RootElement.Clone();
            var shot = result.TryGetProperty("screenshot", out var s) && s.GetString() is { } sp && File.Exists(sp) ? await File.ReadAllBytesAsync(sp, ct) : null;
            var trace = result.TryGetProperty("trace", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { } tp && File.Exists(tp) ? await File.ReadAllBytesAsync(tp, ct) : null;
            return new BrowserResult(result, shot, trace);
        }
        finally
        {
            try { File.Delete(confPath); if (Directory.Exists(outDir)) Directory.Delete(outDir, true); } catch (IOException) { }
        }
    }

    private static async Task<string> RunNodeAsync(string confPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(ScriptPath); psi.ArgumentList.Add(confPath);
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        _ = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try { await p.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { p.Kill(true); throw; }
        return await outTask;
    }

    public async Task DestroyAsync(string id, CancellationToken ct)
    {
        await StopAppAsync(id, ct);
        _touched.TryRemove(id, out _);
        var dir = Dir(id);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) { log.LogWarning(ex, "Cleanup failed for {Ws}", id); }
    }

    public async Task ResetAsync(CancellationToken ct)
    {
        foreach (var id in _apps.Keys.ToList()) await StopAppAsync(id, ct);
        if (!Directory.Exists(Root)) return;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            try { await DestroyAsync(Path.GetFileName(dir), ct); }
            catch (ArgumentException) { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }

    public void Dispose()
    {
        foreach (var p in _apps.Values) { try { if (!p.HasExited) p.Kill(true); } catch { } p.Dispose(); }
        _apps.Clear();
    }
}
