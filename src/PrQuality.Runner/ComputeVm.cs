using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PrQuality.Runner;

/// <summary>The application's VM controller. Runner guests never receive its Google credentials.</summary>
public sealed class ComputeVm(IConfiguration config, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly HttpClient http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(120) };
    private string Setting(string key) => config[$"Runner:Vm:{key}"] is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing Runner:Vm:{key}.");
    private string Project => Uri.EscapeDataString(Setting("Project"));
    private string Zone => Uri.EscapeDataString(Setting("Zone"));
    private string Name => Setting("Instance");
    private string Zonal => $"projects/{Project}/zones/{Zone}";
    private string Instance => $"{Zonal}/instances/{Uri.EscapeDataString(Name)}";

    /// <summary>The runner VM's own service account (it only pulls the runner image), if it has one.</summary>
    private string? AllowedServiceAccount => config["Runner:Vm:ServiceAccount"] is { Length: > 0 } sa ? sa : null;
    /// <summary>An ephemeral public address for downloads (no inbound rule reaches it), instead of Cloud NAT.</summary>
    private bool AllowExternalIp => config.GetValue("Runner:Vm:AllowExternalIp", false);
    private int MaxDiskGb => Math.Clamp(config.GetValue("Runner:Vm:MaxDiskGb", MaxDiskLimitGb), 10, MaxDiskLimitGb);
    public const int MaxDiskLimitGb = 100;

    /// <summary>
    /// Makes sure the runner VM is running. Returns true when it had to be started (or created), so callers can say that
    /// starting takes about a minute. A VM that Google stopped (Spot) is simply started again; when Google has no capacity
    /// the start fails with the operation's error code (for example ZONE_RESOURCE_POOL_EXHAUSTED).
    /// </summary>
    public async Task<bool> StartAsync(CancellationToken ct, Func<string, Task>? notice = null)
    {
        var vm = await RequestAsync(HttpMethod.Get, Instance, null, ct, allowMissing: true);
        var started = false;
        if (vm is null)
        {
            if (config["Runner:Vm:Template"] is not { Length: > 0 })
                throw new InvalidOperationException($"Runner VM {Name} does not exist. Run deploy/runner-vm/provision.sh (the deploy workflow runs it).");
            if (notice is not null) await notice("Đang tạo máy chạy thử (lần đầu mất vài phút)…");
            started = true;
            var template = Uri.EscapeDataString(Setting("Template"));
            var path = $"projects/{Project}/global/instanceTemplates/{template}";
            var properties = (await RequestAsync(HttpMethod.Get, path, null, ct))!["properties"];
            ValidateTemplate(properties, AllowedServiceAccount, AllowExternalIp);
            await ChangeAsync(HttpMethod.Post, $"{Zonal}/instances?sourceInstanceTemplate={Uri.EscapeDataString("https://www.googleapis.com/compute/v1/" + path)}",
                new { name = Name, labels = new Dictionary<string, string> { ["prq-runner"] = "managed" } }, ct);
        }
        else
        {
            ValidateInstance(vm);
            // Being stopped (idle stop, or Google reclaiming a Spot VM): wait until it is down, then start it again.
            while (vm["status"]?.GetValue<string>() is "STOPPING" or "SUSPENDING")
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                vm = (await RequestAsync(HttpMethod.Get, Instance, null, ct))!;
            }
            if (vm["status"]?.GetValue<string>() is "TERMINATED" or "STOPPED" or "SUSPENDED")
            {
                if (notice is not null) await notice("Đang bật máy chạy thử, khoảng 1 phút…");
                started = true;
                await ChangeAsync(HttpMethod.Post, Instance + (vm["status"]?.GetValue<string>() == "SUSPENDED" ? "/resume" : "/start"), null, ct);
            }
        }
        while (true)
        {
            vm = (await RequestAsync(HttpMethod.Get, Instance, null, ct))!;
            ValidateInstance(vm);
            var status = vm["status"]?.GetValue<string>();
            if (status == "RUNNING") return started;
            if (status is not ("PROVISIONING" or "STAGING" or "REPAIRING")) throw new InvalidOperationException($"Runner VM is {status}.");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    public string InstanceName => Name;

    /// <summary>Compute Engine status of the runner VM (RUNNING, STOPPING, TERMINATED…), or MISSING when it does not exist.</summary>
    public async Task<string> StatusAsync(CancellationToken ct) =>
        (await RequestAsync(HttpMethod.Get, Instance, null, ct, allowMissing: true))?["status"]?.GetValue<string>() ?? "MISSING";

    public async Task<bool> StopAsync(CancellationToken ct)
    {
        var vm = await RequestAsync(HttpMethod.Get, Instance, null, ct, allowMissing: true);
        if (vm is null) return true;
        ValidateInstance(vm);
        var status = vm["status"]?.GetValue<string>();
        if (status == "TERMINATED") return true;
        if (status != "RUNNING") return false;
        await ChangeAsync(HttpMethod.Post, Instance + "/stop", null, ct);
        return true;
    }

    public async Task<bool> GrowAsync(CancellationToken ct)
    {
        var vm = (await RequestAsync(HttpMethod.Get, Instance, null, ct))!;
        ValidateInstance(vm);
        var disk = vm["disks"]!.AsArray().Single(d => IsTrue(d?["boot"]));
        var diskName = disk!["source"]?.GetValue<string>().Split('/').Last() ?? throw new InvalidOperationException("Runner boot disk was not found.");
        var path = $"{Zonal}/disks/{Uri.EscapeDataString(diskName)}";
        var size = int.Parse((await RequestAsync(HttpMethod.Get, path, null, ct))!["sizeGb"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture);
        var next = Math.Min(size + 20, MaxDiskGb);
        if (next <= size) return false;
        if (!await StopAsync(ct)) throw new InvalidOperationException("Runner VM must stop before resizing.");
        await ChangeAsync(HttpMethod.Post, path + "/resize", new { sizeGb = next.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ct);
        return true;
    }

    internal static void ValidateTemplate(JsonNode? properties, string? serviceAccount = null, bool externalIp = false)
    {
        var disk = (properties?["disks"] as JsonArray)?.SingleOrDefault(d => IsTrue(d?["boot"]));
        if (!int.TryParse(disk?["initializeParams"]?["diskSizeGb"]?.ToString(), out var size) || size is < 10 or > MaxDiskLimitGb ||
            disk!["autoDelete"]?.GetValue<bool>() != false)
            throw new InvalidOperationException($"Runner template must use a retained boot disk of 10 to {MaxDiskLimitGb} GB.");
        ValidateNetworkAndIdentity(properties, serviceAccount, externalIp);
    }

    private void ValidateInstance(JsonNode instance)
    {
        if (instance["labels"]?["prq-runner"]?.GetValue<string>() != "managed")
            throw new InvalidOperationException("The configured instance is not a managed PR Quality runner.");
        ValidateNetworkAndIdentity(instance, AllowedServiceAccount, AllowExternalIp);
        var disk = (instance["disks"] as JsonArray)?.SingleOrDefault(d => IsTrue(d?["boot"]));
        if (disk?["autoDelete"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("Runner VM must retain its boot disk.");
        if (int.TryParse(disk["diskSizeGb"]?.ToString(), out var size) && size > MaxDiskGb)
            throw new InvalidOperationException($"Runner VM exceeds the {MaxDiskGb} GB disk limit.");
    }

    /// <summary>
    /// One network interface; no service account unless it is the configured runner account (which may only pull the runner
    /// image, and which workspace containers cannot reach because the guest blocks the metadata server for them); no public
    /// address unless an ephemeral one is allowed for downloads.
    /// </summary>
    internal static void ValidateNetworkAndIdentity(JsonNode? vm, string? serviceAccount = null, bool externalIp = false)
    {
        var accounts = vm?["serviceAccounts"] as JsonArray ?? [];
        var accountOk = accounts.Count == 0 || serviceAccount is not null && accounts.Count == 1 &&
            string.Equals(accounts[0]?["email"]?.GetValue<string>(), serviceAccount, StringComparison.OrdinalIgnoreCase);
        if (!accountOk ||
            vm?["networkInterfaces"] is not JsonArray { Count: 1 } networks ||
            networks.Any(n => (!externalIp && n?["accessConfigs"] is JsonArray { Count: > 0 }) || n?["ipv6AccessConfigs"] is JsonArray { Count: > 0 }))
            throw new InvalidOperationException("Runner VM must have one network interface, no public address unless allowed, and no service account other than the runner's.");
    }

    private static bool IsTrue(JsonNode? node) => node?.GetValue<bool>() == true;

    private async Task ChangeAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var op = (await RequestAsync(method, path, body, ct))!;
        var operation = Uri.EscapeDataString(op["name"]?.GetValue<string>() ?? throw new InvalidOperationException("Compute Engine did not return an operation."));
        while (op["status"]?.GetValue<string>() != "DONE")
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            op = (await RequestAsync(HttpMethod.Get, $"{Zonal}/operations/{operation}", null, ct))!;
        }
        if (op["error"]?["errors"] is JsonArray { Count: > 0 } errors)
            throw new InvalidOperationException("Compute Engine: " + string.Join("; ", errors.Select(e => $"{e?["code"]}: {e?["message"]}")));
        if (op["error"] is not null) throw new InvalidOperationException($"Compute Engine operation failed ({op["error"]?["errors"]?[0]?["code"]}).");
    }

    private async Task<JsonNode?> RequestAsync(HttpMethod method, string path, object? body, CancellationToken ct, bool allowMissing = false)
    {
        using var metadata = new HttpRequestMessage(HttpMethod.Get,
            "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token");
        metadata.Headers.Add("Metadata-Flavor", "Google");
        using var response = await http.SendAsync(metadata, ct);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("VM controller credentials are unavailable.");
        using var request = new HttpRequestMessage(method, "https://compute.googleapis.com/compute/v1/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var result = await http.SendAsync(request, ct);
        if (allowMissing && result.StatusCode == HttpStatusCode.NotFound) return null;
        if (!result.IsSuccessStatusCode)
        {
            // Keep Google's explanation (e.g. "Required 'iam.serviceAccounts.actAs' permission"): the status alone says nothing.
            string? detail = null;
            try { detail = (await result.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["message"]?.GetValue<string>(); } catch (Exception) { }
            throw new HttpRequestException($"Compute Engine {(int)result.StatusCode} on {method} {path.Split('/').Last()}: {detail ?? result.ReasonPhrase}", null, result.StatusCode);
        }
        return await result.Content.ReadFromJsonAsync<JsonObject>(ct);
    }

    public void Dispose() => http.Dispose();
}
