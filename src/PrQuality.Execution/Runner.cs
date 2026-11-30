using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace PrQuality.Execution;

/// <summary>Non-secret runtime settings from the repo's runner profile.</summary>
public sealed class RuntimeConfig
{
    public string StartCommand { get; set; } = "node server.js";
    public string? BuildCommand { get; set; }
    public string ReadinessPath { get; set; } = "/health";
    public string[] HotReloadGlobs { get; set; } = ["public/**"];
    public string DefaultRoute { get; set; } = "/";
    public string[] Routes { get; set; } = ["/"];
    public int[][] Viewports { get; set; } = [[1280, 800], [390, 844]];
    public int CpuSeconds { get; set; } = 120;
    public int MemoryMb { get; set; } = 768;
    public int CommandTimeoutSeconds { get; set; } = 30;
    public bool AllowWriteResend { get; set; } = true;
    public string Network { get; set; } = "none";
    public string[] Fixtures { get; set; } = [];
}

public sealed record ExecResult(int ExitCode, bool TimedOut, string Stdout, string Stderr, long DurationMs);

/// <summary>
/// Runner contract (v1). The server runner below isolates with Linux primitives: a private network namespace
/// (no egress; the app listens on a unix socket), an unprivileged uid and rlimits. Local or enterprise runners
/// implement the same contract.
/// </summary>
public interface IRunner
{
    string Id { get; }
    Task<string> PrepareAsync(string workspaceId, IReadOnlyDictionary<string, string> files, CancellationToken ct);
    Task WriteFilesAsync(string workspace, IEnumerable<(string Path, string? Content)> files, CancellationToken ct);
    Task<ExecResult> ExecAsync(string workspace, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct);
    Task<Process> StartAppAsync(string workspace, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct);
    Task<bool> WaitReadyAsync(string workspace, string path, TimeSpan timeout, CancellationToken ct);
    string SocketPath(string workspace);
    HttpClient AppClient(string workspace);
    void Destroy(string workspace);
}

