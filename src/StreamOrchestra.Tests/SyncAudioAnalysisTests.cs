using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class SyncAudioAnalysisTests
{
    private const double ReferenceOffsetMs = 1_796_000_000_000d - 10_000;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    [Theory]
    [InlineData(730, 0.0)]
    [InlineData(-1240, 0.0)]
    [InlineData(55, 1.0)]
    [InlineData(3210, 1.0)]
    public void FindsHowFarTheOtherClockRunsAheadForTheSameSound(double trueLagMs, double ownNoiseLevel)
    {
        var common = CreateProgramSound(seed: 7, seconds: 40);
        var reference = Capture(common, null, 0, mediaStartSeconds: 10);
        var other = Capture(common, CreateProgramSound(seed: 99, seconds: 40), ownNoiseLevel, mediaStartSeconds: 500);
        // 같은 소리가 reference에서는 (내용 시각 + 10초), other에서는 (내용 시각 + 500초)에 재생된다.
        var otherOffsetMs = ReferenceOffsetMs + 10_000 - 500_000 + trueLagMs;

        var match = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, otherOffsetMs, centerLagMs: 0, searchRangeMs: 12000);

        Assert.NotNull(match);
        Assert.True(match!.IsConfident, $"score {match.Score:0.00}, second {match.SecondScore:0.00}");
        Assert.Equal(trueLagMs, match.LagMs, tolerance: 10);
    }

    [Fact]
    public void UnrelatedSoundIsNotAConfidentMatch()
    {
        var reference = Capture(CreateProgramSound(seed: 1, seconds: 40), null, 0, mediaStartSeconds: 10);
        var other = Capture(CreateProgramSound(seed: 2, seconds: 40), null, 0, mediaStartSeconds: 10);

        var match = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, ReferenceOffsetMs, centerLagMs: 0, searchRangeMs: 12000);

        Assert.False(match?.IsConfident ?? false);
    }

    [Fact]
    public void SilenceProducesNoMatch()
    {
        var silence = new short[SyncAudioFeatureBuffer.SampleRate * 40];
        var reference = Capture(silence, null, 0, mediaStartSeconds: 10);
        var other = Capture(silence, null, 0, mediaStartSeconds: 10);

        var match = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, ReferenceOffsetMs, centerLagMs: 0, searchRangeMs: 12000);

        Assert.False(match?.IsConfident ?? false);
    }

    [Fact]
    public void ShortHistorySearchesNarrowlyAndRejectsPeaksItCannotReach()
    {
        var common = CreateProgramSound(seed: 7, seconds: 14);
        var reference = Capture(common, null, 0, mediaStartSeconds: 10);
        var other = Capture(common, null, 0, mediaStartSeconds: 10);

        var near = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, ReferenceOffsetMs + 400, centerLagMs: 0, searchRangeMs: 12000);
        var far = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, ReferenceOffsetMs + 6000, centerLagMs: 0, searchRangeMs: 12000);

        Assert.Equal(400, near!.LagMs, tolerance: 10);
        Assert.False(far?.IsConfident ?? false);
    }

    [Fact]
    public void BufferSurvivesPlaybackRateChangesByTaggingFramesWithMediaTime()
    {
        var common = CreateProgramSound(seed: 7, seconds: 40);
        var reference = Capture(common, null, 0, mediaStartSeconds: 10);
        // other는 같은 소리를 1.02배속으로 듣는다. 표본 수는 줄지만 미디어 시간 꼬리표는 그대로 맞아야 한다.
        var fast = Resample(common, 1.02);
        var other = Capture(fast, null, 0, mediaStartSeconds: 10, playbackRate: 1.02);

        var match = SyncAudioCorrelator.Match(
            reference, ReferenceOffsetMs, other, ReferenceOffsetMs + 250, centerLagMs: 0, searchRangeMs: 3000);

        Assert.True(match!.IsConfident);
        Assert.Equal(250, match.LagMs, tolerance: 15);
    }

    [Fact]
    public void TrackerNeedsThreeAgreeingMeasurementsAndThenHoldsTheValue()
    {
        var tracker = new SyncAudioOffsetTracker();
        var confident = new SyncAudioMatch(LagMs: -300, Score: 0.6, SecondScore: 0.2);

        tracker.Add(confident, Now);
        tracker.Add(confident with { LagMs = -310 }, Now.AddSeconds(1));
        Assert.Null(tracker.OffsetMs);
        Assert.Equal(SyncAudioOffsetTracker.FullSearchRangeMs, tracker.SearchRangeMs(Now.AddSeconds(1)));

        tracker.Add(confident with { LagMs = -295 }, Now.AddSeconds(2));
        Assert.Equal(300, tracker.OffsetMs!.Value, 3);
        Assert.Equal(SyncAudioOffsetTracker.LockedSearchRangeMs, tracker.SearchRangeMs(Now.AddSeconds(3)));
        Assert.Equal(-300, tracker.SearchCenterLagMs, 3);

        // 소리가 끊겨도 값은 유지하고, 탐색만 다시 넓힌다.
        tracker.Add(null, Now.AddSeconds(60));
        Assert.Equal(300, tracker.OffsetMs!.Value, 3);
        Assert.Equal(SyncAudioOffsetTracker.FullSearchRangeMs, tracker.SearchRangeMs(Now.AddSeconds(60)));
    }

    [Fact]
    public void TrackerIgnoresWeakOrScatteredMeasurements()
    {
        var tracker = new SyncAudioOffsetTracker();
        tracker.Add(new SyncAudioMatch(-300, Score: 0.2, SecondScore: 0.1), Now);
        tracker.Add(new SyncAudioMatch(-300, Score: 0.5, SecondScore: 0.46), Now.AddSeconds(1));
        tracker.Add(new SyncAudioMatch(-300, Score: 0.6, SecondScore: 0.2), Now.AddSeconds(2));
        tracker.Add(new SyncAudioMatch(900, Score: 0.6, SecondScore: 0.2), Now.AddSeconds(3));
        tracker.Add(new SyncAudioMatch(-2000, Score: 0.6, SecondScore: 0.2), Now.AddSeconds(4));

        Assert.Null(tracker.OffsetMs);
    }

    private static SyncAudioFrames Capture(
        short[] sound,
        short[]? ownSound,
        double ownLevel,
        double mediaStartSeconds,
        double playbackRate = 1)
    {
        var buffer = new SyncAudioFeatureBuffer();
        const int chunkSamples = 2000;
        var sequence = 0L;
        for (var start = 0; start + chunkSamples <= sound.Length; start += chunkSamples)
        {
            var samples = new short[chunkSamples];
            for (var index = 0; index < chunkSamples; index++)
            {
                var value = sound[start + index] + (ownSound is null ? 0 : ownSound[start + index] * ownLevel);
                samples[index] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            }

            buffer.Add(new SyncAudioChunk(
                sequence++,
                mediaStartSeconds + start * playbackRate / SyncAudioFeatureBuffer.SampleRate,
                playbackRate,
                samples));
        }

        return buffer.Snapshot();
    }

    /// <summary>길이와 음높이, 세기가 제각각인 소리 조각을 이어 붙여 방송 소리처럼 변화가 많은 신호를 만든다.</summary>
    private static short[] CreateProgramSound(int seed, int seconds)
    {
        var random = new Random(seed);
        var samples = new short[SyncAudioFeatureBuffer.SampleRate * seconds];
        var position = 0;
        while (position < samples.Length)
        {
            var length = random.Next(400, 2400);
            var frequency = 250 + random.NextDouble() * 3200;
            var second = 250 + random.NextDouble() * 3200;
            var amplitude = random.NextDouble() < 0.2 ? 0 : 1500 + random.NextDouble() * 6000;
            for (var index = 0; index < length && position < samples.Length; index++, position++)
            {
                var time = (double)position / SyncAudioFeatureBuffer.SampleRate;
                var value = Math.Sin(2 * Math.PI * frequency * time) + 0.6 * Math.Sin(2 * Math.PI * second * time);
                samples[position] = (short)(amplitude * value * 0.5 + (random.NextDouble() - 0.5) * 200);
            }
        }

        return samples;
    }

    private static short[] Resample(short[] source, double rate)
    {
        var result = new short[(int)(source.Length / rate)];
        for (var index = 0; index < result.Length; index++)
        {
            result[index] = source[Math.Min(source.Length - 1, (int)(index * rate))];
        }

        return result;
    }
}
