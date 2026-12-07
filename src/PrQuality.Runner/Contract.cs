using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrQuality.Runner;

public sealed record RunnerDiskCapacity(long TotalBytes, long AvailableBytes);

public sealed class WorkspaceSnapshot : Dictionary<string, string>
{
    public Dictionary<string, byte[]> BinaryFiles { get; init; } = [];
    public HashSet<string> ExecutableFiles { get; init; } = [];
}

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
    /// <summary>
    /// The command may reach the network even when workspaces are network-isolated: set by the Runbox booter for installing and
    /// building only (downloading dependencies). Never taken from a profile; the app itself always runs isolated.
    /// </summary>
    public bool InstallNetwork { get; set; }

    // ---- Environment profile (set up once per repository, mostly by the AI setup agent) ----
    /// <summary>Folder (relative to the repository root) the app lives in, for monorepos. Commands run there.</summary>
    public string? WorkDir { get; set; }
    /// <summary>Installs dependencies (e.g. "npm ci"). Skipped when the dependency cache for the same lockfile is restored.</summary>
    public string? InstallCommand { get; set; }
    public int InstallTimeoutSeconds { get; set; } = 900;
    public int BuildTimeoutSeconds { get; set; } = 600;
    /// <summary>Files whose content keys the dependency cache (lockfiles).</summary>
    public string[] CacheKeyFiles { get; set; } = [];
    /// <summary>Folders kept in the dependency cache (relative to <see cref="WorkDir"/>), e.g. node_modules.</summary>
    public string[] CachePaths { get; set; } = [];
    /// <summary>"socket": the app listens on the path in PORT. "tcp": PORT is a TCP port on 127.0.0.1 (most frameworks).</summary>
    public string Listen { get; set; } = "socket";
    public int ReadinessTimeoutSeconds { get; set; } = 120;
    /// <summary>Environment for install, build and start. Placeholders: {{port}}, {{app}} (app URL), {{mock}} (mock server URL).</summary>
    public Dictionary<string, string> Env { get; set; } = [];
    /// <summary>Environment variable name → name of a portal secret, resolved when the session starts (never stored here).</summary>
    public Dictionary<string, string> SecretEnv { get; set; } = [];
    /// <summary>Mocked APIs and data, served by the Runbox mock server (written to .runbox/mocks.json).</summary>
    public List<MockDef> Mocks { get; set; } = [];
    /// <summary>Optional real services running with synthetic data in the app's isolated workspace.</summary>
    public LocalStackConfig? LocalStack { get; set; }
    /// <summary>What the setup found about the project (framework, why each mock exists, limits).</summary>
    public string? Notes { get; set; }
    public string? Runtime { get; set; }
    public string RunnerKind { get; set; } = "default";
    public Dictionary<string, BrowserRole> BrowserRoles { get; set; } = [];
    /// <summary>Secret values for <see cref="SecretEnv"/>, filled in memory when a session starts and never stored.</summary>
    public Dictionary<string, string> ResolvedSecrets { get; set; } = [];

    public RuntimeConfig With(Action<RuntimeConfig> f)
    {
        var c = JsonSerializer.Deserialize<RuntimeConfig>(JsonSerializer.Serialize(this))!;
        f(c);
        return c;
    }
}

public sealed class LocalStackConfig
{
    public string Database { get; set; } = "none";
    public string? MigrateCommand { get; set; }
    public string? SeedCommand { get; set; }
    public string? BackendCommand { get; set; }
}

/// <summary>One mocked endpoint: what it stands in for, the data it returns, and named alternatives (scenarios).</summary>
public sealed class MockDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>What the mock replaces: "app-api" (the project's own backend) or an external host such as api.stripe.com.</summary>
    public string Target { get; set; } = "app-api";
    public string Method { get; set; } = "GET";
    /// <summary>Path pattern: exact, with :param segments, or ending in * (prefix).</summary>
    public string Path { get; set; } = "/";
    public string? Description { get; set; }
    /// <summary>Screens, files or features that call it.</summary>
    public string[] UsedBy { get; set; } = [];
    public int Status { get; set; } = 200;
    public Dictionary<string, string> Headers { get; set; } = [];
    /// <summary>Response body (JSON text or plain text).</summary>
    public string Body { get; set; } = "";
    public int DelayMs { get; set; }
    public List<MockScenario> Scenarios { get; set; } = [];
    /// <summary>Scenario served now (null: the default response above).</summary>
    public string? Active { get; set; }
}

