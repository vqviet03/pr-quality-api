namespace PrQuality.Shared;

/// <summary>
/// Errors of the system itself (the app, its jobs, the AI it calls) are shown to users only as "system error" with a code; the
/// managers who may see operations (ops.health.view) look the code up and see the full detail and logs.
/// </summary>
public static class SystemErrors
{
    /// <summary>The code users quote: the first 8 hex characters of the failed run, job or agent call.</summary>
    public static string Code(Guid id) => "ERR-" + id.ToString("N")[..8].ToUpperInvariant();

    /// <summary>The id prefix a code stands for, or null when the text is not a code.</summary>
    public static string? Prefix(string code)
    {
        var c = code.Trim().ToLowerInvariant();
        if (c.StartsWith("err-")) c = c[4..];
        return c.Length is >= 6 and <= 32 && c.All(Uri.IsHexDigit) ? c[..Math.Min(8, c.Length)] : null;
    }
}
