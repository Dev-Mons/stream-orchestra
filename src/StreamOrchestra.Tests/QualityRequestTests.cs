using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public class QualityRequestTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateReplyCannotOverwriteNewRequestOrNavigation(bool navigation)
    {
        var request = new QualityRequest();
        var late = new TaskCompletionSource<string>();
        var old = request.ApplyAsync(_ => late.Task);
        if (navigation) request.Reset();
        else await request.ApplyAsync(_ => Task.FromResult("""{"State":"Failed","Message":"new"}"""));
        late.SetResult("""{"State":"Confirmed","Message":"old"}""");
        await old;
        if (navigation) Assert.Null(request.Current);
        else Assert.Equal("new", request.Current?.Message);
    }

    [Fact]
    public async Task RetryOnlyCurrentProblemsAndNeverRepeatConfirmedClicks()
    {
        var requests = new[] { new QualityRequest(), new QualityRequest(), new QualityRequest() };
        var attempts = new int[3];
        for (int i = 0; i < requests.Length; i++)
        {
            var index = i;
            await requests[i].ApplyAsync(_ =>
            {
                if (++attempts[index] == 1 && index != 0) throw new IOException("실패");
                return Task.FromResult("""{"State":"AlreadyApplied","Message":"ok"}""");
            });
        }
        var snapshot = requests.Select(r => r.Current!).ToArray();
        await requests[1].RetryAsync(snapshot[1]);
        Assert.Equal([1, 2, 1], attempts);
        await Task.WhenAll(requests.Select((r, i) => r.RetryAsync(snapshot[i])));
        Assert.Equal([1, 2, 2], attempts);
        Assert.All(requests, r => Assert.True(r.Current!.IsSuccess));
    }

    [Fact]
    public Task PlayerSelectionInRealWebView() => SessionProtectionTests.OnDispatcher(async () =>
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = TestWindowHost.PrepareHidden(new Window { Opacity = 0 });
        CoreWebView2Controller? controller = null;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, folder.FullName);
            controller = await environment.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(window).EnsureHandle());
            var browser = controller.CoreWebView2;
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.NavigationCompleted += (_, _) => loaded.TrySetResult();
            browser.NavigateToString("""
                <video id="pipMedia" hidden></video><video id="livePlayer"></video><div class="quality_box"><ul>
                <li><button class="on">1080p</button></li>
                <li><button><span>720p</span></button></li></ul></div>
                <script>
                const [old, target] = document.querySelectorAll("button");
                let width, height = 1080, ready = 4, clicks = 0;
                Object.defineProperties(document.querySelector("#livePlayer"), {
                    videoHeight: {get: () => height}, videoWidth: {get: () => width ?? height * 16 / 9},
                    readyState: {get: () => ready}
                });
                function select() { old.className = ""; target.className = "on"; height = 720; }
                function reset() {
                    old.className = "on"; old.textContent = "1080p"; target.className = "";
                    width = undefined; height = 1080; ready = 4; clicks = 0; document.body.className = "";
                    target.onclick = () => clicks++;
                }
                </script>
                """);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            async Task Check(string setup, QualityState expected, int clicks, string reason)
            {
                await browser.ExecuteScriptAsync("reset(); " + setup);
                var probes = 0;
                Task<string> Probe(bool click)
                {
                    probes++;
                    return browser.ExecuteScriptAsync(StreamSlotView.QualityScript("720p", click));
                }
                StreamQualityApplyResult result;
                if (expected is QualityState.Confirmed or QualityState.AlreadyApplied)
                {
                    var request = new QualityRequest();
                    await request.ApplyAsync(Probe);
                    result = Assert.IsType<StreamQualityApplyResult>(request.Current);
                }
                else
                {
                    // Check each actual WebView response without racing the polling deadline.
                    result = System.Text.Json.JsonSerializer.Deserialize<StreamQualityApplyResult>(await Probe(true))!;
                    if (clicks > 0)
                    {
                        Assert.Equal(QualityState.Sending, result.State);
                        result = System.Text.Json.JsonSerializer.Deserialize<StreamQualityApplyResult>(await Probe(false))!;
                    }
                }
                Assert.True(expected == result.State, $"{setup}: expected {expected}, got {result}");
                Assert.Contains(reason, result.Message);
                Assert.Equal(clicks.ToString(), await browser.ExecuteScriptAsync("clicks"));
                Assert.Equal(!result.IsSuccess, result.CanRetry);
                if (clicks > 0) Assert.True(probes > 1);
            }
            await Check("target.onclick = () => { clicks++; select(); }", QualityState.Confirmed, 1, "1280×720");
            await Check("target.onclick = () => { clicks++; setTimeout(select, 350); }", QualityState.Confirmed, 1, "선택 확인");
            await Check("select(); width = 720; height = 1280", QualityState.AlreadyApplied, 0, "720×1280");
            await Check("select(); height = 728", QualityState.AlreadyApplied, 0, "이미");
            await Check("select()", QualityState.AlreadyApplied, 0, "이미");
            await Check("", QualityState.Unconfirmed, 1, "1080p 유지");
            await Check("select(); height = 1080", QualityState.Unconfirmed, 0, "불일치");
            await Check("document.body.className = 'ad-showing'", QualityState.Deferred, 0, "광고");
            await Check("ready = 1", QualityState.Deferred, 0, "버퍼링");
            await Check("old.textContent = '자동'", QualityState.Deferred, 1, "자동");
            await browser.ExecuteScriptAsync("reset(); target.onclick = () => { clicks++; select(); }; old.textContent = '자동'");
            var fallback = new QualityRequest();
            await fallback.ApplyAsync(click => browser.ExecuteScriptAsync(StreamSlotView.QualityScript("1440p", click, true)));
            Assert.Equal(QualityState.Confirmed, fallback.Current?.State);
            Assert.Contains("1440p 미지원 → 720p", fallback.Current?.Message);
            Assert.Equal("1", await browser.ExecuteScriptAsync("clicks"));
            await Check("target.remove()", QualityState.Unsupported, 0, "미지원");
        }
        finally
        {
            controller?.Close();
            window.Close();
            for (var retry = 0; ; retry++)
            {
                try { Directory.Delete(folder.FullName, true); break; }
                catch (IOException) when (retry < 50) { await Task.Delay(100); }
                catch (UnauthorizedAccessException) when (retry < 50) { await Task.Delay(100); }
            }
        }
    });
}
