using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace PrQuality.Costs.Sources;

/// <summary>A connection problem the person who set it up can fix (wrong key, missing permission, table not found).</summary>
public sealed class CostSourceException(string code, string message, int? status = null) : Exception(message)
{
    public string Code { get; } = code;
    public int? Status { get; } = status;
}

public sealed record CostSourceContext(
    CostConnection Connection, string? Secret, JsonObject Settings, JsonObject State,
    DateOnly From, DateOnly To, DateTimeOffset Now, HttpClient Http, IConfiguration Config, CancellationToken Ct)
{
    public string? Setting(string key) => Settings[key]?.GetValue<string>() is { Length: > 0 } v ? v.Trim() : null;
    public string BaseUrl(string provider, string fallback) => (Config[$"Costs:{provider}:BaseUrl"] is { Length: > 0 } u ? u : fallback).TrimEnd('/');
    public string Url(string provider, string key, string fallback) => (Config[$"Costs:{provider}:{key}"] is { Length: > 0 } u ? u : fallback).TrimEnd('/');
}

/// <summary>What one sync read from a provider. The ranges say which stored lines it replaces.</summary>
public sealed class SyncBatch
{
    public List<CostLine> Costs { get; } = [];
    public List<UsageLine> Usage { get; } = [];
    public List<CostResource> Resources { get; } = [];
    public List<CostActivity> Activities { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Days whose cost lines this batch replaces (null: keeps stored lines).</summary>
    public (DateOnly From, DateOnly To)? CostRange { get; set; }
    /// <summary>Buckets whose usage lines this batch replaces, per granularity.</summary>
    public Dictionary<string, (DateTimeOffset From, DateTimeOffset To)> UsageRanges { get; } = [];
    public JsonObject? State { get; set; }
    public Dictionary<string, string?> Account { get; } = [];

    public void Cost(string service, string sku, DateOnly day, decimal costUsd, decimal grossUsd = 0, decimal creditsUsd = 0,
        string? resourceType = null, string? resourceId = null, string? resourceName = null, string? model = null, string? region = null,
        decimal quantity = 0, string? unit = null, string currency = "USD", decimal? costOriginal = null, object? dims = null) =>
        Costs.Add(new CostLine
        {
            Day = day, Service = Trim(service, "—"), Sku = Trim(sku, ""), CostUsd = costUsd, GrossUsd = grossUsd == 0 && creditsUsd == 0 ? costUsd : grossUsd,
            CreditsUsd = creditsUsd, ResourceType = resourceType, ResourceId = Trim(resourceId), ResourceName = Trim(resourceName), Model = Trim(model),
            Region = Trim(region), Quantity = quantity, Unit = Trim(unit), Currency = currency, CostOriginal = costOriginal ?? costUsd,
            DimensionsJson = dims is null ? "{}" : Shared.Json.Serialize(dims),
        });

    public void Use(DateTimeOffset bucket, string granularity, string metric, string unit, decimal value, string? service = null,
        string? resourceType = null, string? resourceId = null, string? resourceName = null, string? model = null, object? dims = null)
    {
        if (value == 0) return;
        Usage.Add(new UsageLine
        {
            BucketStart = bucket, Granularity = granularity, Metric = metric, Unit = unit, Value = value, Service = Trim(service),
            ResourceType = resourceType, ResourceId = Trim(resourceId), ResourceName = Trim(resourceName), Model = Trim(model),
            DimensionsJson = dims is null ? "{}" : Shared.Json.Serialize(dims),
        });
    }

    public CostResource Resource(string kind, string externalId, string name)
    {
        var existing = Resources.FirstOrDefault(r => r.Kind == kind && r.ExternalId == externalId);
        if (existing is not null) return existing;
        var r = new CostResource { Kind = kind, ExternalId = Trim(externalId, "?")!, Name = Trim(name, externalId)! };
        Resources.Add(r);
        return r;
    }

    public void Activity(string externalId, DateTimeOffset at, string kind, string title, string? resource = null, string? actor = null,
        string? status = null, long? durationMs = null, decimal? costUsd = null, string? url = null, object? details = null) =>
        Activities.Add(new CostActivity
        {
            ExternalId = Trim(externalId, Guid.NewGuid().ToString("N"))!, OccurredAt = at, Kind = kind, Title = Trim(title, kind)!, ResourceName = Trim(resource),
            Actor = Trim(actor), Status = Trim(status), DurationMs = durationMs, CostUsd = costUsd, Url = Trim(url),
            DetailsJson = details is null ? "{}" : Shared.Json.Serialize(details),
        });

    /// <summary>Runs an optional part; a failure becomes a warning instead of failing the whole sync.</summary>
    public async Task OptionalAsync(string part, Func<Task> work)
    {
        try { await work(); }
        catch (CostSourceException ex) { Warnings.Add($"{part}: {ex.Message}"); }
        catch (HttpRequestException ex) { Warnings.Add($"{part}: {ex.Message}"); }
        catch (TaskCanceledException) { Warnings.Add($"{part}: hết thời gian chờ"); }
    }

    private static string? Trim(string? s, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        s = s.Trim();
        return s.Length > 500 ? s[..500] : s;
    }
}

public interface ICostSource
{
    string Provider { get; }
    /// <summary>required, optional (GCP can use the VM's own service account) or none.</summary>
    string Secret { get; }
    string[] Settings { get; }
    string[] RequiredSettings { get; }
    /// <summary>Checks the credential and returns what the account is.</summary>
    Task<Dictionary<string, string?>> TestAsync(CostSourceContext ctx);
    Task SyncAsync(CostSourceContext ctx, SyncBatch batch);
}

public static class Http
{
    public static async Task<JsonNode> SendAsync(HttpClient http, HttpMethod method, string url, Action<HttpRequestHeaders>? headers, CancellationToken ct, HttpContent? body = null, string provider = "")
    {
        using var req = new HttpRequestMessage(method, url) { Content = body };
        headers?.Invoke(req.Headers);
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw Error(provider, res.StatusCode, text);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) ?? new JsonObject(); }
        catch (System.Text.Json.JsonException) { return ParseLines(text); }
    }

    public static Task<JsonNode> GetAsync(HttpClient http, string url, Action<HttpRequestHeaders>? headers, CancellationToken ct, string provider = "") =>
        SendAsync(http, HttpMethod.Get, url, headers, ct, null, provider);

    /// <summary>Newline-delimited JSON (FOCUS exports) as an array.</summary>
    public static JsonArray ParseLines(string text)
    {
        var arr = new JsonArray();
        foreach (var line in text.Split('\n'))
            if (line.Trim() is { Length: > 0 } l && l[0] == '{') arr.Add(JsonNode.Parse(l));
        return arr;
    }

    public static CostSourceException Error(string provider, HttpStatusCode status, string body)
    {
        var detail = ExtractMessage(body);
        return (int)status switch
        {
            401 => new("unauthorized", $"Khóa không hợp lệ hoặc đã bị thu hồi{Suffix(detail)}", 401),
            403 => new("forbidden", $"Khóa không đủ quyền cho thao tác này{Suffix(detail)}", 403),
            404 => new("not_found", $"Không tìm thấy (sai mã tài khoản/bảng, hoặc tính năng không có ở gói này){Suffix(detail)}", 404),
            429 => new("rate_limited", "Dịch vụ đang giới hạn số lần gọi; lần đồng bộ sau sẽ thử lại.", 429),
            >= 500 => new("unavailable", $"{provider} tạm lỗi ({(int)status}); lần đồng bộ sau sẽ thử lại.", (int)status),
            _ => new("request_failed", $"Yêu cầu bị từ chối ({(int)status}){Suffix(detail)}", (int)status),
        };
    }

    private static string Suffix(string? d) => string.IsNullOrWhiteSpace(d) ? "." : $": {d}";

    private static string? ExtractMessage(string body)
    {
        try
        {
            var n = JsonNode.Parse(body);
            var m = n?["error"]?["message"] ?? n?["error"] as JsonNode ?? n?["message"];
            var s = m is JsonValue v ? v.ToString() : m?["message"]?.ToString();
            return s is null ? null : s.Length > 300 ? s[..300] : s;
        }
        catch { return body.Length > 0 ? body[..Math.Min(200, body.Length)] : null; }
    }

    public static string Q(string s) => Uri.EscapeDataString(s);
    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z";
}

public static class J
{
    public static string? S(JsonNode? n) => n is JsonValue v ? v.ToString() : null;

    public static decimal D(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var f)) return (decimal)f;
        if (v.TryGetValue<long>(out var l)) return l;
        return decimal.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0;
    }

    public static long L(JsonNode? n) => (long)D(n);

    public static DateTimeOffset? T(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var ms)) return ms > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.FromUnixTimeSeconds(ms);
        return DateTimeOffset.TryParse(v.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    }

    public static DateOnly Day(DateTimeOffset t) => DateOnly.FromDateTime(t.UtcDateTime);
    public static IEnumerable<JsonNode> Arr(JsonNode? n) => (n as JsonArray)?.Where(x => x is not null).Select(x => x!) ?? [];
}

public static class Bodies
{
    public static StringContent Json(object body) => new(Shared.Json.Serialize(body), Encoding.UTF8, "application/json");
    public static FormUrlEncodedContent Form(Dictionary<string, string> f) => new(f);
}