public sealed class LocalSandboxRunner(IConfiguration config, ILogger<LocalSandboxRunner> log) : IRunner
{
    public string Id => config["Runner:Id"] ?? $"server:{Environment.MachineName}";
    private string Root => Path.GetFullPath(config["Runner:Root"] ?? Path.Combine(Path.GetTempPath(), "prq-runner"));
    /// <summary>
    /// Runner:Sandbox — <c>linux</c>: own network namespace + per-workspace uid + resource limits (needs CAP_SYS_ADMIN);
    /// <c>linux-uid</c>: per-workspace uid + resource limits, shared network (hosts without namespaces, e.g. Cloud Run);
    /// <c>none</c>: no isolation, dev only. The uid modes need root.
    /// </summary>
    private string Mode => config.GetValue("Runner:Sandbox", "linux")!.ToLowerInvariant();
    private bool Sandboxed => Mode is "linux" or "linux-uid" && OperatingSystem.IsLinux() && Environment.UserName == "root";
    private static readonly Lazy<bool> NetNsAvailable = new(() =>
    {
        try { using var p = Process.Start(new ProcessStartInfo("unshare", ["-n", "true"]) { RedirectStandardError = true })!; p.WaitForExit(5000); return p.ExitCode == 0; }
        catch { return false; }
    });
    /// <summary>Each workspace gets its own unprivileged uid so sessions cannot read each other's files.</summary>
    private static int UidFor(string ws) => 200_000 + (int)(BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(ws))), 0) % 50_000);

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

    public string SocketPath(string ws) => Path.Combine(ws, ".prq", "app.sock");

    private string Safe(string ws, string rel)
    {
        var full = Path.GetFullPath(Path.Combine(ws, rel));
        if (!full.StartsWith(ws + Path.DirectorySeparatorChar)) throw new InvalidOperationException($"Path escapes workspace: {rel}");
        return full;
    }

    public async Task<string> PrepareAsync(string workspaceId, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var ws = Path.Combine(Root, workspaceId);
        if (Directory.Exists(ws)) Directory.Delete(ws, true);
        Directory.CreateDirectory(Path.Combine(ws, ".prq"));
        await WriteFilesAsync(ws, files.Select(kv => (kv.Key, (string?)kv.Value)), ct);
        return ws;
    }

    public async Task WriteFilesAsync(string ws, IEnumerable<(string Path, string? Content)> files, CancellationToken ct)
    {
        foreach (var (rel, content) in files)
        {
            var p = Safe(ws, rel);
            if (content is null) { if (File.Exists(p)) File.Delete(p); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            await File.WriteAllTextAsync(p, content, ct);
        }
        if (Sandboxed)
        {
            var uid = UidFor(ws);
            await Run("chown", ["-R", $"{uid}:{uid}", ws], ct);
            await Run("chmod", ["700", ws], ct);
            await Run("chmod", ["711", Root], ct);
        }
    }

    private static async Task Run(string file, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync(ct);
    }

    private ProcessStartInfo Wrap(string ws, string command, RuntimeConfig rc)
    {
        var psi = new ProcessStartInfo { WorkingDirectory = ws, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        psi.Environment.Clear();
        psi.Environment["PATH"] = SandboxPath;
        psi.Environment["HOME"] = ws;
        psi.Environment["PORT"] = SocketPath(ws);
        psi.Environment["NODE_ENV"] = "test";
        psi.Environment["PRQ_RUNBOX"] = "1";
        if (Sandboxed)
        {
            var isolateNet = Mode == "linux";
            if (isolateNet && !NetNsAvailable.Value)
                throw new InvalidOperationException("Runner:Sandbox=linux needs network namespaces (unshare -n), which this host does not allow. Use Runner:Sandbox=linux-uid.");
            psi.FileName = isolateNet ? "unshare" : "setpriv";
            if (isolateNet) psi.ArgumentList.Add("-n");
            foreach (var a in new[] { "setpriv", $"--reuid={UidFor(ws)}", $"--regid={UidFor(ws)}", "--clear-groups", "prlimit",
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

    public async Task<ExecResult> ExecAsync(string ws, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var p = new Process { StartInfo = Wrap(ws, command, rc) };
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

    public Task<Process> StartAppAsync(string ws, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct)
    {
        var sock = SocketPath(ws);
        if (File.Exists(sock)) File.Delete(sock);
        var psi = Wrap(ws, rc.StartCommand, rc);
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput("stdout", e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput("stderr", e.Data); };
        p.Start(); p.StandardInput.Close();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        log.LogInformation("Started app pid {Pid} in {Ws}", p.Id, ws);
        return Task.FromResult(p);
    }

    public HttpClient AppClient(string ws)
    {
        var sock = SocketPath(ws);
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

    public async Task<bool> WaitReadyAsync(string ws, string path, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        using var client = AppClient(ws);
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            try { using var res = await client.GetAsync(path.TrimStart('/'), ct); if ((int)res.StatusCode < 500) return true; }
            catch (Exception) { }
            await Task.Delay(200, ct);
        }
        return false;
    }

    public void Destroy(string ws)
    {
        try { if (Directory.Exists(ws) && ws.StartsWith(Root)) Directory.Delete(ws, true); }
        catch (Exception ex) { log.LogWarning(ex, "Cleanup failed for {Ws}", ws); }
    }
}

public static class RuntimeConfigExtensions
{
    public static RuntimeConfig With(this RuntimeConfig rc, Action<RuntimeConfig> f) { var c = (RuntimeConfig)rc.MemberwiseCloneHack(); f(c); return c; }
    private static object MemberwiseCloneHack(this RuntimeConfig rc) => PrQuality.Shared.Json.Deserialize(PrQuality.Shared.Json.Serialize(rc), new RuntimeConfig());
}
