namespace PrQuality.AI;

/// <summary>
/// Streams prose to a reader until a marker line that starts the structured part of the answer (JSON). Text that could be the
/// beginning of the marker is held back until it is clear, so the marker and the JSON never reach the reader.
/// </summary>
public sealed class MarkerStream(string marker, Func<string, Task> emit, int minChunk = 24)
{
    private readonly System.Text.StringBuilder _pending = new();
    private bool _stopped;
    public bool Any { get; private set; }

    public async Task WriteAsync(string chunk)
    {
        if (_stopped) return;
        _pending.Append(chunk);
        var text = _pending.ToString();
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0) { _stopped = true; await Emit(text[..at].TrimEnd()); _pending.Clear(); return; }
        var safe = text.Length - (marker.Length - 1);
        if (safe >= minChunk) { await Emit(text[..safe]); _pending.Remove(0, safe); }
    }

    public async Task FlushAsync()
    {
        if (!_stopped && _pending.Length > 0) await Emit(_pending.ToString().TrimEnd());
        _pending.Clear();
    }

    private async Task Emit(string t)
    {
        if (t.Length == 0) return;
        Any = true;
        await emit(t);
    }

    /// <summary>Splits a finished answer into the prose and the JSON after the marker (null when there is no marker).</summary>
    public static (string Prose, string? Json) Split(string text, string marker)
    {
        var i = text.IndexOf(marker, StringComparison.Ordinal);
        if (i >= 0) return (text[..i].Trim(), text[(i + marker.Length)..]);
        // No marker, but the model ended with its JSON (a ```json block or a bare object): that JSON is the details, not prose.
        var tail = System.Text.RegularExpressions.Regex.Match(text, @"(?:```(?:json)?[ \t]*\r?\n(?<j>\{[\s\S]*\})\s*```|(?<j>\{[\s\S]*\}))\s*$");
        if (tail.Success && tail.Index > 0)
        {
            try
            {
                using var d = System.Text.Json.JsonDocument.Parse(tail.Groups["j"].Value);
                if (d.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object) return (text[..tail.Index].Trim(), tail.Groups["j"].Value);
            }
            catch (System.Text.Json.JsonException) { }
        }
        return (text.Trim(), null);
    }
}
