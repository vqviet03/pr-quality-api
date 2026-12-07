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
public sealed partial class LocalSandboxRunner(IConfiguration config, ILogger<LocalSandboxRunner> log) : IRunner, IDisposable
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
    public string Isolation => Sandboxed && (Mode != "linux" || NetNsAvailable.Value) ? Mode : "none";
    /// <summary>Agents may run their own commands only where other workspaces' processes are hidden too.</summary>
    public bool Isolated => Isolation == "linux" && PrivateProcAvailable.Value;
    public Task<bool> IsolatedAsync(string workspace, CancellationToken ct) => Task.FromResult(Isolated);
    private static readonly Lazy<bool> PrivateProcAvailable = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("unshare", ["-n", "-m", "--propagation", "private", "bash", "-c", PrivateProc]) { RedirectStandardError = true })!;
            if (p.WaitForExit(5000)) return p.ExitCode == 0;
            p.Kill(entireProcessTree: true);
            return false;
        }
        catch { return false; }
    });
    private bool Sandboxed => Mode is "linux" or "linux-uid" && OperatingSystem.IsLinux() && Environment.UserName == "root";
    private static readonly Lazy<bool> NetNsAvailable = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("unshare", ["-n", "ip", "link", "set", "lo", "up"]) { RedirectStandardError = true })!;
            if (p.WaitForExit(5000)) return p.ExitCode == 0;
            p.Kill(entireProcessTree: true);
            return false;
        }
        catch { return false; }
    });

    private readonly ConcurrentDictionary<string, Process> _apps = new();
    /// <summary>Last time each workspace was used; the runner service removes workspaces nobody touched for a while.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _touched = new();

    /// <summary>Each workspace gets its own unprivileged uid so sessions cannot read each other's files.</summary>
    /// <summary>Mounts a /proc that lists only the calling user's processes (each workspace runs as its own user).</summary>
    private const string PrivateProc = "{ mount -t proc -o hidepid=invisible proc /proc 2>/dev/null || mount -t proc -o hidepid=2 proc /proc; }";

    private static int UidFor(string id) => 200_000 + (int)(BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0) % 50_000);

    /// <summary>
    /// PATH for sandboxed commands: system directories plus wherever the host's node/npm live
    /// (nvm, setup-node tool cache, /opt/...), since the sandbox starts from an empty environment.
    /// </summary>
    private static readonly string SandboxPath = string.Join(':', new[] { "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin" }
        .Concat(new[] { "node", "npm" }.Select(FindOnHostPath).Where(d => d is not null).Select(d => d!))
        .Append(Path.GetDirectoryName(Environment.ProcessPath ?? "/usr/bin")!)
        .Distinct());

    private static string? FindOnHostPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(dir => File.Exists(Path.Combine(dir, exe)));

    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "runner-scripts", "scenario.cjs");
    private static string RunnerScript(string name) => Path.Combine(AppContext.BaseDirectory, "runner-scripts", name);

    /// <summary>TCP ports inside the sandbox: the app on an even port, the mock server on the next one.</summary>
    public static int AppPort(string id) => 20_000 + (int)(BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("port:" + id)), 0) % 4_000) * 2;
    public static int MockPort(string id) => AppPort(id) + 1;
    private static int BackendPort(string id) => AppPort(id) + 10_000;
    private static int DatabasePort(string id) => AppPort(id) + 20_000;
    private static string LocalData(string dir) => Path.Combine(dir, ".runbox", "local-data");

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex EnvName();
    private static readonly HashSet<string> ReservedEnv = new(StringComparer.OrdinalIgnoreCase) { "PATH", "HOME", "PORT", "PRQ_RUNBOX", "LD_PRELOAD", "LD_LIBRARY_PATH" };

    private static readonly (string, string)[] NpmDefaults =
    [
        ("npm_config_audit", "false"), ("npm_config_fund", "false"), ("npm_config_update_notifier", "false"), ("npm_config_progress", "false"),
        ("npm_config_prefer_offline", "true"), ("npm_config_maxsockets", "8"), ("npm_config_fetch_retries", "5"), ("npm_config_fetch_retry_mintimeout", "2000"),
    ];

    private string CacheRoot => Path.Combine(Root, ".cache");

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

    private string StateDirectory(string id) => Path.Combine(Root, ".runner-state", Workspaces.Check(id));

    private static string FileIn(string dir, string rel)
    {
        var path = dir;
        foreach (var segment in Workspaces.SafeRelative(rel).Split('/'))
        {
            path = Path.Combine(path, segment);
            if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
                throw new ArgumentException($"Workspace path crosses a symlink: {rel}");
        }
        return path;
    }

    private static Stream? OpenWorkspaceFile(string dir, string rel)
    {
        var safe = Workspaces.SafeRelative(rel);
        if (OperatingSystem.IsLinux()) return WorkspaceFiles.OpenRead(dir, safe);
        var file = FileIn(dir, safe);
        return File.Exists(file) ? File.OpenRead(file) : null;
    }

    public IReadOnlyDictionary<string, DateTime> LastUsed => _touched;

    public RunnerDiskCapacity DiskCapacity()
    {
        var root = Path.TrimEndingDirectorySeparator(Root);
        var disk = DriveInfo.GetDrives().Where(d => d.IsReady &&
            (root == d.RootDirectory.FullName || root.StartsWith(Path.EndsInDirectorySeparator(d.RootDirectory.FullName)
                ? d.RootDirectory.FullName : d.RootDirectory.FullName + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            .OrderByDescending(d => d.RootDirectory.FullName.Length).First();
        return new RunnerDiskCapacity(disk.TotalSize, disk.AvailableFreeSpace);
    }

    public async Task PrepareAsync(string id, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        await DestroyAsync(id, ct);
        var dir = Dir(id);
        Directory.CreateDirectory(Path.Combine(dir, ".prq"));
        _touched[id] = DateTime.UtcNow;
        if (files is WorkspaceSnapshot snapshot)
        {
            foreach (var (path, bytes) in snapshot.BinaryFiles)
            {
                var safe = Workspaces.SafeRelative(path);
                if (files.ContainsKey(path)) throw new ArgumentException($"Duplicate workspace file: {safe}");
                if (OperatingSystem.IsLinux()) await WorkspaceFiles.WriteBytesAsync(dir, safe, bytes, ct);
                else
                {
                    var target = FileIn(dir, safe);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await File.WriteAllBytesAsync(target, bytes, ct);
                }
            }
        }
        await WriteFilesAsync(id, files.Select(kv => (kv.Key, (string?)kv.Value)), ct);
        if (OperatingSystem.IsLinux() && files is WorkspaceSnapshot executable)
            foreach (var path in executable.ExecutableFiles)
            {
                if (!files.ContainsKey(path) && !executable.BinaryFiles.ContainsKey(path))
                    throw new ArgumentException("Executable path is missing from the workspace.");
                WorkspaceFiles.SetExecutable(dir, Workspaces.SafeRelative(path));
            }
    }

    public async Task WriteFilesAsync(string id, IEnumerable<(string Path, string? Content)> files, CancellationToken ct)
    {
        var dir = Existing(id);
        foreach (var (rel, content) in files)
        {
            var safe = Workspaces.SafeRelative(rel);
            if (OperatingSystem.IsLinux())
            {
                await WorkspaceFiles.WriteAsync(dir, safe, content, ct);
                continue;
            }
            var p = FileIn(dir, safe);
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
            using var contents = OpenWorkspaceFile(dir, rel);
            using var reader = contents is null ? null : new StreamReader(contents);
            result[rel] = reader is null ? null : await reader.ReadToEndAsync(ct);
        }
        return result;
    }

    public async Task<Dictionary<string, string>> ListFilesAsync(string id, string prefix, string suffix, int max, CancellationToken ct)
    {
        var dir = Existing(id);
        var start = prefix.Trim('/') is { Length: > 0 } pre ? FileIn(dir, pre) : dir;
        var result = new Dictionary<string, string>();
        if (!Directory.Exists(start)) return result;
        foreach (var f in Directory.EnumerateFiles(start, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
            if (rel.StartsWith(".prq/") || rel.StartsWith("node_modules/") || rel.Contains("/node_modules/") || !rel.EndsWith(suffix, StringComparison.Ordinal)) continue;
            using var contents = OpenWorkspaceFile(dir, rel);
            if (contents is null || contents.Length >= Workspaces.MaxListedFileBytes) continue;
            using var reader = new StreamReader(contents);
            result[rel] = await reader.ReadToEndAsync(ct);
            if (result.Count >= max) break;
        }
        return result;
    }

    private static async Task Run(string file, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        await stdout;
        var error = await stderr;
        if (p.ExitCode != 0) throw new IOException($"{file} exited with code {p.ExitCode}: {error.Trim()}");
    }

    private ProcessStartInfo Wrap(string id, string dir, string command, RuntimeConfig rc, bool startApp = false)
    {
        var psi = new ProcessStartInfo { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        psi.Environment.Clear();
        psi.Environment["PATH"] = SandboxPath;
        psi.Environment["HOME"] = dir;
        psi.Environment["NODE_ENV"] = "test";
        // npm defaults for a small, shared machine (the profile's own environment below may override them): no audit, funding or
        // update checks (network calls and memory for nothing), fewer parallel sockets (less memory, fewer dropped connections),
        // and more retries for a registry that resets a connection.
        foreach (var (k, v) in NpmDefaults) psi.Environment[k] = v;
        // Profile environment first, so the runner's own variables below always win.
        var tcp = rc.Listen == "tcp";
        foreach (var (k, v) in rc.Env.Concat(rc.ResolvedSecrets))
            if (EnvName().IsMatch(k) && !ReservedEnv.Contains(k))
                psi.Environment[k] = v.Replace("{{port}}", AppPort(id).ToString()).Replace("{{app}}", $"http://127.0.0.1:{AppPort(id)}").Replace("{{mock}}", $"http://127.0.0.1:{MockPort(id)}")
                    .Replace("{{backend}}", $"http://127.0.0.1:{BackendPort(id)}").Replace("{{backendPath}}", "/__runbox_backend")
                    .Replace("{{databaseUrl}}", $"postgresql://runbox@127.0.0.1:{DatabasePort(id)}/runbox")
                    .Replace("{{databasePath}}", Path.Combine(LocalData(dir), "app.sqlite"));
        psi.Environment["PORT"] = tcp ? AppPort(id).ToString() : SocketPath(dir);
        if (tcp) psi.Environment["HOST"] = "127.0.0.1";
        psi.Environment["PRQ_RUNBOX"] = "1";
        psi.Environment["PRQ_MOCK_URL"] = $"http://127.0.0.1:{MockPort(id)}";
        psi.Environment["PRQ_APP_SOCKET"] = SocketPath(dir); // the app, from any command: curl --unix-socket "$PRQ_APP_SOCKET" http://localhost/
        if (rc.WorkDir is { Length: > 0 } wd && !startApp)
            command = $"cd -- '{Workspaces.SafeRelative(wd).Replace("'", "")}' && {command}";
        if (Sandboxed)
        {
            // Installing and building need the registry; everything else (the app, the terminal, scenarios) stays off the network.
            var isolateNet = Mode == "linux" && !(rc.InstallNetwork && !startApp);
            if (isolateNet && !NetNsAvailable.Value)
                throw new InvalidOperationException("Runner:Sandbox=linux needs network namespaces (unshare -n), which this host does not allow. The runner could not bring up loopback in a private network namespace.");
            psi.FileName = isolateNet ? "unshare" : "setpriv";
            // A new network namespace starts with loopback down: bring it up (as root, before dropping privileges) so
            // TCP apps and the mock server can use 127.0.0.1 inside the sandbox. Nothing outside is reachable.
            // Its own mount namespace too, with a /proc that shows only this workspace's processes (hidepid): a command never sees
            // what other workspaces run, their arguments or their files.
            // Where the host does not allow it (e.g. a container under Docker's default AppArmor profile), commands run as before
            // and agents get no commands of their own (Isolated is false).
            if (isolateNet) foreach (var a in (PrivateProcAvailable.Value
                ? new[] { "-n", "-m", "--propagation", "private", "bash", "-c", "ip link set lo up && " + PrivateProc + " && exec \"$@\"", "_" }
                : new[] { "-n", "bash", "-c", "ip link set lo up && exec \"$@\"", "_" })) psi.ArgumentList.Add(a);
            // No address-space limit: V8 and WebAssembly (fetch, esbuild, SWC) reserve far more virtual memory than they use.
            // Memory is bounded by the container; CPU time by the limit below (generous for installs and hour-long dev servers).
            var cpu = startApp ? Math.Max(rc.CpuSeconds, 7200) : Math.Max(rc.CpuSeconds, rc.CommandTimeoutSeconds * 2);
            foreach (var a in new[] { "setpriv", $"--reuid={UidFor(id)}", $"--regid={UidFor(id)}", "--clear-groups",
                "--bounding-set=-all", "--inh-caps=-all", "--ambient-caps=-all", "--no-new-privs", "prlimit",
                $"--cpu={cpu}", "--nproc=512", "--fsize=536870912", "--", "bash", "-c", command }.Skip(isolateNet ? 0 : 1))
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
        // Start script: the mock server (when mocks exist), the socket→TCP bridge for TCP apps, then the app itself.
        var prq = StateDirectory(id);
        Directory.CreateDirectory(prq);
        var scripts = new[] { "bridge.cjs", "mock-server.cjs", "local-stack.sh" };
        foreach (var f in scripts) File.Copy(RunnerScript(f), Path.Combine(prq, f), true);
        var script = new StringBuilder("#!/bin/bash\n");
        if (rc.LocalStack is { } stack)
        {
            if (Mode == "linux-uid") throw new InvalidOperationException("Local backend and database require the runner's Linux network isolation.");
            script.AppendLine($"source {ShellQuote(Path.Combine(prq, "local-stack.sh"))} {ShellQuote(LocalData(dir))} {DatabasePort(id)} {BackendPort(id)} || exit $?");
            if (stack.Database == "postgres") script.AppendLine("start_postgres || exit $?");
            if (stack.Database == "sqlite") script.AppendLine("start_sqlite || exit $?");
        }
        if (File.Exists(Path.Combine(dir, ".runbox", "mocks.json"))) script.Append($"node {ShellQuote(Path.Combine(prq, "mock-server.cjs"))} {MockPort(id)} &\n");
        if (rc.Listen == "tcp") script.Append($"node {ShellQuote(Path.Combine(prq, "bridge.cjs"))} {ShellQuote(sock)} {AppPort(id)}{(rc.LocalStack?.BackendCommand is { Length: > 0 } ? $" {BackendPort(id)}" : "")} &\n");
        if (rc.WorkDir is { Length: > 0 } wd) script.Append($"cd -- '{Workspaces.SafeRelative(wd).Replace("'", "")}' || exit 2\n");
        if (rc.LocalStack is { } local)
        {
            if (local.MigrateCommand is { Length: > 0 } migrate) script.AppendLine($"run_setup migration {ShellQuote(migrate)} || exit $?");
            if (local.SeedCommand is { Length: > 0 } seed) script.AppendLine($"run_setup seed {ShellQuote(seed)} || exit $?");
            if (local.BackendCommand is { Length: > 0 } backend) script.AppendLine($"start_backend {ShellQuote(backend)} || exit $?");
        }
        script.Append(rc.StartCommand).Append('\n');
        await File.WriteAllTextAsync(Path.Combine(prq, "start.sh"), script.ToString(), ct);
        if (OperatingSystem.IsLinux() && Sandboxed)
        {
            const UnixFileMode traverse = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(Path.GetDirectoryName(prq)!, traverse);
            File.SetUnixFileMode(prq, traverse);
            foreach (var file in scripts.Append("start.sh"))
                File.SetUnixFileMode(Path.Combine(prq, file), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }
        var p = new Process { StartInfo = Wrap(id, dir, $"bash {ShellQuote(Path.Combine(prq, "start.sh"))}", rc, startApp: true), EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput("stdout", e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutput("stderr", e.Data); };
        p.Start(); p.StandardInput.Close();
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        _apps[id] = p;
        log.LogInformation("Started app pid {Pid} in {Ws}", p.Id, id);
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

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
                try
                {
                    await s.ConnectAsync(new UnixDomainSocketEndPoint(sock), token);
                    return new NetworkStream(s, true);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            },
            AllowAutoRedirect = false,
            UseProxy = false, // all traffic for this client goes to the workspace's Unix socket
        };
        // The app is asked for as localhost, the name every dev server accepts (Vite answers 403 to an unknown host name).
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<bool> WaitReadyAsync(string id, string path, TimeSpan timeout, CancellationToken ct)
    {
        var dir = Existing(id);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        using var client = AppClient(dir);
        try
        {
            while (!budget.IsCancellationRequested)
            {
                if (!IsAppRunning(id)) return false;
                try
                {
                    var target = new Uri(client.BaseAddress!, path.TrimStart('/'));
                    var visited = new HashSet<Uri>();
                    while (visited.Count < 5 && visited.Add(target))
                    {
                        using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                        if (response.IsSuccessStatusCode) return true;
                        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location ||
                            !Uri.TryCreate(target, location, out var next) || next.GetLeftPart(UriPartial.Authority) != client.BaseAddress!.GetLeftPart(UriPartial.Authority))
                            break;
                        target = next;
                    }
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!budget.IsCancellationRequested) { }
                await Task.Delay(200, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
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
        var prq = StateDirectory(id);
        Directory.CreateDirectory(prq);
        var outDir = Path.Combine(prq, "out", Guid.NewGuid().ToString("N"));
        var mocks = new List<MockDef>();
        if (req.UseMocks)
        {
            using var mockData = OpenWorkspaceFile(dir, ".runbox/mocks.json");
            if (mockData is { Length: > 0 and <= 2 * 1024 * 1024 })
                mocks = await JsonSerializer.DeserializeAsync<List<MockDef>>(mockData, RunnerService.Json, ct) ?? [];
        }
        var conf = new { socket = SocketPath(dir), route = req.Route, viewport = req.Viewport, steps = (object?)req.Steps ?? Array.Empty<object>(), outDir, trace = req.Trace, role = req.Role,
            capture = req.Capture, evidence = req.Evidence, mocks, mockOrigin = $"http://127.0.0.1:{MockPort(id)}" };
        var confPath = Path.Combine(prq, $"scenario-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(confPath, JsonSerializer.Serialize(conf, RunnerService.Json), ct);
        try
        {
            var output = await RunNodeAsync(confPath, ct);
            var line = output.Split('\n').LastOrDefault(l => l.StartsWith("PRQ_RESULT ")) ?? "PRQ_RESULT {\"status\":\"error\",\"steps\":[{\"name\":\"runner\",\"status\":\"error\",\"error\":\"no result\"}],\"console\":[]}";
            var result = JsonDocument.Parse(line["PRQ_RESULT ".Length..]).RootElement.Clone();
            async Task<byte[]?> ReadScreenshot(string file)
            {
                var source = new FileInfo(Path.Combine(outDir, file));
                return source.Exists && source.Length is > 0 and <= BrowserResult.MaxScreenshotBytes ? await File.ReadAllBytesAsync(source.FullName, ct) : null;
            }
            var shot = await ReadScreenshot("screenshot.png");
            var later = await ReadScreenshot("screenshot-later.png");
            var detail = await ReadScreenshot("screenshot-detail.png");
            var annotated = await ReadScreenshot("screenshot-annotated.png");
            var videoFile = new FileInfo(Path.Combine(outDir, "video.webm"));
            var video = videoFile.Exists && videoFile.Length is > 0 and <= BrowserResult.MaxVideoBytes ? await File.ReadAllBytesAsync(videoFile.FullName, ct) : null;
            var trace = result.TryGetProperty("trace", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { } tp && File.Exists(tp) ? await File.ReadAllBytesAsync(tp, ct) : null;
            return new BrowserResult(result, shot, trace, later, detail, annotated, video);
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
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!p.HasExited) p.Kill(true);
            if (!ct.IsCancellationRequested) throw new TimeoutException("Trình duyệt đã dùng hết thời gian kiểm thử.");
            throw;
        }
        return await outTask;
    }

    public async Task DestroyAsync(string id, CancellationToken ct)
    {
        await StopAppAsync(id, ct);
        _touched.TryRemove(id, out _);
        var dir = Dir(id);
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            var state = StateDirectory(id);
            if (Directory.Exists(state)) Directory.Delete(state, true);
        }
        catch (Exception ex) { log.LogWarning(ex, "Cleanup failed for {Ws}", id); }
    }

    public async Task<bool> RestoreCacheAsync(string id, string key, string[] paths, CancellationToken ct)
    {
        var dir = Existing(id);
        var src = Path.Combine(CacheRoot, CacheKey(key));
        if (!Directory.Exists(src)) return false;
        foreach (var rel in paths.Select(SafeCachePath))
        {
            var from = Path.Combine(src, rel);
            if (!Directory.Exists(from)) return false;
        }
        foreach (var rel in paths.Select(SafeCachePath))
        {
            var to = FileIn(dir, rel);
            var from = FileIn(src, rel);
            if (OperatingSystem.IsLinux())
            {
                var parts = rel.Split('/');
                using var parent = WorkspaceFiles.OpenDirectory(dir, parts[..^1], true)!;
                using var state = WorkspaceFiles.OpenDirectory(Root, [".runner-state", id], true)!;
                var staged = $"cache-{Guid.NewGuid():N}";
                var retired = staged + "-old";
                var stagedPath = WorkspaceFiles.PathFor(state, staged);
                try
                {
                    await Run("cp", ["-aT", from, stagedPath], ct);
                    WorkspaceFiles.Move(parent, parts[^1], state, retired, allowMissing: true);
                    WorkspaceFiles.Move(state, staged, parent, parts[^1]);
                }
                finally
                {
                    var oldPath = WorkspaceFiles.PathFor(state, retired);
                    if (new DirectoryInfo(oldPath).LinkTarget is not null) File.Delete(oldPath);
                    else if (Directory.Exists(oldPath)) Directory.Delete(oldPath, true);
                    else File.Delete(oldPath);
                    if (Directory.Exists(stagedPath)) Directory.Delete(stagedPath, true);
                }
            }
            else
            {
                if (Directory.Exists(to)) Directory.Delete(to, true);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                await Run("cp", ["-a", from, to], ct);
            }
        }
        Directory.SetLastWriteTimeUtc(src, DateTime.UtcNow);
        if (Sandboxed) await Run("chown", ["-R", $"{UidFor(id)}:{UidFor(id)}", dir], ct);
        return true;
    }

    /// <summary>Size of a folder in MB (0 when it does not exist).</summary>
    private static long DirectoryMb(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long bytes = 0;
        foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            bytes += f.Length;
        return bytes / (1024 * 1024);
    }

    public async Task SaveCacheAsync(string id, string key, string[] paths, CancellationToken ct)
    {
        var dir = Existing(id);
        Directory.CreateDirectory(CacheRoot);
        var target = Path.Combine(CacheRoot, CacheKey(key));
        var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        // The runner's disk may be memory (Cloud Run): do not keep a copy of a very large dependency tree.
        var maxMb = config.GetValue("Runner:CacheMaxMb", 300);
        if (maxMb > 0 && paths.Select(SafeCachePath).Sum(rel => DirectoryMb(FileIn(dir, rel))) > maxMb) return;
        try
        {
            foreach (var rel in paths.Select(SafeCachePath))
            {
                var to = Path.Combine(tmp, rel);
                if (OperatingSystem.IsLinux())
                {
                    using var source = WorkspaceFiles.OpenDirectory(dir, rel.Split('/'), false);
                    if (source is null) continue;
                    Directory.CreateDirectory(to);
                    await Run("cp", ["-a", WorkspaceFiles.PathFor(source, "."), to], ct);
                }
                else
                {
                    var from = FileIn(dir, rel);
                    if (!Directory.Exists(from)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    await Run("cp", ["-a", from, to], ct);
                }
            }
            if (Directory.Exists(target)) Directory.Delete(target, true);
            if (Directory.Exists(tmp)) Directory.Move(tmp, target);
        }
        finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (IOException) { } }
        // Keep the most recently used entries only (disk on the runner is limited).
        var keep = config.GetValue("Runner:CacheEntries", 2);
        foreach (var old in new DirectoryInfo(CacheRoot).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).Skip(keep))
            try { old.Delete(true); } catch (IOException) { }
    }

    private static string SafeCachePath(string path)
    {
        var relative = Workspaces.SafeRelative(path);
        if (relative.Split('/').Contains(".")) throw new ArgumentException($"Invalid cache path: {path}");
        return relative;
    }

    private static string CacheKey(string key) =>
        System.Text.RegularExpressions.Regex.IsMatch(key, "^[a-f0-9]{16,64}$") ? key : throw new ArgumentException("Invalid cache key");

    public async Task ResetAsync(CancellationToken ct)
    {
        foreach (var id in _apps.Keys.ToList()) await StopAppAsync(id, ct);
        if (!Directory.Exists(Root)) return;
        foreach (var dir in Directory.EnumerateDirectories(Root).Where(d => Path.GetFileName(d) is not (".cache" or ".runner-state")))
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
