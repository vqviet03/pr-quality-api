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

    public async Task StartAsync(CancellationToken ct)
    {
        var vm = await RequestAsync(HttpMethod.Get, Instance, null, ct, allowMissing: true);
        if (vm is null)
        {
            var template = Uri.EscapeDataString(Setting("Template"));
            var path = $"projects/{Project}/global/instanceTemplates/{template}";
            var properties = (await RequestAsync(HttpMethod.Get, path, null, ct))!["properties"];
            ValidateTemplate(properties);
            await ChangeAsync(HttpMethod.Post, $"{Zonal}/instances?sourceInstanceTemplate={Uri.EscapeDataString("https://www.googleapis.com/compute/v1/" + path)}",
                new { name = Name, labels = new Dictionary<string, string> { ["prq-runner"] = "managed" } }, ct);
        }
        else
        {
            ValidateInstance(vm);
            if (vm["status"]?.GetValue<string>() == "TERMINATED")
                await ChangeAsync(HttpMethod.Post, Instance + "/start", null, ct);
        }
        while (true)
        {
            vm = (await RequestAsync(HttpMethod.Get, Instance, null, ct))!;
            ValidateInstance(vm);
            var status = vm["status"]?.GetValue<string>();
            if (status == "RUNNING") return;
            if (status is not ("PROVISIONING" or "STAGING" or "REPAIRING")) throw new InvalidOperationException($"Runner VM is {status}.");
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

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
        var next = size < 15 ? 15 : size < 20 ? 20 : 0;
        if (next == 0) return false;
        if (!await StopAsync(ct)) throw new InvalidOperationException("Runner VM must stop before resizing.");
        await ChangeAsync(HttpMethod.Post, path + "/resize", new { sizeGb = next.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ct);
        return true;
    }

    internal static void ValidateTemplate(JsonNode? properties)
    {
        var disk = (properties?["disks"] as JsonArray)?.SingleOrDefault(d => IsTrue(d?["boot"]));
        if (disk?["initializeParams"]?["diskSizeGb"]?.ToString() != "10" || disk["autoDelete"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("Runner template must use a retained 10 GB boot disk.");
        ValidateNetworkAndIdentity(properties);
    }

    private static void ValidateInstance(JsonNode instance)
    {
        if (instance["labels"]?["prq-runner"]?.GetValue<string>() != "managed")
            throw new InvalidOperationException("The configured instance is not a managed PR Quality runner.");
        ValidateNetworkAndIdentity(instance);
        var disk = (instance["disks"] as JsonArray)?.SingleOrDefault(d => IsTrue(d?["boot"]));
        if (disk?["autoDelete"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("Runner VM must retain its boot disk.");
        if (int.TryParse(disk["diskSizeGb"]?.ToString(), out var size) && size > 20)
            throw new InvalidOperationException("Runner VM exceeds the 20 GB disk limit.");
    }

    private static void ValidateNetworkAndIdentity(JsonNode? vm)
    {
        if (vm?["serviceAccounts"] is JsonArray { Count: > 0 } ||
            vm?["networkInterfaces"] is not JsonArray { Count: 1 } networks ||
            networks.Any(n => n?["accessConfigs"] is JsonArray { Count: > 0 } || n?["ipv6AccessConfigs"] is JsonArray { Count: > 0 }))
            throw new InvalidOperationException("Runner VM requires a private interface and no attached service account.");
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
        result.EnsureSuccessStatusCode();
        return await result.Content.ReadFromJsonAsync<JsonObject>(ct);
    }

    public void Dispose() => http.Dispose();
}
