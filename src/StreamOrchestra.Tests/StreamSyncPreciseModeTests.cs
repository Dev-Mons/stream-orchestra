using System.Diagnostics;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

/// <summary>
/// 조각 번호로 맞춘 고정 오프셋(정밀 시계)이 있는 방송에서만 켜지는 동작을 확인한다.
/// 기본 안전 딜레이 3초에서 목표 미디어 시간은 197초다(오프셋이 미디어 200초를 현재 시각에 대응시킨다).
/// </summary>
public sealed class StreamSyncPreciseModeTests
{
    [Fact]
    public async Task SmallErrorsGetProportionalRateInsteadOfTheWideLegacyDeadband()
    {
        var now = DateTimeOffset.UtcNow;
        var onTarget = CreateTarget(1, now, currentTime: 197.0);
        var behind = CreateTarget(2, now, currentTime: 196.8);
        var coordinator = await StartAsync(onTarget, behind);

        Assert.Equal(1, LastRate(onTarget), 2);
        Assert.InRange(LastRate(behind), 1.010, 1.025);
        Assert.DoesNotContain(behind.Commands, command => command.Type == SyncCommandType.Seek);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task LargeErrorSeeksOnceInsideTheBufferAfterItIsConfirmed()
    {
        var now = DateTimeOffset.UtcNow;
        var onTarget = CreateTarget(1, now, currentTime: 197.0);
        var farBehind = CreateTarget(2, now, currentTime: 195.0);
        var coordinator = await StartAsync(onTarget, farBehind);

        Assert.Equal(1.04, LastRate(farBehind), 3);
        await coordinator.TickAsync(now);
        Assert.DoesNotContain(farBehind.Commands, command => command.Type == SyncCommandType.Seek);

        await coordinator.TickAsync(now);
        var seek = Assert.Single(farBehind.Commands, command => command.Type == SyncCommandType.Seek);
        Assert.Equal(197.0, seek.Value!.Value, 1);

        // 직후에는 같은 오차가 보여도 다시 건너뛰지 않는다.
        for (var tick = 0; tick < 4; tick++)
        {
            await coordinator.TickAsync(now);
        }

        Assert.Single(farBehind.Commands, command => command.Type == SyncCommandType.Seek);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task SeekIsSkippedWhenTheTargetIsNotBuffered()
    {
        var now = DateTimeOffset.UtcNow;
        var onTarget = CreateTarget(1, now, currentTime: 197.0);
        var farBehind = CreateTarget(2, now, currentTime: 195.0);
        farBehind.Snapshot = farBehind.Snapshot! with { BufferedRanges = [new MediaTimeRange(100, 196)] };
        var coordinator = await StartAsync(onTarget, farBehind);

        for (var tick = 0; tick < 5; tick++)
        {
            await coordinator.TickAsync(now);
        }

        Assert.DoesNotContain(farBehind.Commands, command => command.Type == SyncCommandType.Seek);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task CommonSoundMovesTheOtherStreamRelativeToTheReference()
    {
        var now = DateTimeOffset.UtcNow;
        var reference = CreateTarget(1, now, currentTime: 197.0);
        var other = CreateTarget(2, now, currentTime: 197.0);
        var coordinator = await StartAsync(reference, other);
        Assert.True(reference.IsCapturing && other.IsCapturing);

        // 같은 소리가 other에서는 미디어 시간으로 0.3초 뒤에 들린다. 즉 other의 시계가 300ms 앞서 있다.
        var sound = CreateProgramSound(seconds: 40);
        reference.RaiseAudio(sound, mediaStartSeconds: 150.0);
        other.RaiseAudio(sound, mediaStartSeconds: 150.3);

        var status = "";
        for (var attempt = 0; attempt < 60 && !status.StartsWith("소리 보정", StringComparison.Ordinal); attempt++)
        {
            await coordinator.TickAsync(now.AddSeconds(1.1 * (attempt + 1)));
            await Task.Delay(100);
            status = coordinator.CreateViewState(now).Members[1].StatusText;
        }

        Assert.Equal("소리 보정 -300ms", status);
        Assert.Equal("소리 기준", coordinator.CreateViewState(now).Members[0].StatusText);

        // 둘 다 같은 미디어 시간에 있었으므로, 이제 other는 0.3초 앞으로 가야 맞는다.
        await coordinator.TickAsync(now);
        Assert.True(
            LastRate(other) - LastRate(reference) >= 0.015,
            $"reference {LastRate(reference)}, other {LastRate(other)}");

        coordinator.SetAudioAlignmentEnabled(false);
        Assert.False(reference.IsCapturing || other.IsCapturing);
        Assert.Equal("서버 시각", coordinator.CreateViewState(now).Members[1].StatusText);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task CaptureStopsWithTheGroup()
    {
        var now = DateTimeOffset.UtcNow;
        var first = CreateTarget(1, now, currentTime: 197.0);
        var second = CreateTarget(2, now, currentTime: 197.0);
        var coordinator = await StartAsync(first, second);

        await coordinator.StopAsync();

        Assert.False(first.IsCapturing || second.IsCapturing);
    }

    private static async Task<StreamSyncCoordinator> StartAsync(params FakeTarget[] targets)
    {
        var coordinator = new StreamSyncCoordinator(targets);
        foreach (var target in targets)
        {
            Assert.True(coordinator.AddMember(target.SlotId));
        }

        Assert.True(await coordinator.StartAsync());
        return coordinator;
    }

    private static double LastRate(FakeTarget target) =>
        target.Commands.Last(command => command.Type == SyncCommandType.SetRate).Value!.Value;

    private static FakeTarget CreateTarget(int slotId, DateTimeOffset observedAt, double currentTime)
    {
        var ticks = Stopwatch.GetTimestamp();
        return new FakeTarget
        {
            SlotId = slotId,
            Snapshot = new SyncMemberSnapshot
            {
                HasVideo = true,
                IsSoop = true,
                CurrentTime = currentTime,
                PlaybackRate = 1,
                ReadyState = 4,
                BufferSec = 5,
                SeekableStart = 100,
                SeekableEnd = 202,
                BufferedRanges = [new MediaTimeRange(100, 202)],
                SeekableRanges = [new MediaTimeRange(100, 202)],
                CurrentBufferedRange = new MediaTimeRange(100, 202),
                CurrentSeekableRange = new MediaTimeRange(100, 202),
                HostReceivedMonotonicTicks = ticks,
                HostMonotonicFrequency = Stopwatch.Frequency,
                EffectiveMediaTimeSeconds = currentTime,
                MediaClockSource = SyncPlayerClockSource.RequestVideoFrameCallback,
                ObservedAtUtc = observedAt
            },
            Timeline = new TimelineObservation
            {
                Source = SyncTimelineSource.SegmentWrappedAt,
                EdgeUtc = observedAt,
                MediaToUtcOffsetMs = observedAt.ToUnixTimeMilliseconds() - 200000,
                IsMediaOffsetPrecise = true,
                SegmentDurationSec = 1,
                Confidence = 1,
                ObservedAtUtc = observedAt,
                ObservedMonotonicTicks = ticks,
                MonotonicFrequency = Stopwatch.Frequency,
                StaleAfterSeconds = 15,
                PlaylistIdentityHash = $"playlist-{slotId}",
                SourceEpoch = 1,
                IsEpochStable = true,
                IndependentEvidenceCount = 3
            }
        };
    }

    private static short[] CreateProgramSound(int seconds)
    {
        var random = new Random(7);
        var samples = new short[SyncAudioFeatureBuffer.SampleRate * seconds];
        var position = 0;
        while (position < samples.Length)
        {
            var length = random.Next(400, 2400);
            var frequency = 250 + random.NextDouble() * 3200;
            var amplitude = random.NextDouble() < 0.2 ? 0 : 1500 + random.NextDouble() * 6000;
            for (var index = 0; index < length && position < samples.Length; index++, position++)
            {
                var time = (double)position / SyncAudioFeatureBuffer.SampleRate;
                samples[position] = (short)(amplitude * Math.Sin(2 * Math.PI * frequency * time) +
                                            (random.NextDouble() - 0.5) * 200);
            }
        }

        return samples;
    }

    private sealed class FakeTarget : IStreamSyncTarget, ISyncAudioSource
    {
        public required int SlotId { get; init; }

        public string CurrentUrl => $"https://play.sooplive.com/channel-{SlotId}";

        public string CurrentStreamName => $"Stream {SlotId}";

        public string SyncDisplayName => CurrentStreamName;

        public SyncMemberSnapshot? Snapshot { get; set; }

        public TimelineObservation? Timeline { get; set; }

        public SyncMemberSnapshot? LatestSyncSnapshot => Snapshot;

        public TimelineObservation? LatestTimeline => Timeline;

        public List<SyncCommand> Commands { get; } = [];

        public bool IsCapturing { get; private set; }

        public event Action<int, SyncAudioChunk>? SyncAudioChunkReceived;

        public void SetSyncAudioCapture(bool enabled) => IsCapturing = enabled;

        public void RaiseAudio(short[] sound, double mediaStartSeconds)
        {
            const int chunkSamples = 2000;
            for (var start = 0; start + chunkSamples <= sound.Length; start += chunkSamples)
            {
                SyncAudioChunkReceived?.Invoke(SlotId, new SyncAudioChunk(
                    start / chunkSamples,
                    mediaStartSeconds + (double)start / SyncAudioFeatureBuffer.SampleRate,
                    1,
                    sound[start..(start + chunkSamples)]));
            }
        }

        public Task<SyncCommandResult> ExecuteSyncCommandAsync(SyncCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new SyncCommandResult
            {
                CommandId = command.CommandId,
                Stage = SyncCommandStage.Verified,
                WasApplied = true,
                WasVerified = true,
                ObservedMediaTimeSeconds = command.Type == SyncCommandType.Seek ? command.Value : Snapshot?.CurrentTime,
                ObservedPlaybackRate = command.Type switch
                {
                    SyncCommandType.SetRate => command.Value,
                    SyncCommandType.ResetRate => 1,
                    _ => Snapshot?.PlaybackRate
                },
                ObservedPaused = command.Type switch
                {
                    SyncCommandType.Pause => true,
                    SyncCommandType.Resume => false,
                    _ => Snapshot?.Paused
                },
                OutcomeCode = "verified"
            });
        }

        public void SetSyncBadge(SyncBadgeState state)
        {
        }
    }
}
