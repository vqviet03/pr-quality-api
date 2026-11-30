using System.Text.RegularExpressions;

namespace PrQuality.Projects.Code;

/// <summary>One normalized source line that carries code (blank lines, comments and lone braces are dropped).</summary>
public sealed record CodeLine(int Line, string Normalized, bool IsImport);

/// <summary>A run of <see cref="Fingerprints.K"/> significant lines starting at <see cref="StartLine"/> and ending at <see cref="EndLine"/>.</summary>
public sealed record Shingle(long Hash, int StartLine, int EndLine, int Index);

/// <summary>
/// Language-independent clone fingerprints (the approach of MOSS / jscpd): lines are normalized so renamed identifiers,
/// literals, spacing and comments do not matter; every run of K significant lines is hashed, and winnowing keeps the
/// minimum hash of every W consecutive runs. Any shared sequence of at least K + W - 1 significant lines is guaranteed
/// to share at least one kept hash.
/// </summary>
public static partial class Fingerprints
{
    public const int K = 4, W = 3;
    /// <summary>Copies shorter than this many significant lines are not reported.</summary>
    public const int MinCloneLines = K + W - 1;

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "default", "break", "continue", "return", "yield", "throw", "try", "catch",
        "finally", "new", "delete", "typeof", "instanceof", "in", "of", "is", "as", "await", "async", "function", "class", "interface", "struct",
        "enum", "record", "const", "let", "var", "val", "def", "fn", "func", "lambda", "public", "private", "protected", "internal", "static",
        "readonly", "sealed", "abstract", "override", "virtual", "export", "import", "from", "using", "namespace", "package", "extends",
        "implements", "this", "self", "super", "base", "null", "nil", "None", "true", "false", "True", "False", "void", "int", "long", "string",
        "bool", "boolean", "float", "double", "decimal", "char", "byte", "object", "and", "or", "not", "pass", "with", "elif", "except", "raise",
        "go", "defer", "select", "chan", "map", "type", "where", "get", "set", "init", "out", "ref", "params", "unsafe", "fixed", "lock",
    };

    [GeneratedRegex(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`")] private static partial Regex Strings();
    [GeneratedRegex(@"\b\d[\d_]*(\.\d+)?([eE][+-]?\d+)?[a-zA-Z]*\b|\b0x[0-9a-fA-F]+\b")] private static partial Regex Numbers();
    [GeneratedRegex(@"[A-Za-z_$][A-Za-z0-9_$]*|[^\sA-Za-z0-9_$]")] private static partial Regex Tokens();
    [GeneratedRegex(@"^\s*(import\b|using\b|from\b.+\bimport\b|#include\b|require\(|const\s+\w+\s*=\s*require\(|package\b)")] private static partial Regex ImportLine();

    /// <summary>Splits <paramref name="content"/> into normalized significant lines (1-based line numbers).</summary>
    public static List<CodeLine> Normalize(string content)
    {
        var result = new List<CodeLine>();
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var inBlock = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (inBlock)
            {
                var end = line.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0) continue;
                line = line[(end + 2)..];
                inBlock = false;
            }
            line = Strings().Replace(line, "\"\"");
            var start = line.IndexOf("/*", StringComparison.Ordinal);
            while (start >= 0)
            {
                var end = line.IndexOf("*/", start + 2, StringComparison.Ordinal);
                if (end < 0) { line = line[..start]; inBlock = true; break; }
                line = line[..start] + " " + line[(end + 2)..];
                start = line.IndexOf("/*", StringComparison.Ordinal);
            }
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("//") || trimmed.StartsWith('#') && !trimmed.StartsWith("#include") || trimmed.StartsWith("--") || trimmed.StartsWith("<!--")) continue;
            var slash = line.IndexOf("//", StringComparison.Ordinal);
            if (slash >= 0 && !line[..slash].EndsWith(':')) line = line[..slash];   // keep URLs (http://)
            var isImport = ImportLine().IsMatch(line);
            line = Numbers().Replace(line, "0");
            var tokens = Tokens().Matches(line).Select(m => m.Value).Select(t => char.IsLetter(t[0]) || t[0] is '_' or '$' ? Keywords.Contains(t) ? t : "$" : t).ToList();
            // Lines like "}", "});" or "else {" carry no shape of their own.
            if (tokens.Count < 3 && !tokens.Any(t => Keywords.Contains(t) && t is not ("else" or "try" or "finally" or "do"))) continue;
            result.Add(new CodeLine(i + 1, string.Join(' ', tokens), isImport));
        }
        return result;
    }

    /// <summary>All runs of K significant lines. Runs made mostly of import lines are skipped: every file has them.</summary>
    public static List<Shingle> Shingles(IReadOnlyList<CodeLine> lines)
    {
        var result = new List<Shingle>();
        for (var i = 0; i + K <= lines.Count; i++)
        {
            var window = lines.Skip(i).Take(K).ToList();
            if (window.Count(l => l.IsImport) * 2 >= K) continue;
            result.Add(new Shingle(Hash(string.Join('\n', window.Select(l => l.Normalized))), window[0].Line, window[^1].Line, i));
        }
        return result;
    }

    /// <summary>Winnowing: the minimum hash of every W consecutive shingles (rightmost on ties), each kept once.</summary>
    public static List<Shingle> Winnow(IReadOnlyList<Shingle> shingles)
    {
        if (shingles.Count <= W) return shingles.ToList();
        var kept = new List<Shingle>();
        Shingle? last = null;
        for (var i = 0; i + W <= shingles.Count; i++)
        {
            var min = shingles[i];
            for (var j = i + 1; j < i + W; j++) if (shingles[j].Hash <= min.Hash) min = shingles[j];
            if (!ReferenceEquals(min, last)) { kept.Add(min); last = min; }
        }
        return kept;
    }

    /// <summary>64-bit FNV-1a (stable across processes, unlike string.GetHashCode).</summary>
    public static long Hash(string s)
    {
        unchecked
        {
            var h = 14695981039346656037UL;
            foreach (var c in s) { h ^= c; h *= 1099511628211UL; }
            return (long)h;
        }
    }

    public static long NameHash(string name) => Hash("sym:" + name);
}
