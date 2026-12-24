namespace Clubdeck.Linux.Core.Cdp;

/// <summary>
/// Redacts query parameters and fragments from URLs so session tokens, hashes, or user parameters
/// are never stored or logged by the adapter.
/// </summary>
public static class UrlRedactor
{
    public static string Sanitize(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;

        var trimmed = rawUrl.Trim();
        var qIdx = trimmed.IndexOf('?');
        var hIdx = trimmed.IndexOf('#');

        if (qIdx < 0 && hIdx < 0) return trimmed;

        var cut = (qIdx >= 0 && hIdx >= 0) ? Math.Min(qIdx, hIdx) : Math.Max(qIdx, hIdx);
        var prefix = trimmed[..cut];
        var hasQuery = qIdx >= 0 && (hIdx < 0 || qIdx < hIdx) && qIdx + 1 < (hIdx >= 0 ? hIdx : trimmed.Length);
        var hasHash = hIdx >= 0 && hIdx + 1 < trimmed.Length;

        return $"{prefix}{(hasQuery ? "?<REDACTED>" : "")}{(hasHash ? "#<REDACTED>" : "")}";
    }
}
