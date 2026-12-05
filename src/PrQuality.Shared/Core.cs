using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrQuality.Shared;

/// <summary>Business error mapped to <c>{ error: { code, message } }</c> by the API host.</summary>
public sealed class AppException(int status, string code, string message, object? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object? Details { get; } = details;

    /// <summary>Same response for "missing" and "forbidden" so a denied caller learns nothing about the resource.</summary>
    public static AppException NotFoundOrForbidden(string kind = "resource") =>
        new(404, "not_found_or_forbidden", $"Không thể mở {kind}. Mục này không tồn tại hoặc bạn không còn quyền truy cập.");
    public static AppException BadRequest(string code, string message, object? details = null) => new(400, code, message, details);
    public static AppException Conflict(string code, string message, object? details = null) => new(409, code, message, details);
    public static AppException Forbidden(string code, string message, object? details = null) => new(403, code, message, details);
    public static AppException Unauthorized() => new(401, "unauthenticated", "Phiên đăng nhập đã hết hạn hoặc chưa đăng nhập.");
}

public enum AuthKind { GitHub, Password }

public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    Guid UserId { get; }
    Guid OrgId { get; }
    Guid SessionId { get; }
    AuthKind AuthKind { get; }
    string DisplayName { get; }
    IReadOnlyCollection<string> Roles { get; }
}

public sealed class CurrentUserAccessor : ICurrentUser
{
    public bool IsAuthenticated { get; set; }
    public Guid UserId { get; set; }
    public Guid OrgId { get; set; }
    public Guid SessionId { get; set; }
    public AuthKind AuthKind { get; set; }
    public string DisplayName { get; set; } = "";
    public IReadOnlyCollection<string> Roles { get; set; } = Array.Empty<string>();

    public void EnsureAuthenticated() { if (!IsAuthenticated) throw AppException.Unauthorized(); }
}

public interface IClock { DateTimeOffset UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Deserialize<T>(string? json, T fallback) =>
        string.IsNullOrWhiteSpace(json) ? fallback : JsonSerializer.Deserialize<T>(json, Options) ?? fallback;
}

public static class Hashing
{
    public static string Sha256Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Sha256Hex(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
    /// <summary>Hash of JSON with keys sorted recursively (PostgreSQL jsonb reorders keys and whitespace).</summary>
    public static string CanonicalJsonHash(string json)
    {
        static System.Text.Json.Nodes.JsonNode? Canon(System.Text.Json.Nodes.JsonNode? n) => n switch
        {
            System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, Canon(kv.Value?.DeepClone())))),
            System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray(a.Select(x => Canon(x?.DeepClone())).ToArray()),
            _ => n?.DeepClone(),
        };
        var node = string.IsNullOrWhiteSpace(json) ? null : System.Text.Json.Nodes.JsonNode.Parse(json);
        return Sha256Hex(Canon(node)?.ToJsonString() ?? "null");
    }

    public static string NewToken(int bytes = 32) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Resolves secret references (never stored in DB). Dev: configuration "Secrets:{name}"; prod: Secret Manager adapter.</summary>
public interface ISecretStore { string? Get(string? secretRef); }

/// <summary>Writes an audit entry for every action that affects a repository or settings.</summary>
public interface IAuditSink
{
    Task WriteAsync(string action, string targetType, string? targetId, object? details = null, Guid? repoId = null, CancellationToken ct = default);
}

public interface IUsageMeter
{
    Task RecordAsync(Guid orgId, string kind, decimal quantity, decimal costUsd, string? provider = null, string? model = null, Guid? repoId = null, Guid? agentRunId = null, CancellationToken ct = default);
    /// <summary>Throws 429 quota_exceeded when the org (or repo) already spent its budget for the kind.</summary>
    Task EnsureWithinQuotaAsync(Guid orgId, string kind, Guid? repoId = null, CancellationToken ct = default);
}

/// <summary>In-process wake-up signal (SSE tails, job worker). The database stays the source of truth.</summary>
public sealed class Notifier
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<TaskCompletionSource>> _waiters = new();

    public Task WaitAsync(string topic, TimeSpan timeout, CancellationToken ct) => Task.WhenAny(Next(topic), Task.Delay(timeout, ct));

    /// <summary>Completes on the next publish of the topic. Take it before reading, so nothing published meanwhile is missed.</summary>
    public Task Next(string topic)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_waiters.TryGetValue(topic, out var list)) _waiters[topic] = list = new();
            list.Add(tcs);
        }
        return tcs.Task;
    }

    public void Publish(string topic)
    {
        List<TaskCompletionSource>? list;
        lock (_gate) { _waiters.Remove(topic, out list); }
        if (list is null) return;
        foreach (var t in list) t.TrySetResult();
    }
}
