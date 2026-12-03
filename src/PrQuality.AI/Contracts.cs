using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using PrQuality.Shared;

namespace PrQuality.AI;

/// <summary>
/// The AI answered, but not as the app needs (wrong shape, missing parts, references that do not exist), even after being
/// asked to correct itself. Nothing of the answer is used: the caller marks its work as failed with these reasons.
/// </summary>
public sealed class AiOutputException(string role, IReadOnlyList<string> errors, int attempts)
    : Exception($"AI ({role}) trả kết quả không hợp lệ sau {attempts} lần: {string.Join("; ", errors.Take(5))}")
{
    public string Role { get; } = role;
    public IReadOnlyList<string> Errors { get; } = errors;
    public int Attempts { get; } = attempts;
}

/// <summary>A valid answer and the calls it took (the first, plus any corrections the app asked for).</summary>
public sealed record StructuredResult<T>(T Value, AgentResult Last, int Attempts, IReadOnlyList<Guid> RunIds);

/// <summary>
/// The JSON contract of an agent's answer, built from a C# record: every property is required (null allowed only where the
/// type is nullable), objects take no other properties, and [AllowedValues] lists the only values a string may take. The
/// same schema is sent to the provider (structured outputs) and checked by the app.
/// </summary>
public static class AiSchema
{
    private static readonly NullabilityInfoContext Nullability = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, JsonObject> Cache = new();

    public static JsonObject For<T>() => (JsonObject)Cache.GetOrAdd(typeof(T), t => Build(t, false)).DeepClone();
    public static JsonObject For(Type t) => (JsonObject)Cache.GetOrAdd(t, x => Build(x, false)).DeepClone();

