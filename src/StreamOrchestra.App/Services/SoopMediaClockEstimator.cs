using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

/// <summary>
/// 플레이어의 재생 위치(미디어 시간)를 SOOP 서버 시각으로 바꾸는 고정 오프셋을 추정한다.
///
/// 두 단계를 잇는다.
/// 1) 미디어 시간 → 방송 내부 시각: 버퍼 끝은 항상 어떤 조각의 끝이다. 재생목록 끝 조각까지 받은
///    순간의 "끝 조각 내부 시각 − 버퍼 끝"이 그 차이이고, 아직 못 받은 동안에는 조각 길이만큼 더 크게
///    보인다. 그래서 가장 작은 값의 무리를 고른다.
/// 2) 방송 내부 시각 → 서버 시각: 조각마다 "포장 시각 − 조각 끝 내부 시각"을 모은다. 서버 쪽 지연은
///    더해지기만 하므로 낮은 쪽 값이 실제에 가깝다.
///
/// 플레이어의 seekable 끝은 재생목록의 반올림된 길이를 누적해서 시간당 십수 초씩 밀리므로 쓰지 않는다.
/// </summary>
public sealed class SoopMediaClockEstimator
{
    private const int SegmentWindow = 45;
    private const int MinimumSegmentSamples = 8;
    private const int BufferWindow = 40;
    private const int MinimumBufferSamples = 8;
    private const double BufferClusterWidthSeconds = 0.1;
    private const double BufferClusterShare = 0.25;
    // 재생목록의 조각 길이는 반올림돼 있어서, 같은 조각도 목록마다 수십 ms씩 다르게 계산된다.
    private const double StreamTimeToleranceSeconds = 0.5;
    private const double EpochBreakMilliseconds = 5000;
    private const double RepublishThresholdMilliseconds = 150;
    private const int RepublishConfirmations = 10;

    private readonly SortedDictionary<long, SegmentSample> _segments = [];
    private readonly Queue<double> _bufferGaps = new();
    private double? _tailStreamEndSeconds;
    private double? _publishedOffsetMs;
    private int _disagreeCount;

    /// <summary>미디어 시간(초) × 1000 + 이 값 = 그 장면을 서버가 포장한 시각(UTC ms).</summary>
    public double? MediaToUtcOffsetMs => _publishedOffsetMs;

    public void Reset()
    {
        _segments.Clear();
        _bufferGaps.Clear();
        _tailStreamEndSeconds = null;
        _publishedOffsetMs = null;
        _disagreeCount = 0;
    }

    public void ObservePlaylist(HlsPlaylistDocument document)
    {
        if (document.FirstSegmentStreamTimeSeconds is not { } streamTime ||
            document.Segments.Count == 0 ||
            document.Segments.Any(segment =>
                segment.DiscontinuitySequence != document.Segments[0].DiscontinuitySequence))
        {
            return;
        }

        foreach (var segment in document.Segments)
        {
            streamTime += segment.DurationSeconds;
            if (_segments.TryGetValue(segment.MediaSequence, out var known))
            {
                if (Math.Abs(known.StreamEndSeconds - streamTime) > StreamTimeToleranceSeconds)
                {
                    // 같은 번호의 조각이 다른 내부 시각을 가리키면 송출이 새로 시작된 것이다.
                    Reset();
                }
                else
                {
                    continue;
                }
            }

            double? wrapDelayMs = segment.WrappedAtUtc is { } wrappedAt
                ? wrappedAt.ToUnixTimeMilliseconds() - streamTime * 1000
                : null;
            if (wrapDelayMs is { } delay && EstimateWrapDelay() is { } current &&
                Math.Abs(delay - current) > EpochBreakMilliseconds)
            {
                Reset();
            }

            _segments[segment.MediaSequence] = new SegmentSample(streamTime, wrapDelayMs);
        }

        while (_segments.Count > SegmentWindow)
        {
            _segments.Remove(_segments.Keys.First());
        }

        _tailStreamEndSeconds = _segments[_segments.Keys.Last()].StreamEndSeconds;
    }

    public void ObserveBufferedEnd(double bufferedEndSeconds)
    {
        if (_tailStreamEndSeconds is not { } tail || !double.IsFinite(bufferedEndSeconds))
        {
            return;
        }

        _bufferGaps.Enqueue(tail - bufferedEndSeconds);
        while (_bufferGaps.Count > BufferWindow)
        {
            _bufferGaps.Dequeue();
        }

        if (EstimateMediaToStream() is not { } mediaToStream || EstimateWrapDelay() is not { } wrapDelay)
        {
            return;
        }

        var candidate = mediaToStream * 1000 + wrapDelay;
        if (_publishedOffsetMs is not { } published)
        {
            _publishedOffsetMs = candidate;
            return;
        }

        // 한 번 정한 값은 고정한다. 추정이 조금씩 흔들릴 때마다 따라가면 재생 목표가 같이 흔들린다.
        if (Math.Abs(candidate - published) <= RepublishThresholdMilliseconds)
        {
            _disagreeCount = 0;
            return;
        }

        if (++_disagreeCount >= RepublishConfirmations)
        {
            _publishedOffsetMs = candidate;
            _disagreeCount = 0;
        }
    }

    private double? EstimateWrapDelay()
    {
        var delays = _segments.Values
            .Select(sample => sample.WrapDelayMs)
            .OfType<double>()
            .Order()
            .ToArray();
        return delays.Length < MinimumSegmentSamples ? null : delays[delays.Length / 10];
    }

    private double? EstimateMediaToStream()
    {
        if (_bufferGaps.Count < MinimumBufferSamples)
        {
            return null;
        }

        var gaps = _bufferGaps.Order().ToArray();
        var required = Math.Max(3, (int)Math.Ceiling(gaps.Length * BufferClusterShare));
        for (var start = 0; start + required <= gaps.Length; start++)
        {
            var end = start;
            while (end < gaps.Length && gaps[end] - gaps[start] <= BufferClusterWidthSeconds)
            {
                end++;
            }

            if (end - start >= required)
            {
                return gaps[start + (end - start) / 2];
            }
        }

        return null;
    }

    private readonly record struct SegmentSample(double StreamEndSeconds, double? WrapDelayMs);
}
