namespace StreamOrchestra.App.Services;

internal sealed record SoopChat(string Host, string Channel, long? Broadcast)
{
    public static SoopChat? FromPlayer(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host is not ("play.sooplive.com" or "play.sooplive.co.kr") ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || IsChatPopup(url)) return null;

        var parts = uri.AbsolutePath.TrimEnd('/').Split('/');
        if (parts.Length is not (2 or 3) || !SoopChannel.IsId(parts[1])) return null;
        var channel = parts[1].ToLowerInvariant();
        if (parts.Length == 2) return new(uri.Host, channel, null);
        return parts[2].All(char.IsAsciiDigit) && long.TryParse(parts[2], out var id) && id > 0
            ? new(uri.Host, channel, id) : null;
    }

    public static bool IsChatPopup(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host is "play.sooplive.com" or "play.sooplive.co.kr" &&
        uri.Query.TrimStart('?').Split('&').Contains("vtype=chat", StringComparer.OrdinalIgnoreCase);

    // The player knows the live number even when the slot opened a bare channel URL.
    public bool MatchesPopup(string url)
    {
        if (!IsChatPopup(url)) return false;
        var uri = new Uri(url);
        return uri.Query == "?vtype=chat" && uri.Fragment.Length == 0 &&
            FromPlayer(uri.GetLeftPart(UriPartial.Path)) is { Broadcast: long number } player &&
            Host == player.Host && Channel == player.Channel && (Broadcast == null || Broadcast == number);
    }
}
