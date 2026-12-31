namespace SideRow.Desktop;

internal enum DeepLinkKind
{
    Play,
    Join
}

internal sealed record DeepLinkRequest(
    DeepLinkKind Kind,
    string? Url = null,
    string? Title = null,
    string? RoomCode = null);

/// <summary>
/// Parses <c>siderow://</c> protocol URIs and direct HTTP(S) launch arguments so external
/// sites such as FreeMovie can open a movie in SideRow ready for a Watch Together room.
/// </summary>
internal static class DeepLink
{
    public const string Scheme = "siderow";
    public const int MaxRawLength = 4096;
    private const int MaxCodeLength = 2048;

    internal static bool TryParse(string? raw, out DeepLinkRequest? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxRawLength || trimmed.StartsWith('-'))
            return false;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch)) return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            return TryParseProtocolUri(uri, out request);

        if (UrlPlayback.TryNormalizeUrl(trimmed, out _, out var normalized, out _))
        {
            request = new DeepLinkRequest(DeepLinkKind.Play, Url: normalized);
            return true;
        }

        return false;
    }

    internal static DeepLinkRequest? FromCommandLine(string[]? args)
    {
        if (args == null || args.Length == 0) return null;
        foreach (var arg in args)
        {
            if (TryParse(arg, out var req) && req != null)
                return req;
        }
        return null;
    }

    internal static string? SanitizeRoomCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var code = raw.Trim();
        if (code.Length == 0 || code.Length > MaxCodeLength) return null;
        foreach (var ch in code)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) return null;
        }
        return code;
    }

    internal static string? BuildJoinUri(string? roomCode)
    {
        var code = SanitizeRoomCode(roomCode);
        if (code == null) return null;
        return $"{Scheme}://join?code={Uri.EscapeDataString(code)}";
    }

    internal static string? BuildPlayUri(string? rawUrl, string? title = null, string? roomCode = null)
    {
        if (!UrlPlayback.TryNormalizeUrl(rawUrl, out _, out var normalized, out _))
            return null;

        var parts = new List<string> { $"url={Uri.EscapeDataString(normalized)}" };
        var cleanTitle = RoomPlaylistManager.SanitizeTitle(title ?? "");
        if (cleanTitle.Length > 0)
            parts.Add($"title={Uri.EscapeDataString(cleanTitle)}");

        var code = SanitizeRoomCode(roomCode);
        if (code != null)
            parts.Add($"room={Uri.EscapeDataString(code)}");

        var uri = $"{Scheme}://play?{string.Join('&', parts)}";
        return uri.Length <= MaxRawLength ? uri : null;
    }

    private static bool TryParseProtocolUri(Uri uri, out DeepLinkRequest? request)
    {
        request = null;
        var action = uri.Host.ToLowerInvariant();
        if (action.Length == 0)
            action = uri.AbsolutePath.Trim('/').ToLowerInvariant();

        var query = ParseQuery(uri.Query);

        switch (action)
        {
            case "play":
            case "open":
            {
                if (!query.TryGetValue("url", out var rawUrl) ||
                    !UrlPlayback.TryNormalizeUrl(rawUrl, out _, out var normalized, out _))
                    return false;

                string? title = null;
                if (query.TryGetValue("title", out var rawTitle))
                {
                    var clean = RoomPlaylistManager.SanitizeTitle(rawTitle);
                    if (clean.Length > 0) title = clean;
                }

                query.TryGetValue("room", out var rawRoom);
                var room = SanitizeRoomCode(rawRoom);

                request = new DeepLinkRequest(DeepLinkKind.Play, Url: normalized, Title: title, RoomCode: room);
                return true;
            }
            case "join":
            {
                if (!query.TryGetValue("code", out var rawCode) && !query.TryGetValue("room", out rawCode))
                    return false;
                var code = SanitizeRoomCode(rawCode);
                if (code == null) return false;

                request = new DeepLinkRequest(DeepLinkKind.Join, RoomCode: code);
                return true;
            }
            default:
                return false;
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;

        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var key = DecodeComponent(pair[..idx]);
            var val = DecodeComponent(pair[(idx + 1)..]);
            if (key.Length > 0 && !result.ContainsKey(key))
                result[key] = val;
        }
        return result;
    }

    private static string DecodeComponent(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return "";
        }
    }
}
