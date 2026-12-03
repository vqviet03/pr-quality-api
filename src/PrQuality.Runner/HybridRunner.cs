using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PrQuality.Runner;

/// <summary>
/// Workspace routing and single-VM reservation for a single API/worker process. With <c>Runner:Vm:Primary</c> the VM is the
/// default runner: every workspace goes there when it is free and can be started, and Cloud Run takes the workspace when the
/// VM is busy with another one, Google has no Spot capacity, or the VM does not come up. A profile asking for the VM waits.
/// </summary>
public sealed class HybridRunner : BackgroundService, IRunner
{
    private readonly RemoteRunner cloud;
    private readonly RemoteRunner vmRunner;
    private readonly ComputeVm vm;
    private readonly ILogger<HybridRunner> log;
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly TimeSpan idle;
    private readonly IRunnerVmSettings? settings;
    public const int MaxIdleMinutes = 60;
    private volatile string? vmWorkspace;
    private DateTimeOffset idleSince = DateTimeOffset.UtcNow;
    private bool stopPending = true;
    private readonly bool primary;

    public HybridRunner(IConfiguration config, ILogger<RemoteRunner> remoteLog, ILogger<HybridRunner> log, ComputeVm vm, IRunnerVmSettings? settings = null)
    {
        this.log = log;
        this.settings = settings;
        this.vm = vm;
        cloud = new RemoteRunner(config, remoteLog);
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
        primary = config.GetValue("Runner:Vm:Primary", false);
    }

    /// <summary>The configured default for how long the VM stays on after its last workspace ended.</summary>
    public TimeSpan DefaultIdle => idle;

    /// <summary>Whether a workspace is on the VM right now, and since when it has been idle.</summary>
    public (bool Busy, DateTimeOffset IdleSince) Usage => (vmWorkspace is not null, idleSince);

    public string VmName => vm.InstanceName;

    public Task<string> VmStatusAsync(CancellationToken ct) => vm.StatusAsync(ct);

    /// <summary>The owner's setting when there is one (0 = stop as soon as the last workspace ends), else the configured default.</summary>
    internal async Task<TimeSpan> IdleAsync(CancellationToken ct)
    {
        if (settings is null) return idle;
        try { return await settings.IdleMinutesAsync(ct) is { } m ? TimeSpan.FromMinutes(Math.Clamp(m, 0, MaxIdleMinutes)) : idle; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Runner VM settings unavailable"); return idle; }
    }

    /// <summary>Plain HTTP is accepted only inside the VPC (RFC 1918), where only the controller may reach the runner port.</summary>
    internal static bool IsPrivate(Uri url)
    {
        if (!System.Net.IPAddress.TryParse(url.Host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    public string Id => cloud.Id;
    private RemoteRunner For(string ws) => vmWorkspace == ws ? vmRunner : cloud;

    public Task PrepareAsync(string ws, IReadOnlyDictionary<string, string> files, CancellationToken ct) =>
        PrepareAsync(ws, files, false, ct);

    public async Task PrepareAsync(string ws, IReadOnlyDictionary<string, string> files, bool useVm, CancellationToken ct, bool waitForVm = true)
    {
        if (!useVm && primary)
        {
            // The VM by default; Cloud Run when it is taken or cannot start, so nobody waits on one small machine.
            if (!await slot.WaitAsync(TimeSpan.Zero, ct))
            {
                await RunnerNotice.SayAsync("Máy chạy thử đang bận với phiên khác; phiên này chạy trên runner dự phòng.");
                await cloud.PrepareAsync(ws, files, ct);
                return;
            }
            try
            {
                await lifecycle.WaitAsync(ct);
                try
                {
                    vmWorkspace = ws;
                    stopPending = true;
                    await StartVmAsync(ct);
                    await vmRunner.PrepareAsync(ws, files, ct);
                    return;
                }
                finally { lifecycle.Release(); }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Runner VM unavailable for {Workspace}; using Cloud Run", ws);
                ReleaseVm();
                await RunnerNotice.SayAsync(ex.Message.Contains("RESOURCE_POOL_EXHAUSTED") || ex.Message.Contains("STOCKOUT")
                    ? "Google tạm hết máy Spot; phiên này chạy trên runner dự phòng."
                    : $"Máy chạy thử chưa sẵn sàng ({Reason(ex)}); phiên này chạy trên runner dự phòng.");
                await cloud.PrepareAsync(ws, files, ct);
                return;
            }
        }
        if (!useVm) { await cloud.PrepareAsync(ws, files, ct); return; }
        if (!await slot.WaitAsync(waitForVm ? TimeSpan.FromMinutes(2) : TimeSpan.Zero, ct))
            throw new RunnerBusyException();
        try
        {
            await lifecycle.WaitAsync(ct);
            try
            {
                vmWorkspace = ws;
                stopPending = true;
                await StartVmAsync(ct);
                await vmRunner.PrepareAsync(ws, files, ct);
            }
            finally { lifecycle.Release(); }
        }
        catch
        {
            ReleaseVm();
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
        if (vmWorkspace != ws) return false;
        await lifecycle.WaitAsync(ct);
        try
        {
            if (vmWorkspace != ws) return false;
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
        if (vmWorkspace != ws) { await cloud.DestroyAsync(ws, ct); return; }
        await lifecycle.WaitAsync(ct);
        try { if (vmWorkspace == ws) await vmRunner.DestroyAsync(ws, ct); }
        // A VM Google reclaimed (Spot) or that restarted has nothing left to remove; the slot is freed either way.
        catch (Exception ex) when (ex is HttpRequestException or RunnerUnavailableException or WorkspaceGoneException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Runner VM did not answer while removing {Workspace}", ws);
        }
        finally
        {
            if (vmWorkspace == ws) ReleaseVm();
            lifecycle.Release();
        }
    }

    private void ReleaseVm()
    {
        idleSince = DateTimeOffset.UtcNow;
        vmWorkspace = null;
        slot.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await lifecycle.WaitAsync(stoppingToken);
            try
            {
                if (stopPending && vmWorkspace is null && DateTimeOffset.UtcNow - idleSince >= await IdleAsync(stoppingToken))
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
    public Task ResetAsync(CancellationToken ct) => cloud.ResetAsync(ct);

    public override void Dispose()
    {
        base.Dispose();
        cloud.Dispose();
        vmRunner.Dispose();
    }
}
