using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

internal sealed class ProtectedBroadcastException : NotSupportedException;

// The controller shares the sidebar's browser profile. WebView2 handles login cookies itself.
internal sealed class ExplorerLiveStream(WebViewProfileService profiles, IntPtr owner)
{
    private const string Player = "https://live.sooplive.com/afreeca/player_live_api.php";
    private static readonly HttpClient Media = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };

    internal static bool Supports(string url) => SoopChannel.Id(url) != null &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Host is "play.sooplive.com" or "play.sooplive.co.kr";

    internal async Task<Uri> ResolveAsync(RecordingRequest request, CancellationToken token)
    {
        if (!Supports(request.StreamUrl))
            throw new InvalidDataException("SOOP 라이브 방송 주소를 입력해 주세요.");
        var channel = SoopChannel.Id(request.StreamUrl)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var env = await profiles.GetEnvironmentAsync(profiles.ExplorerGroup).WaitAsync(ct);
        var controller = await env.CreateCoreWebView2ControllerAsync(owner);
        string number, aid;
        try
        {
            ct.ThrowIfCancellationRequested();
            controller.IsVisible = false;
            var view = controller.CoreWebView2;
            view.Settings.IsScriptEnabled = false;
            view.Settings.IsWebMessageEnabled = false;
            view.NavigationStarting += (_, e) => e.Cancel = e.Uri != Player || e.IsRedirected;
            view.DownloadStarting += (_, e) => e.Cancel = true;
            // The API serves JSON as text/html. Do not load resources embedded in broadcast titles.
            view.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            view.WebResourceRequested += (_, e) =>
            {
                if (e.Request.Uri != Player || e.Request.Method != "POST" ||
                    e.ResourceContext != CoreWebView2WebResourceContext.Document)
                    e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
            var info = await PostAsync(view, $"bid={channel}&from_api=0&mode=landing&player_type=html5&stream_type=common&type=live", ct);
            number = BroadcastNumber(info, request.StreamUrl);
            var access = await PostAsync(view, $"bno={number}&stream_type=common&type=aid&quality=master", ct);
            aid = access.TryGetProperty("AID", out var value) && value.GetString() is { Length: > 0 } id
                ? id : throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        }
        finally { controller.Close(); }

        return await ResolveMediaAsync(number, aid, request.QualityId, ct);
    }

    internal static void CheckProtection(JsonElement channel)
    {
        if (channel.TryGetProperty("DRM", out var flag) &&
            flag.ToString().Trim().ToUpperInvariant() is "1" or "Y" or "TRUE")
            throw new ProtectedBroadcastException();
    }

    internal static string BroadcastNumber(JsonElement info, string url)
    {
        var number = info.TryGetProperty("BNO", out var bno) ? bno.ToString() : "";
        var expected = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!long.TryParse(number, out var n) || n <= 0 || number != n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            || expected.Length == 2 && number != expected[1])
            throw new InvalidDataException("지정한 방송이 종료됐거나 방송 번호가 변경됐습니다.");
        return number;
    }

    private static async Task<JsonElement> PostAsync(CoreWebView2 view, string body, CancellationToken token)
    {
        var response = new TaskCompletionSource<CoreWebView2WebResourceResponseView>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void Received(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            if (e.Request.Uri == Player && e.Request.Method == "POST") response.TrySetResult(e.Response);
        }
        view.WebResourceResponseReceived += Received;
        try
        {
            using var data = new MemoryStream(Encoding.ASCII.GetBytes(body));
            view.NavigateWithWebResourceRequest(view.Environment.CreateWebResourceRequest(
                Player, "POST", data, "Content-Type: application/x-www-form-urlencoded\r\nCache-Control: no-store"));
            var reply = await response.Task.WaitAsync(token);
            if (reply.StatusCode != 200)
                throw new HttpRequestException(null, null, (HttpStatusCode)reply.StatusCode);
            using var stream = await reply.GetContentAsync().WaitAsync(token);
            // WebView2's COM stream only supports reads into a buffer at offset zero.
            using var reader = new StreamReader(stream);
            using var document = JsonDocument.Parse(await reader.ReadToEndAsync(token));
            var info = document.RootElement.GetProperty("CHANNEL");
            CheckProtection(info);
            var result = info.GetProperty("RESULT").ToString();
            if (result == "0") throw new InvalidDataException("방송이 종료됐습니다.");
            if (result != "1") throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            return info.Clone();
        }
        finally { view.WebResourceResponseReceived -= Received; }
    }

    private static async Task<Uri> ResolveMediaAsync(string number, string aid, string quality, CancellationToken token)
    {
        foreach (var cdn in new[] { "gcp_cdn", "gs_cdn_pc_web", "lg_cdn_pc_web" })
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var endpoint = "https://livestream-manager.sooplive.com/broad_stream_assign.html" +
                    $"?return_type={cdn}&broad_key={number}-common-master-hls";
                using var json = JsonDocument.Parse(await Media.GetStringAsync(endpoint, token));
                if (!json.RootElement.TryGetProperty("view_url", out var url) ||
                    !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var master) || !IsMediaUri(master)) continue;
                var uri = new UriBuilder(master) { Query = "aid=" + Uri.EscapeDataString(aid) }.Uri;
                using var get = new HttpRequestMessage(HttpMethod.Get, uri);
                get.Headers.Referrer = new Uri("https://play.sooplive.com/");
                using var reply = await Media.SendAsync(get, token);
                if (!reply.IsSuccessStatusCode) continue;
                if (SelectVariant(master, await reply.Content.ReadAsStringAsync(token), quality) is { } variant)
                    return variant;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { }
        }
        throw new HttpRequestException("SOOP 영상 목록을 불러올 수 없습니다.");
    }

    internal static bool IsMediaUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Host.EndsWith(".sooplive.com", StringComparison.OrdinalIgnoreCase);

    internal static Uri? SelectVariant(Uri master, string playlist, string quality)
    {
        var parsed = new HlsTimelineParser().ParsePlaylist(new(playlist, master.AbsoluteUri,
            "application/vnd.apple.mpegurl", null, DateTimeOffset.UtcNow));
        if (parsed == null) return null;
        var max = int.TryParse(quality, out var limit) ? limit : int.MaxValue;
        var variants = parsed.Document.Variants
            .Select(v => new { Url = new Uri(v.Resource.RuntimeUri), v.Bandwidth,
                Height = int.TryParse(v.ResolutionBucket.Split('x').Last(), out var height) ? height : 0 })
            .Where(v => IsMediaUri(v.Url))
            .OrderByDescending(v => v.Height > 0 && v.Height <= max)
            .ThenByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth);
        return variants.FirstOrDefault()?.Url;
    }
}