public sealed class MockScenario
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int Status { get; set; } = 200;
    public string Body { get; set; } = "";
}

public sealed record ExecResult(int ExitCode, bool TimedOut, string Stdout, string Stderr, long DurationMs);

/// <summary>One browser check: open <see cref="Route"/> in the workspace's app at <see cref="Viewport"/> and run the steps.</summary>
public sealed record BrowserRequest(string Route, int[] Viewport, JsonElement? Steps, bool Trace, BrowserRole? Role = null, bool Capture = true, bool UseMocks = true, BrowserCaptureOptions? Evidence = null);
public sealed record BrowserCaptureOptions(string? ReadySelector = null, int NavigationTimeoutMs = 60_000, int DataTimeoutMs = 45_000,
    string? ExpectedRoute = null, string? CaptureSelector = null, bool RecordSteps = false, bool KeepTraceOnSuccess = false, bool Video = false);

/// <summary>Login steps for a test-only account, followed by an assertion that identifies its role.</summary>
public sealed record BrowserRole(string LoginRoute, JsonElement Steps, string VerifySelector, string VerifyText);

/// <summary>
/// <see cref="Result"/> is the scenario script's result (status, steps, console). Screenshot and trace come back as bytes,
/// so the caller (which owns artifact storage) never reads the runner's disk.
/// </summary>
/// <param name="AnnotatedScreenshot">The full page with each automatically measured problem framed and numbered (for people).</param>
/// <param name="Video">A recording of the whole scenario (WebM).</param>
public sealed record BrowserResult(JsonElement Result, byte[]? Screenshot, byte[]? Trace, byte[]? LaterScreenshot = null, byte[]? DetailScreenshot = null,
    byte[]? AnnotatedScreenshot = null, byte[]? Video = null)
{
    public const int MaxScreenshotBytes = 3_500_000;
    public const int MaxVideoBytes = 15_000_000;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CaptureScope => Scope("captureScope");
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DetailScope => Scope("detailScope");

    private string? Scope(string key) => Result.ValueKind == JsonValueKind.Object &&
        Result.TryGetProperty(key, out var scope) && scope.ValueKind == JsonValueKind.String ? scope.GetString() : null;
}

/// <summary>
/// Runner contract (v1). A workspace is addressed by the id given to <see cref="PrepareAsync"/>; the runner owns
/// its files, its build/test commands and its app process. Implementations: <see cref="LocalSandboxRunner"/>
/// (this machine) and <see cref="RemoteRunner"/> (a runner service over authenticated HTTP).
/// </summary>
public interface IRunner
{
    string Id { get; }
    Task PrepareAsync(string workspace, IReadOnlyDictionary<string, string> files, CancellationToken ct);
    Task WriteFilesAsync(string workspace, IEnumerable<(string Path, string? Content)> files, CancellationToken ct);
    /// <summary>Current content of the given files (null when missing).</summary>
    Task<Dictionary<string, string?>> ReadFilesAsync(string workspace, IEnumerable<string> paths, CancellationToken ct);
    /// <summary>Text files under <paramref name="prefix"/> ending in <paramref name="suffix"/> (runner state excluded, small files only).</summary>
    Task<Dictionary<string, string>> ListFilesAsync(string workspace, string prefix, string suffix, int max, CancellationToken ct);
    Task<ExecResult> ExecAsync(string workspace, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct);
    /// <summary>Starts (or restarts) the workspace's app; output lines go to <paramref name="onOutput"/> until it stops.</summary>
    Task StartAppAsync(string workspace, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct);
    Task StopAppAsync(string workspace, CancellationToken ct);
    Task<bool> WaitReadyAsync(string workspace, string path, TimeSpan timeout, CancellationToken ct);
    /// <summary>Sends a request to the workspace's app. The request URI is relative (path and query only).</summary>
    Task<HttpResponseMessage> SendToAppAsync(string workspace, HttpRequestMessage request, CancellationToken ct);
    Task<BrowserResult> BrowseAsync(string workspace, BrowserRequest request, CancellationToken ct);
    Task DestroyAsync(string workspace, CancellationToken ct);
    /// <summary>Copies cached folders (e.g. node_modules) for <paramref name="key"/> into the workspace; false when not cached.</summary>
    Task<bool> RestoreCacheAsync(string workspace, string key, string[] paths, CancellationToken ct);
    /// <summary>Stores the workspace's folders under <paramref name="key"/> for later sessions of the same repository and lockfile.</summary>
    Task SaveCacheAsync(string workspace, string key, string[] paths, CancellationToken ct);
    /// <summary>Removes every workspace (after the API restarts it no longer owns any).</summary>
    Task ResetAsync(CancellationToken ct);
    /// <summary>
    /// True when commands in <paramref name="workspace"/> run apart from every other workspace (own network, own user, other
    /// workspaces' processes hidden): only then may an agent run commands of its own there. Off unless a runner says so.
    /// </summary>
    Task<bool> IsolatedAsync(string workspace, CancellationToken ct) => Task.FromResult(false);
}

