using System.Globalization;
using System.Text;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class SoopMediaClockEstimatorTests
{
    private const double StreamStartSeconds = 69_000;
    private const double MediaToStreamSeconds = 69_762.036;
    private const double ServerDelayMs = 1_796_044_630_700d;
    private readonly HlsTimelineParser _parser = new(new HlsIdentityService(
        Enumerable.Repeat((byte)17, 32).ToArray()));

    [Fact]
    public void CombinesBufferEndAndWrapTimesIntoOneFixedOffset()
    {
        var estimator = new SoopMediaClockEstimator();
        Play(estimator, firstTail: 400, playlists: 30);

        // 포장 시각은 0~400ms 늦게 찍히고, 버퍼는 절반의 시간 동안 조각 하나만큼 뒤처져 보인다.
        var expected = MediaToStreamSeconds * 1000 + ServerDelayMs;
        Assert.Equal(expected, estimator.MediaToUtcOffsetMs!.Value, tolerance: 80);
    }

    [Fact]
    public void PublishedOffsetStaysFixedWhileEstimatesWobble()
    {
        var estimator = new SoopMediaClockEstimator();
        Play(estimator, firstTail: 400, playlists: 12);
        var first = estimator.MediaToUtcOffsetMs;

        Play(estimator, firstTail: 412, playlists: 40);

        Assert.NotNull(first);
        Assert.Equal(first, estimator.MediaToUtcOffsetMs);
    }

    [Fact]
    public void NeedsEnoughEvidenceBeforePublishing()
    {
        var estimator = new SoopMediaClockEstimator();
        Play(estimator, firstTail: 400, playlists: 1);

        Assert.Null(estimator.MediaToUtcOffsetMs);
    }

    [Fact]
    public void RestartedPlayerTimelineIsPickedUpAfterItPersists()
    {
        var estimator = new SoopMediaClockEstimator();
        Play(estimator, firstTail: 400, playlists: 20);
        var before = estimator.MediaToUtcOffsetMs!.Value;

        // 화질 변경 등으로 플레이어가 미디어 시간을 0부터 다시 세면 버퍼 끝이 100초 줄어든다.
        Play(estimator, firstTail: 420, playlists: 30, mediaShiftSeconds: -100);

        Assert.Equal(before + 100_000, estimator.MediaToUtcOffsetMs!.Value, tolerance: 80);
    }

    [Fact]
    public void PlaylistWithoutVendorStreamTimeIsIgnored()
    {
        var estimator = new SoopMediaClockEstimator();
        var document = Parse("""
            #EXTM3U
            #EXT-X-TARGETDURATION:2
            #CUSTOM-WRAPPED-AT:2026-12-01T08:28:10.000Z
            #EXTINF:2.0,
            first.ts
            """);

        estimator.ObservePlaylist(document);
        estimator.ObserveBufferedEnd(10);

        Assert.Null(estimator.MediaToUtcOffsetMs);
    }

    private void Play(
        SoopMediaClockEstimator estimator,
        int firstTail,
        int playlists,
        double mediaShiftSeconds = 0)
    {
        for (var tail = firstTail; tail < firstTail + playlists; tail++)
        {
            estimator.ObservePlaylist(Parse(CreatePlaylist(tail)));
            var tailEnd = StreamStartSeconds + (tail + 1) * 2.0;
            var caughtUp = tailEnd - MediaToStreamSeconds + mediaShiftSeconds;
            // 재생목록이 온 직후 두 번은 끝 조각을 아직 못 받았고, 그 뒤 두 번은 받은 상태다.
            estimator.ObserveBufferedEnd(caughtUp - 2);
            estimator.ObserveBufferedEnd(caughtUp - 2);
            estimator.ObserveBufferedEnd(caughtUp);
            estimator.ObserveBufferedEnd(caughtUp);
        }
    }

    private static string CreatePlaylist(int tail)
    {
        var builder = new StringBuilder();
        var first = tail - 5;
        builder.AppendLine("#EXTM3U");
        builder.AppendLine(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{first}");
        builder.AppendLine("#EXT-X-TARGETDURATION:2");
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"#EXT-X-FIRST-SEGMENT-TIMESTAMP:{(long)((StreamStartSeconds + first * 2.0) * 10_000_000)}");
        for (var sequence = first; sequence <= tail; sequence++)
        {
            var streamEnd = StreamStartSeconds + (sequence + 1) * 2.0;
            var wrapDelay = sequence % 9 * 50;
            var wrappedAt = DateTimeOffset.FromUnixTimeMilliseconds(
                (long)(streamEnd * 1000 + ServerDelayMs + wrapDelay));
            builder.AppendLine(CultureInfo.InvariantCulture, $"#CUSTOM-WRAPPED-AT:{wrappedAt:yyyy-MM-ddTHH:mm:ss.fffZ}");
            builder.AppendLine("#EXTINF:2.000,");
            builder.AppendLine(CultureInfo.InvariantCulture, $"video_{sequence}.TS");
        }

        return builder.ToString();
    }

    private HlsPlaylistDocument Parse(string text) => _parser.ParsePlaylist(new HlsPlaylistParseRequest(
        text,
        "https://cdn.example.test/live/index.m3u8",
        "application/vnd.apple.mpegurl",
        null,
        DateTimeOffset.UnixEpoch))!.Document;
}
