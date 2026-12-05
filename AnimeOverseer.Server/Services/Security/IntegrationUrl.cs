namespace AnimeOverseer.Server.Services;

/// <summary>
/// Validation for the base URLs of Sonarr, Radarr, Plex and Jellyfin. Fixed API paths are appended to
/// these URLs, so a query string or fragment would let a saved URL turn that path into a query or fragment
/// and point the request (and its API key) at something else.
/// </summary>
public static class IntegrationUrl
{
    /// <summary>
    /// Named HttpClient for calls that carry a media-server API key. It does not follow redirects, because
    /// HttpClient strips only the Authorization header on redirect; X-Api-Key and similar headers would be
    /// forwarded to whichever host the redirect named.
    /// </summary>
    public const string HttpClientName = "integrations";

    public static bool TryNormalize(string? input, out string baseUrl, out string error)
    {
        baseUrl = string.Empty;
        error = string.Empty;

        var value = input?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            error = "URL is required";
            return false;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
            value = "http://" + value;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            error = "Enter an http:// or https:// URL";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Remove the user name or password from the URL";
            return false;
        }

        if (value.Contains('?') || value.Contains('#'))
        {
            error = "Remove the query string (?…) or fragment (#…) from the URL";
            return false;
        }

        baseUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    /// <summary>Returns the normalised URL, or null when the value is missing or not acceptable.</summary>
    public static string? NormalizeOrNull(string? input) => TryNormalize(input, out var url, out _) ? url : null;

    public static bool SameTarget(string? left, string? right)
        => NormalizeOrNull(left) is { } a
           && NormalizeOrNull(right) is { } b
           && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Rules for API keys and tokens that the Settings page never sends back to the browser. The page keeps
/// the saved value on the server and the input starts empty: a blank input means "keep the saved key".
/// </summary>
public static class StoredSecret
{
    /// <summary>
    /// Chooses the key for a connection: a newly typed key, otherwise the saved one. The saved key is only
    /// reused with the saved URL, so editing the URL cannot send the existing key to a different server.
    /// </summary>
    public static bool TryResolve(string? typedKey, string? storedKey, string? url, string? storedUrl, out string key, out string error)
    {
        error = string.Empty;
        key = typedKey?.Trim() ?? string.Empty;
        if (key.Length > 0) return true;

        key = storedKey?.Trim() ?? string.Empty;
        if (key.Length == 0) return true;

        if (!IntegrationUrl.SameTarget(url, storedUrl))
        {
            key = string.Empty;
            error = "Re-enter the API key when changing the URL";
            return false;
        }

        return true;
    }
}