public static partial class Workspaces
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,79}$")]
    private static partial Regex IdPattern();

    public static string Check(string id) =>
        IdPattern().IsMatch(id) ? id : throw new ArgumentException($"Invalid workspace id: {id}");

    /// <summary>Normalises a workspace-relative path and refuses anything that leaves the workspace or touches runner state.</summary>
    public static string SafeRelative(string path)
    {
        var p = path.Replace('\\', '/').TrimStart('/');
        if (p.Length == 0 || p.Split('/').Any(seg => seg is ".." or "") || p == ".prq" || p.StartsWith(".prq/"))
            throw new ArgumentException($"Path not allowed: {path}");
        return p;
    }

    public const int MaxListedFileBytes = 200_000;
}

/// <summary>Raised when a workspace no longer exists on the runner (for example after the runner restarted).</summary>
public sealed class WorkspaceGoneException(string workspace) : Exception($"Workspace {workspace} no longer exists on the runner.");

public sealed class RunnerBusyException(string? message = null) : InvalidOperationException(message ?? "Runner VM đang chạy một workspace khác.");

/// <summary>
/// Short notes about the runner for the person waiting (starting the VM, using the fallback runner). The caller sets where
/// they go for the current flow (a Runbox session's log); without one they are dropped.
/// </summary>
public static class RunnerNotice
{
    private static readonly AsyncLocal<Func<string, Task>?> Current = new();

    public static IDisposable Use(Func<string, Task> say)
    {
        var previous = Current.Value;
        Current.Value = say;
        return new Restore(previous);
    }

    public static Task SayAsync(string text) => Current.Value is { } say ? say(text) : Task.CompletedTask;

    private sealed class Restore(Func<string, Task>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

public static class RunnerPlacement
{
    public static Task PrepareAsync(this IRunner runner, string workspace, IReadOnlyDictionary<string, string> files,
        RuntimeConfig profile, CancellationToken ct, bool waitForVm = true)
    {
        if (runner is HybridRunner hybrid) return hybrid.PrepareAsync(workspace, files, profile.RunnerKind == "vm", ct, waitForVm);
        if (profile.RunnerKind == "vm") throw new InvalidOperationException("Hồ sơ cần VM nhưng runner VM chưa được cấu hình.");
        return runner.PrepareAsync(workspace, files, ct);
    }
}


/// <summary>Owner-editable settings of the managed runner VM (stored by the application, read by <see cref="HybridRunner"/>).</summary>
public interface IRunnerVmSettings
{
    /// <summary>Minutes the VM stays on after the last workspace on it ended (0 = stop at once); null = use the configured default.</summary>
    Task<int?> IdleMinutesAsync(CancellationToken ct);

    /// <summary>How many workspaces the VM runs at once (1–4); null = use the configured default.</summary>
    Task<int?> MaxSessionsAsync(CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>How many times a failed step is tried again after the agent read the failure; null = use the configured default.</summary>
    Task<int?> MaxRetriesAsync(CancellationToken ct) => Task.FromResult<int?>(null);
}
