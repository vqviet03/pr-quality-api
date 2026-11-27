using System.Text;

namespace PrQuality.Shared.Text;

public sealed record FileChange(string Path, string? Before, string? After);

public sealed record DiffLine(string Kind, int? OldLine, int? NewLine, string Text); // Kind: context|add|del

/// <summary>Line diff (LCS) used for draft patches, Code &amp; diff tab and patch hashing.</summary>
public static class LineDiff
{
    public static string[] Lines(string? s) => string.IsNullOrEmpty(s) ? [] : s.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    public static List<DiffLine> Diff(string? before, string? after)
    {
        var a = Lines(before); var b = Lines(after);
        int n = a.Length, m = b.Length;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var result = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[x] == b[y]) { result.Add(new("context", x + 1, y + 1, a[x])); x++; y++; }
            else if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y])) { result.Add(new("add", null, y + 1, b[y])); y++; }
            else { result.Add(new("del", x + 1, null, a[x])); x++; }
        }
        return result;
    }

    public static string UnifiedPatch(IEnumerable<FileChange> changes, int context = 3)
    {
        var sb = new StringBuilder();
        foreach (var c in changes.OrderBy(c => c.Path, StringComparer.Ordinal))
        {
            var lines = Diff(c.Before, c.After);
            if (lines.All(l => l.Kind == "context")) continue;
            sb.Append("--- ").Append(c.Before is null ? "/dev/null" : "a/" + c.Path).Append('\n');
            sb.Append("+++ ").Append(c.After is null ? "/dev/null" : "b/" + c.Path).Append('\n');
            var changed = lines.Select((l, i) => (l, i)).Where(t => t.l.Kind != "context").Select(t => t.i).ToList();
            var hunks = new List<(int Start, int End)>();
            foreach (var i in changed)
            {
                int s = Math.Max(0, i - context), e = Math.Min(lines.Count - 1, i + context);
                if (hunks.Count > 0 && s <= hunks[^1].End + 1) hunks[^1] = (hunks[^1].Start, Math.Max(hunks[^1].End, e));
                else hunks.Add((s, e));
            }
            foreach (var (s, e) in hunks)
            {
                var seg = lines.GetRange(s, e - s + 1);
                var oldStart = seg.FirstOrDefault(l => l.OldLine is not null)?.OldLine ?? 0;
                var newStart = seg.FirstOrDefault(l => l.NewLine is not null)?.NewLine ?? 0;
                sb.Append($"@@ -{oldStart},{seg.Count(l => l.Kind != "add")} +{newStart},{seg.Count(l => l.Kind != "del")} @@\n");
                foreach (var l in seg) sb.Append(l.Kind switch { "add" => '+', "del" => '-', _ => ' ' }).Append(l.Text).Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>Stable hash over path + final content, bound into approvals.</summary>
    public static string PatchHash(IEnumerable<FileChange> changes) =>
        Hashing.Sha256Hex(string.Join("\n\0", changes.OrderBy(c => c.Path, StringComparer.Ordinal)
            .Select(c => $"{c.Path}\0{Hashing.Sha256Hex(c.Before ?? "\u0001null")}\0{Hashing.Sha256Hex(c.After ?? "\u0001null")}")));
}