    /// <summary>The instruction that goes with the schema in the prompt (providers without structured outputs follow it too).</summary>
    public static string Instruction(JsonObject schema) =>
        "Answer with exactly one JSON object that matches this JSON Schema, and nothing else (no Markdown, no text before or after it). " +
        "Every listed property is required; use null only where the schema allows it; use only the listed values for enum fields.\n" +
        schema.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    private static JsonObject Build(Type t, bool nullable)
    {
        JsonObject Wrap(JsonObject s) => nullable ? new JsonObject { ["anyOf"] = new JsonArray(s, new JsonObject { ["type"] = "null" }) } : s;
        var u = Nullable.GetUnderlyingType(t);
        if (u is not null) return Build(u, true);
        if (t == typeof(string)) return Wrap(new JsonObject { ["type"] = "string" });
        if (t == typeof(bool)) return Wrap(new JsonObject { ["type"] = "boolean" });
        if (t == typeof(int) || t == typeof(long)) return Wrap(new JsonObject { ["type"] = "integer" });
        if (t == typeof(double) || t == typeof(decimal) || t == typeof(float)) return Wrap(new JsonObject { ["type"] = "number" });
        if (t == typeof(JsonElement) || t == typeof(object) || typeof(IDictionary).IsAssignableFrom(t))
            throw new InvalidOperationException($"{t.Name}: free-form values cannot be part of an AI contract; give them a shape.");
        var element = t.IsArray ? t.GetElementType() : t.IsGenericType && typeof(IEnumerable).IsAssignableFrom(t) ? t.GetGenericArguments()[0] : null;
        if (element is not null) return Wrap(new JsonObject { ["type"] = "array", ["items"] = Build(element, false) });

        var props = new JsonObject();
        var required = new JsonArray();
        var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite || ctor?.GetParameters().Any(x => x.Name == p.Name) == true))
        {
            if (p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is not null) continue;
            var name = JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            var info = Nullability.Create(p);
            var isNull = info.ReadState == NullabilityState.Nullable || Nullable.GetUnderlyingType(p.PropertyType) is not null;
            var s = Build(Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType, false);
            if (p.GetCustomAttribute<AllowedValuesAttribute>() is { } allowed) s["enum"] = new JsonArray(allowed.Values.Select(v => (JsonNode)JsonValue.Create(v?.ToString())!).ToArray());
            if (p.GetCustomAttribute<DescriptionAttribute>() is { } d) s["description"] = d.Description;
            props[name] = isNull ? new JsonObject { ["anyOf"] = new JsonArray(s, new JsonObject { ["type"] = "null" }) } : s;
            required.Add(name);
        }
        return Wrap(new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false });
    }

    /// <summary>
    /// Development stand-ins only: reshapes a fixture's JSON to the schema (drops unknown fields, fills a missing one with null,
    /// an empty list or an empty string). It changes the shape, not the content: the app's own rules still check the answer.
    /// </summary>
    public static JsonNode? Conform(JsonNode? value, JsonObject schema)
    {
        if (schema["anyOf"] is JsonArray any)
        {
            if (value is null) return null;
            var notNull = any.OfType<JsonObject>().First(o => o["type"]?.GetValue<string>() != "null");
            return Conform(value, notNull);
        }
        switch (schema["type"]?.GetValue<string>())
        {
            case "array": return new JsonArray((value as JsonArray ?? []).Select(x => Conform(x?.DeepClone(), (JsonObject)schema["items"]!)).ToArray());
            case "object":
                var src = value as JsonObject ?? [];
                var o = new JsonObject();
                foreach (var (k, ps) in (JsonObject)schema["properties"]!)
                {
                    var match = src.FirstOrDefault(x => string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase)).Value;
                    o[k] = Conform(match?.DeepClone(), (JsonObject)ps!) ?? (ps!["anyOf"] is not null ? null : ps!["type"]?.GetValue<string>() switch
                    {
                        "array" => new JsonArray(), "string" => "", "boolean" => false, "integer" or "number" => 0, "object" => Conform(null, (JsonObject)ps!), _ => null,
                    });
                }
                return o;
            case "string": return value is JsonValue v && v.TryGetValue<string>(out var str) ? str : value is null ? null : JsonValue.Create(value.ToJsonString());
            default: return value?.DeepClone();
        }
    }

    /// <summary>What does not match the schema in a parsed answer (paths like findings[2].severity).</summary>
    public static List<string> Check(JsonElement value, JsonObject schema, string path = "$")
    {
        var errors = new List<string>();
        if (schema["anyOf"] is JsonArray any)
        {
            var options = any.OfType<JsonObject>().ToList();
            if (options.Any(o => Check(value, o, path).Count == 0)) return errors;
            var notNull = options.FirstOrDefault(o => o["type"]?.GetValue<string>() != "null");
            return notNull is null ? [$"{path}: không đúng kiểu"] : Check(value, notNull, path);
        }
        switch (schema["type"]?.GetValue<string>())
        {
            case "null": if (value.ValueKind != JsonValueKind.Null) errors.Add($"{path}: phải là null"); break;
            case "string":
                if (value.ValueKind != JsonValueKind.String) { errors.Add($"{path}: phải là chuỗi"); break; }
                if (schema["enum"] is JsonArray e && !e.Select(x => x?.GetValue<string>()).Contains(value.GetString()))
                    errors.Add($"{path}: giá trị \"{value.GetString()}\" không hợp lệ, chỉ được dùng {string.Join(" | ", e.Select(x => x?.GetValue<string>()))}");
                break;
            case "boolean": if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) errors.Add($"{path}: phải là true/false"); break;
            case "integer": if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out _)) errors.Add($"{path}: phải là số nguyên"); break;
            case "number": if (value.ValueKind != JsonValueKind.Number) errors.Add($"{path}: phải là số"); break;
            case "array":
                if (value.ValueKind != JsonValueKind.Array) { errors.Add($"{path}: phải là mảng"); break; }
                var i = 0;
                foreach (var item in value.EnumerateArray()) errors.AddRange(Check(item, (JsonObject)schema["items"]!, $"{path}[{i++}]"));
                break;
            case "object":
                if (value.ValueKind != JsonValueKind.Object) { errors.Add($"{path}: phải là object"); break; }
                var props = (JsonObject)schema["properties"]!;
                foreach (var r in ((JsonArray)schema["required"]!).Select(x => x!.GetValue<string>()))
                    if (!value.TryGetProperty(r, out _)) errors.Add($"{path}.{r}: thiếu trường bắt buộc");
                foreach (var p in value.EnumerateObject())
                {
                    if (props[p.Name] is JsonObject ps) errors.AddRange(Check(p.Value, ps, $"{path}.{p.Name}"));
                    else errors.Add($"{path}.{p.Name}: trường không có trong mẫu");
                }
                break;
        }
        return errors;
    }

    /// <summary>
    /// The answer's JSON: the whole text (structured outputs), else a ```json fenced block, else the outermost object.
    /// Null when there is none.
    /// </summary>
    public static JsonElement? Extract(string text)
    {
        var t = text.Trim();
        static JsonElement? Try(string s) { try { using var d = JsonDocument.Parse(s); return d.RootElement.Clone(); } catch (JsonException) { return null; } }
        if (t.StartsWith('{') && Try(t) is { ValueKind: JsonValueKind.Object } whole) return whole;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"```(?:json)?[ \t]*\r?\n(?<j>[\s\S]*?)\r?\n[ \t]*```"))
            if (Try(m.Groups["j"].Value) is { ValueKind: JsonValueKind.Object } fenced) return fenced;
        var start = t.IndexOf('{'); var end = t.LastIndexOf('}');
        return start >= 0 && end > start && Try(t[start..(end + 1)]) is { ValueKind: JsonValueKind.Object } outer ? outer : null;
    }
}

