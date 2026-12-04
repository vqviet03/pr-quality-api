using System.Text.RegularExpressions;
using PrQuality.Shared;

namespace PrQuality.Execution;

public sealed record RunboxInput(string Name, string Kind, string Reason);

/// <summary>Inputs resolved for one private launch. Only their names are retained in activity.</summary>
public sealed class RunboxTrial
{
    private readonly Dictionary<string, RunboxInput> fields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Guid> revisions = new(StringComparer.Ordinal);

    private static readonly Regex EnvName = new(@"^[A-Z][A-Z0-9_]{0,79}$", RegexOptions.CultureInvariant);
    private static readonly Regex Sensitive = new(@"SECRET|TOKEN|PASSWORD|PASSWD|PRIVATE|CREDENTIAL|(?:^|_)KEY(?:_|$)|(?:^|_)DSN(?:_|$)|DATABASE_URL", RegexOptions.IgnoreCase);
    private static readonly Regex Example = new(@"^\.env(?:\.[\w-]+)?\.(?:example|sample|template)$");
    private static readonly Regex Assignment = new(@"(?m)^\s*(?:export\s+)?([A-Z][A-Z0-9_]{0,79})\s*=");
    private static readonly Regex MissingName = new(
        @"(?:(?i:missing(?: required)?(?: environment)? (?:variable|env))(?::|\s)+['""]?([A-Z][A-Z0-9_]{2,79})|\b([A-Z][A-Z0-9_]{2,79})\b\s+(?i:is required|is missing|must be set|is not defined))",
        RegexOptions.CultureInvariant);

    public static bool ValidName(string name) => EnvName.IsMatch(name) &&
        name is not ("PORT" or "PATH" or "HOME" or "HOST" or "NODE_OPTIONS" or "BASH_ENV" or "ENV" or "SHELLOPTS") &&
        !name.StartsWith("PRQ_", StringComparison.Ordinal) && !name.StartsWith("LD_", StringComparison.Ordinal) &&
        !name.StartsWith("GIT_", StringComparison.Ordinal);

    private static string Kind(string name)
    {
        if (name.StartsWith("NEXT_PUBLIC_", StringComparison.Ordinal) || name.StartsWith("VITE_", StringComparison.Ordinal) ||
            name.StartsWith("REACT_APP_", StringComparison.Ordinal) || name.StartsWith("PUBLIC_", StringComparison.Ordinal)) return "public";
        if (Sensitive.IsMatch(name)) return "secret";
        return name.EndsWith("_URL", StringComparison.Ordinal) || name.EndsWith("_ORIGIN", StringComparison.Ordinal) ? "url" : "text";
    }

    public void Add(IEnumerable<string> names, string reason)
    {
        foreach (var name in names.Where(ValidName).Distinct())
        {
            if (fields.Count == 40) break;
            fields.TryAdd(name, new(name, Kind(name), reason));
        }
    }

    public void Discover(Dictionary<string, string> files, IEnumerable<string> suggestedNames)
    {
        Add(files.Where(f => Example.IsMatch(f.Key.Split('/')[^1]))
            .SelectMany(f => Assignment.Matches(f.Value).Select(m => m.Groups[1].Value)), "example");
        Add(suggestedNames, "profile");
    }

    public static List<string> MissingIn(string log) =>
        MissingName.Matches(log).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Where(ValidName).Distinct().ToList();

    public IReadOnlyList<RunboxInput> Fields => fields.Values.ToList();
    public IReadOnlyList<string> AuthInputs => fields.Values
        .Where(f => values.ContainsKey(f.Name) && (f.Kind is "secret" or "url" || Sensitive.IsMatch(f.Name) || f.Name.EndsWith("_URL", StringComparison.Ordinal)))
        .Select(f => f.Name).ToList();

    public void UseSaved(string name, string value, Guid revision)
    {
        if (!fields.ContainsKey(name)) return;
        values[name] = value;
        revisions[name] = revision;
    }

    public Guid? ForgetSaved(string name)
    {
        values.Remove(name);
        return revisions.Remove(name, out var revision) ? revision : null;
    }

    public IReadOnlyList<RunboxInput> Missing() => fields.Values.Where(f => !values.ContainsKey(f.Name)).ToList();

    public void Supply(Dictionary<string, string> inputs)
    {
        if (inputs.Count > 40) throw AppException.BadRequest("runbox_inputs_limit", "Tối đa 40 biến cho một lần cung cấp.");
        foreach (var (name, value) in inputs)
        {
            if (!fields.ContainsKey(name) || string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Contains('\0'))
                throw AppException.BadRequest("runbox_input_invalid", "Chỉ cung cấp giá trị hợp lệ cho các biến được yêu cầu.");
        }
        foreach (var pair in inputs) values[pair.Key] = pair.Value;
    }

    public RuntimeConfig ConfigureProfile(RuntimeConfig rc, Dictionary<string, string> files, IEnumerable<string> required)
    {
        var mocks = rc.Env.Where(pair => new[] { "{{mock}}", "{{backend}}", "{{backendPath}}", "{{databaseUrl}}", "{{databasePath}}" }
            .Any(pair.Value.Contains)).Select(pair => pair.Key).ToList();
        var credentials = rc.Env.Keys.Where(key => Sensitive.IsMatch(key)).ToList();
        Discover(files, required.Concat(mocks).Concat(rc.SecretEnv.Keys).Concat(credentials));
        return rc.With(c =>
        {
            c.Mocks = [];
            c.LocalStack = null;
            c.SecretEnv = [];
            c.ResolvedSecrets = [];
            c.BrowserRoles = [];
            c.CachePaths = [];
            foreach (var key in mocks.Concat(credentials)) c.Env.Remove(key);
            foreach (var key in c.Env.Keys.Where(key => key.EndsWith("USE_MOCK", StringComparison.Ordinal) || key.EndsWith("ENABLE_MOCK", StringComparison.Ordinal)).ToList())
                c.Env[key] = "false";
        });
    }

    public RuntimeConfig ForBoot(RuntimeConfig rc) => rc.With(c =>
    {
        c.Mocks = [];
        c.LocalStack = null;
        c.SecretEnv = [];
        foreach (var (name, value) in values)
            if (fields[name].Kind != "public") c.ResolvedSecrets[name] = value;
            else c.Env[name] = value;
    });

    public string Redact(string text)
    {
        foreach (var value in values.Where(p => p.Value.Length >= 4 || fields[p.Key].Kind == "secret").Select(p => p.Value).Distinct().OrderByDescending(v => v.Length))
            text = text.Replace(value, "[ẩn]", StringComparison.Ordinal);
        return text;
    }
}
