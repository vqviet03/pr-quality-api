using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PrQuality.Runner;

/// <summary>
/// Runs workspaces on the managed runner VM, several at a time (the owner's setting, 1–4). When the VM is full a workspace waits
/// for one to end and says so. A Cloud Run runner (<c>Runner:Remote:Url</c>) is used only when one is still configured: it then
/// takes the workspaces the VM cannot. Every failure to start the VM is reported with Google's own reason.
/// </summary>
public sealed class HybridRunner : BackgroundService, IRunner
{
    private readonly RemoteRunner? cloud;
    private readonly RemoteRunner vmRunner;
    private readonly ComputeVm vm;
    private readonly ILogger<HybridRunner> log;
    private readonly VmSlots slots = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly TimeSpan idle;
    private readonly int sessions;
    private readonly IRunnerVmSettings? settings;
    public const int MaxIdleMinutes = 60;
    public const int MaxSessionsLimit = 4;
    private static readonly TimeSpan QueueWait = TimeSpan.FromMinutes(20);
    private DateTimeOffset idleSince = DateTimeOffset.UtcNow;
    private bool stopPending = true;
    private readonly bool primary;

    public HybridRunner(IConfiguration config, ILogger<RemoteRunner> remoteLog, ILogger<HybridRunner> log, ComputeVm vm, IRunnerVmSettings? settings = null)
    {
        this.log = log;
        this.settings = settings;
        this.vm = vm;
        cloud = string.IsNullOrWhiteSpace(config["Runner:Remote:Url"]) ? null : new RemoteRunner(config, remoteLog);
        var vmUrl = config["Runner:Vm:Url"] ?? throw new InvalidOperationException("Runner:Vm:Url is required.");
        if (!Uri.TryCreate(vmUrl, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length > 0 ||
            endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && IsPrivate(endpoint)))
            throw new InvalidOperationException("Runner:Vm:Url must be HTTPS, or HTTP to a private (VPC) address.");
        var token = config["Runner:Vm:Token"] ?? "";
        if (token.Length < 32) throw new InvalidOperationException("Runner:Vm:Token must be at least 32 characters.");
        vmRunner = new RemoteRunner(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runner:Remote:Url"] = vmUrl,
            ["Runner:Remote:Token"] = token,
            ["Runner:Id"] = "managed-vm",
        }).Build(), remoteLog);
        idle = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Runner:Vm:IdleMinutes", 5), 0, MaxIdleMinutes));
        sessions = Math.Clamp(config.GetValue("Runner:Vm:MaxSessions", 2), 1, MaxSessionsLimit);
        // Without Cloud Run there is nothing else to run on: the VM takes every workspace.
        primary = cloud is null || config.GetValue("Runner:Vm:Primary", false);
    }

    /// <summary>The configured default for how long the VM stays on after its last workspace ended.</summary>
    public TimeSpan DefaultIdle => idle;

    /// <summary>The configured default for how many workspaces run on the VM at once.</summary>
    public int DefaultSessions => sessions;

    /// <summary>Whether Cloud Run is still configured as the overflow runner.</summary>
    public bool HasCloudFallback => cloud is not null;

    /// <summary>Workspaces on the VM now, workspaces waiting for a place, and since when the VM has been idle.</summary>
    public (int Active, int Waiting, DateTimeOffset IdleSince) Usage => (slots.Count, slots.Waiting, idleSince);

    public string VmName => vm.InstanceName;

    public Task<string> VmStatusAsync(CancellationToken ct) => vm.StatusAsync(ct);

    /// <summary>The owner's setting when there is one (0 = stop as soon as the last workspace ends), else the configured default.</summary>
    internal async Task<TimeSpan> IdleAsync(CancellationToken ct)
    {
        if (settings is null) return idle;
        try { return await settings.IdleMinutesAsync(ct) is { } m ? TimeSpan.FromMinutes(Math.Clamp(m, 0, MaxIdleMinutes)) : idle; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Runner VM settings unavailable"); return idle; }
    }

    /// <summary>The owner's setting for workspaces at once on the VM, else the configured default.</summary>
    internal async Task<int> MaxSessionsAsync(CancellationToken ct)
    {
        if (settings is null) return sessions;
        try { return await settings.MaxSessionsAsync(ct) is { } n ? Math.Clamp(n, 1, MaxSessionsLimit) : sessions; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Runner VM settings unavailable"); return sessions; }
    }

    /// <summary>Plain HTTP is accepted only inside the VPC (RFC 1918), where only the controller may reach the runner port.</summary>
    internal static bool IsPrivate(Uri url)
    {
        if (!System.Net.IPAddress.TryParse(url.Host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    public string Id => cloud?.Id ?? "managed-vm";
    public Task<bool> IsolatedAsync(string workspace, CancellationToken ct) => For(workspace).IsolatedAsync(workspace, ct);
    private RemoteRunner For(string ws) => slots.Holds(ws) || cloud is null ? vmRunner : cloud;

    public Task PrepareAsync(string ws, IReadOnlyDictionary<string, string> files, CancellationToken ct) =>
        PrepareAsync(ws, files, false, ct);

    public async Task PrepareAsync(string ws, IReadOnlyDictionary<string, string> files, bool useVm, CancellationToken ct, bool waitForVm = true)
    {
        var overflow = cloud is not null && !useVm;
        if (overflow && !primary) { await cloud!.PrepareAsync(ws, files, ct); return; }
        var max = await MaxSessionsAsync(ct);
        if (!slots.TryEnter(ws, max))
        {
            if (overflow)
            {
                await RunnerNotice.SayAsync("Máy chạy thử đang đủ phiên; phiên này chạy trên runner dự phòng.");
                await cloud!.PrepareAsync(ws, files, ct);
                return;
            }
            await slots.EnterAsync(ws, MaxSessionsAsync,
                (running, limit) => RunnerNotice.SayAsync($"Đang chờ máy chạy thử… ({running}/{limit} phiên đang chạy, phiên này sẽ bắt đầu khi có chỗ trống)."),
                waitForVm ? QueueWait : TimeSpan.FromMinutes(10), ct);
        }
        try
        {
            await lifecycle.WaitAsync(ct);
            try
            {
                stopPending = true;
                await StartVmAsync(ct);
            }
            finally { lifecycle.Release(); }
            await vmRunner.PrepareAsync(ws, files, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            Leave(ws);
            log.LogWarning(ex, "Runner VM unavailable for {Workspace}", ws);
            var why = ex.Message.Contains("RESOURCE_POOL_EXHAUSTED") || ex.Message.Contains("STOCKOUT")
                ? "Google tạm hết máy trong vùng này (Compute Engine báo hết tài nguyên)"
                : Reason(ex);
            if (overflow)
            {
                await RunnerNotice.SayAsync($"Máy chạy thử chưa sẵn sàng ({why}); phiên này chạy trên runner dự phòng.");
                await cloud!.PrepareAsync(ws, files, ct);
                return;
            }
            throw new RunnerUnavailableException(System.Net.HttpStatusCode.ServiceUnavailable, $"Máy chạy thử không sẵn sàng: {why}");
        }
        catch
        {
            Leave(ws);
            throw;
        }
    }

    /// <summary>A short cause for the run log: the first line of the error, without secrets (Compute errors carry none).</summary>
    internal static string Reason(Exception ex)
    {
        var text = (ex.InnerException is { } inner && ex.Message.Length < 40 ? $"{ex.Message} {inner.Message}" : ex.Message).Split('\n')[0].Trim();
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    private async Task StartVmAsync(CancellationToken ct)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await vm.StartAsync(startup.Token, RunnerNotice.SayAsync);
            await vmRunner.WaitHealthyAsync(startup.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && startup.IsCancellationRequested)
        {
            throw new RunnerUnavailableException(System.Net.HttpStatusCode.GatewayTimeout, "VM runner chưa sẵn sàng sau 5 phút.");
        }
    }

    public async Task<bool> GrowAsync(string ws, IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        // Growing the disk restarts the VM: only when this workspace is the only one on it.
        if (!slots.Holds(ws) || slots.Count > 1) return false;
        await lifecycle.WaitAsync(ct);
        try
        {
            if (!slots.Holds(ws) || slots.Count > 1) return false;
            var before = await vmRunner.DiskCapacityAsync(ct);
            if (before.AvailableBytes > 256L * 1024 * 1024 || !await vm.GrowAsync(ct)) return false;
            await StartVmAsync(ct);
            var after = await vmRunner.DiskCapacityAsync(ct);
            if (after.TotalBytes <= before.TotalBytes)
                throw new RunnerUnavailableException(System.Net.HttpStatusCode.ServiceUnavailable, "Ổ đĩa VM đã tăng dung lượng nhưng filesystem của runner chưa mở rộng.");
            await vmRunner.PrepareAsync(ws, files, ct);
            return true;
        }
        finally { lifecycle.Release(); }
    }

    public async Task DestroyAsync(string ws, CancellationToken ct)
    {
        if (!slots.Holds(ws) && cloud is not null) { await cloud.DestroyAsync(ws, ct); return; }
        try { await vmRunner.DestroyAsync(ws, ct); }
        // A VM Google reclaimed (Spot) or that restarted has nothing left to remove; the place is freed either way.
        catch (Exception ex) when (ex is HttpRequestException or RunnerUnavailableException or WorkspaceGoneException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Runner VM did not answer while removing {Workspace}", ws);
        }
        finally { Leave(ws); }
    }

    private void Leave(string ws)
    {
        if (slots.Leave(ws)) idleSince = DateTimeOffset.UtcNow;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await lifecycle.WaitAsync(stoppingToken);
            try
            {
                if (stopPending && slots.Count == 0 && slots.Waiting == 0 && DateTimeOffset.UtcNow - idleSince >= await IdleAsync(stoppingToken))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    stopPending = !await vm.StopAsync(timeout.Token);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { log.LogWarning(ex, "Could not stop the idle runner VM"); }
            finally { lifecycle.Release(); }
        }
    }

    public Task WriteFilesAsync(string ws, IEnumerable<(string Path, string? Content)> files, CancellationToken ct) => For(ws).WriteFilesAsync(ws, files, ct);
    public Task<Dictionary<string, string?>> ReadFilesAsync(string ws, IEnumerable<string> paths, CancellationToken ct) => For(ws).ReadFilesAsync(ws, paths, ct);
    public Task<Dictionary<string, string>> ListFilesAsync(string ws, string prefix, string suffix, int max, CancellationToken ct) => For(ws).ListFilesAsync(ws, prefix, suffix, max, ct);
    public Task<ExecResult> ExecAsync(string ws, string command, RuntimeConfig rc, Action<string, string>? onOutput, CancellationToken ct) => For(ws).ExecAsync(ws, command, rc, onOutput, ct);
    public Task StartAppAsync(string ws, RuntimeConfig rc, Action<string, string> onOutput, CancellationToken ct) => For(ws).StartAppAsync(ws, rc, onOutput, ct);
    public Task StopAppAsync(string ws, CancellationToken ct) => For(ws).StopAppAsync(ws, ct);
    public Task<bool> WaitReadyAsync(string ws, string path, TimeSpan timeout, CancellationToken ct) => For(ws).WaitReadyAsync(ws, path, timeout, ct);
    public Task<HttpResponseMessage> SendToAppAsync(string ws, HttpRequestMessage request, CancellationToken ct) => For(ws).SendToAppAsync(ws, request, ct);
    public Task<BrowserResult> BrowseAsync(string ws, BrowserRequest request, CancellationToken ct) => For(ws).BrowseAsync(ws, request, ct);
    public Task<bool> RestoreCacheAsync(string ws, string key, string[] paths, CancellationToken ct) => For(ws).RestoreCacheAsync(ws, key, paths, ct);
    public Task SaveCacheAsync(string ws, string key, string[] paths, CancellationToken ct) => For(ws).SaveCacheAsync(ws, key, paths, ct);
    public async Task ResetAsync(CancellationToken ct)
    {
        if (cloud is not null) await cloud.ResetAsync(ct);
        // Workspaces left on a running VM by a previous API process belong to sessions that were just ended.
        try { if (slots.Count == 0 && await vm.StatusAsync(ct) == "RUNNING") await vmRunner.ResetAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Could not clear old workspaces on the runner VM"); }
    }

    public override void Dispose()
    {
        base.Dispose();
        cloud?.Dispose();
        vmRunner.Dispose();
    }
}