public static class AgentRunnerContracts
{
    /// <summary>
    /// Runs an agent whose answer must follow the contract <typeparamref name="T"/>: the schema goes to the provider and into the
    /// prompt; the answer is checked against it and against <paramref name="validate"/> (the app's own rules: files exist, edits
    /// apply, every requirement has a verdict…). A rejected answer goes back to the AI with the exact reasons, up to
    /// AI:MaxRepairs times (default 2); after that <see cref="AiOutputException"/> is thrown and nothing is used.
    /// </summary>
    public static async Task<StructuredResult<T>> RunStructuredAsync<T>(this AgentRunner runner, Guid orgId, Guid? repoId, AgentRole role, string system, string user,
        object? context, IEnumerable<string> sources, CancellationToken ct, AgentCallOptions? options = null, Func<T, IReadOnlyList<string>>? validate = null, int? maxRepairs = null)
        where T : class =>
        await runner.RunStructuredAsync<T>(orgId, repoId, role, system, user, context, sources, ct, options,
            validate is null ? null : v => Task.FromResult(validate(v)), maxRepairs);

    /// <inheritdoc cref="RunStructuredAsync{T}(AgentRunner, Guid, Guid?, AgentRole, string, string, object?, IEnumerable{string}, CancellationToken, AgentCallOptions?, Func{T, IReadOnlyList{string}}?, int?)"/>
    public static async Task<StructuredResult<T>> RunStructuredAsync<T>(this AgentRunner runner, Guid orgId, Guid? repoId, AgentRole role, string system, string user,
        object? context, IEnumerable<string> sources, CancellationToken ct, AgentCallOptions? options, Func<T, Task<IReadOnlyList<string>>>? validate, int? maxRepairs = null)
        where T : class
    {
        var schema = AiSchema.For<T>();
        var fullSystem = system + "\n\n" + AiSchema.Instruction(schema);
        var repairs = Math.Clamp(maxRepairs ?? runner.MaxRepairs, 0, 5);
        var ids = new List<Guid>();
        var prompt = user;
        IReadOnlyList<string> errors = [];
        for (var attempt = 1; attempt <= repairs + 1; attempt++)
        {
            var res = await runner.RunAsync(orgId, repoId, role, fullSystem, prompt, context is IRepairableContext rc ? rc.ForAttempt(attempt, errors) : context, sources, ct,
                options: (options ?? new AgentCallOptions()) with { OutputSchema = schema });
            ids.Add(res.RunId);
            errors = Read<T>(res.Text, schema, null, out var value);
            if (errors.Count == 0 && validate is not null) errors = await validate(value!);
            if (errors.Count == 0) return new StructuredResult<T>(value!, res, attempt, ids);
            await runner.RecordRejectedAsync(res.RunId, errors, attempt <= repairs, ct);
            var previous = res.Text.Length > 6000 ? res.Text[..6000] + "…" : res.Text;
            prompt = user + "\n\n---\nYour previous answer was rejected by the application for these reasons:\n" + string.Join("\n", errors.Take(20).Select(e => "- " + e)) +
                "\n\nYour previous answer was:\n" + previous + "\n\nAnswer again with the complete, corrected JSON object only, following the schema and every rule above.";
        }
        throw new AiOutputException(role.Name, errors, repairs + 1);
    }

    /// <summary>Errors of one answer against the schema and the app's rules (empty when it is valid).</summary>
    public static IReadOnlyList<string> Read<T>(string text, JsonObject schema, Func<T, IReadOnlyList<string>>? validate, out T? value) where T : class
    {
        value = null;
        if (AiSchema.Extract(text) is not { } json) return ["Không có JSON hợp lệ trong câu trả lời (phải là đúng một object JSON theo mẫu)."];
        var errors = AiSchema.Check(json, schema);
        if (errors.Count > 0) return errors;
        try { value = json.Deserialize<T>(Json.Options); }
        catch (JsonException ex) { return [$"JSON không khớp mẫu: {ex.Message}"]; }
        if (value is null) return ["JSON rỗng."];
        return validate?.Invoke(value) ?? [];
    }
}

/// <summary>A fixture context may answer differently on a correction attempt (tests use it to check the repair loop).</summary>
public interface IRepairableContext { object ForAttempt(int attempt, IReadOnlyList<string> previousErrors); }
