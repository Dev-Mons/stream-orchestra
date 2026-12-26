using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamOrchestra.App.Services;

internal static class SoopChannel
{
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024
    };

    static SoopChannel()
    {
        // The public station page returns HTML for a client with no browser compatibility identifier.
        var version = typeof(SoopChannel).Assembly.GetName().Version?.ToString(2);
        Client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"Mozilla/5.0 (Windows; compatible; StreamOrchestra) StreamOrchestra/{version}");
        Client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public static bool IsId(string id) => id.Length is > 0 and <= 64 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    // Match the original path before URI normalization can turn another route into a channel.
    private static readonly Regex ChannelPath = new(
        @"\Ahttps?://(?:" +
        @"play\.sooplive\.(?:com|co\.kr)/(?<id>[a-z0-9_-]{1,64})(?:/[0-9]+)?|" +
        @"ch\.sooplive\.(?:com|co\.kr)/(?<id>[a-z0-9_-]{1,64})|" +
        @"(?:www\.)?sooplive\.(?:com|co\.kr)/(?:station/(?<id>[a-z0-9_-]{1,64})(?:/[a-z0-9_-]+)*|(?<short>[a-z0-9_-]{1,64}))" +
        @")/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Only the short form shares a namespace with site navigation. An explicit /station/live is unambiguous.
    private static readonly HashSet<string> SiteRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "live", "vod", "esports", "sports", "station", "directory", "category", "search", "home",
        "main", "app", "shorts", "short", "clip", "clips", "best", "ranking", "event", "notice",
        "favorite", "favorites", "following", "subscription", "my", "profile", "private", "settings",
        "login", "logout", "signup", "account", "auth", "help", "support"
    };

    public static string? Id(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var end = url.IndexOfAny(['?', '#']);
        var path = end < 0 ? url : url[..end];
        if (!path.All(char.IsAscii)) return null;
        var match = ChannelPath.Match(path);
        if (!match.Success) return null;
        var shortId = match.Groups["short"];
        if (shortId.Success && SiteRoutes.Contains(shortId.Value)) return null;
        return (shortId.Success ? shortId.Value : match.Groups["id"].Value).ToLowerInvariant();
    }

    public static string Play(string id) => $"https://play.sooplive.com/{id}";

    // Anonymous public station metadata. Never send the pasted URL, login data or browser cookies.
    public static async Task<string?> LookupAsync(string id, CancellationToken token)
    {
        if (!IsId(id)) throw new ArgumentException(nameof(id));
        var data = await Client.GetStringAsync($"https://chapi.sooplive.com/api/{id}/station", token)
            .ConfigureAwait(false);
        return Parse(id, data);
    }

    public static string? Parse(string id, string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("station", out var station) ||
            station.ValueKind != JsonValueKind.Object || !station.TryGetProperty("user_id", out var user) ||
            !string.Equals(user.ToString(), id, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("broad", out var broad))
            throw new InvalidDataException("채널 정보를 확인할 수 없습니다.");
        if (broad.ValueKind == JsonValueKind.Null) return null;
        if (broad.ValueKind != JsonValueKind.Object || !broad.TryGetProperty("broad_no", out var number) ||
            !long.TryParse(number.ToString(), out var value) || value <= 0)
            throw new InvalidDataException("방송 번호를 확인할 수 없습니다.");
        return $"{Play(id)}/{value}";
    }
}
