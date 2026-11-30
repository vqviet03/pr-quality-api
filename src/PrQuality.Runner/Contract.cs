using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrQuality.Runner;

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

    public RuntimeConfig With(Action<RuntimeConfig> f)
    {
        var c = JsonSerializer.Deserialize<RuntimeConfig>(JsonSerializer.Serialize(this))!;
        f(c);
        return c;
    }
}

public sealed record ExecResult(int ExitCode, bool TimedOut, string Stdout, string Stderr, long DurationMs);

/// <summary>One browser check: open <see cref="Route"/> in the workspace's app at <see cref="Viewport"/> and run the steps.</summary>
public sealed record BrowserRequest(string Route, int[] Viewport, JsonElement? Steps, bool Trace);

/// <summary>
/// <see cref="Result"/> is the scenario script's result (status, steps, console). Screenshot and trace come back as bytes,
/// so the caller (which owns artifact storage) never reads the runner's disk.
/// </summary>
public sealed record BrowserResult(JsonElement Result, byte[]? Screenshot, byte[]? Trace);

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
    /// <summary>Removes every workspace (after the API restarts it no longer owns any).</summary>
    Task ResetAsync(CancellationToken ct);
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
