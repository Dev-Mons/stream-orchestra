using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class ExplorerLiveStreamTests
{
    private sealed class LiveRecordingFactAttribute : FactAttribute
    {
        public LiveRecordingFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STREAM_RECORDING_LIVE_URL")))
                Skip = "Set STREAM_RECORDING_LIVE_URL to test a permitted public SOOP live stream.";
        }
    }

    [LiveRecordingFact]
    public Task PublicLiveUsingAnIsolatedExplorerProfile() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            var window = TestWindowHost.ShowHidden(new Window());
            try
            {
                var profiles = new WebViewProfileService(folder.FullName);
                var live = new ExplorerLiveStream(profiles, new WindowInteropHelper(window).Handle);
                var request = new RecordingRequest(Environment.GetEnvironmentVariable("STREAM_RECORDING_LIVE_URL")!,
                    folder.FullName, "best", DateTimeOffset.Now);
                var tools = new RecordingToolService();
                using var session = new RecordingSessionViewModel("test", request);
                var task = session.StartAsync(tools.FindExecutable()!, tools.FindFfmpegExecutable()!,
                    folder.FullName, explorer: live.ResolveAsync);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
                    while (!task.IsCompleted && session.LiveFile?.Bytes is not > 500000)
                        await Task.Delay(200, timeout.Token);
                }
                finally { session.RequestStop(); }
                var result = await task;
                Assert.True(result.OutputStatus == RecordingOutputStatus.Verified,
                    $"{result.Message} ({result.ExitCode}, {result.Bytes} bytes)");
                Assert.Equal(RecordingCompletion.Stopped, result.Completion);
                Assert.True(result.Bytes > 0);
            }
            finally
            {
                window.Close();
                DesktopCleanup.Delete(folder);
            }
        });

    [Theory]
    [InlineData("""{"DRM":1}""")]
    [InlineData("""{"DRM":"1"}""")]
    [InlineData("""{"DRM":true}""")]
    public async Task ProtectedBroadcastStopsBeforeLaunchingToolsAndKeepsReasonInHistory(string json)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var doc = JsonDocument.Parse(json);
            using var session = new RecordingSessionViewModel("protected", new RecordingRequest(
                "https://play.sooplive.com/sample/123", folder.FullName, "best", DateTimeOffset.Now),
                requiresCredentials: true) { History = new RecordingHistoryService(folder.FullName) };
            var result = await session.StartAsync("missing", "missing", folder.FullName, explorer: (_, _) =>
            {
                ExplorerLiveStream.CheckProtection(doc.RootElement);
                throw new InvalidOperationException();
            });
            Assert.Equal(RecordingFailure.Protected, result.Failure);
            Assert.Null(result.OutputPath);
            Assert.Equal("DRM 보호 · 녹화 불가", session.StateLabel);
            Assert.DoesNotContain("인증", session.PrimaryActionLabel);
            var history = new RecordingHistoryService(folder.FullName);
            var item = Assert.Single(history.Items);
            Assert.Equal(session.StateLabel, item.StatusLabel);
            Assert.False(item.CanRecheck);
            await history.RecheckAsync(item, () => null);
            Assert.Equal(result.Message, history.Items[0].Message);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("""{"GRADE":19,"DRM":"0"}""")]
    [InlineData("""{"DRM":false}""")]
    [InlineData("{}")]
    public void RatingDoesNotImplyProtection(string json)
    {
        using var doc = JsonDocument.Parse(json);
        ExplorerLiveStream.CheckProtection(doc.RootElement);
    }

    [Theory]
    [InlineData("best", "high")]
    [InlineData("720", "low")]
    [InlineData("360", "high")]
    public void SelectsTrustedVariantWithQualityFallback(string quality, string expected)
    {
        var playlist = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=9000,RESOLUTION=3840x2160
            https://sooplive.com.example.org/foreign
            #EXT-X-STREAM-INF:BANDWIDTH=5000,RESOLUTION=1920x1080
            high
            #EXT-X-STREAM-INF:BANDWIDTH=2000,RESOLUTION=960x540
            low
            """;
        var root = new Uri("https://cdn.sooplive.com/master.m3u8");
        Assert.Equal(new Uri(root, expected), ExplorerLiveStream.SelectVariant(root, playlist, quality));
    }

    [Fact]
    public void RejectsChangedBroadcastAndUnrelatedUrls()
    {
        var info = JsonSerializer.SerializeToElement(new { BNO = "123" });
        Assert.Throws<InvalidDataException>(() =>
            ExplorerLiveStream.BroadcastNumber(info, "https://play.sooplive.com/sample/456"));
        Assert.False(ExplorerLiveStream.Supports("https://play.sooplive.com.example.org/sample"));
        Assert.False(ExplorerLiveStream.Supports("https://vod.sooplive.com/player/123"));
    }
}
