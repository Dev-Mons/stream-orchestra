using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using StreamOrchestra.App.Views;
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
    public async Task BatchDialogShowsMemberDetailsAndLimitsBulkChecksToVisibleSoop()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var coordinator = new StreamSyncCoordinator([CreateTarget(1, now, 197), CreateTarget(3, now, 197)]);
                coordinator.AddMember(1);
                coordinator.AddMember(3);
                var dialog = new SyncBatchDialog(() =>
                [
                    new(1, "첫 방송", "one", true, true),
                    new(2, "둘째 방송", "two", true, true),
                    new(3, "숨은 방송", "three", false, false),
                    new(4, "기타", "other", true, false),
                    new(5, "", "", true, false)
                ], coordinator);
                dialog.Measure(new Size(680, 620));
                var panels = dialog.Rows.Children.Cast<Border>().Select(border => (StackPanel)border.Child).ToArray();
                var headers = panels.Select(panel => (DockPanel)panel.Children[0]).ToArray();
                var checks = headers.Select(header => header.Children.OfType<CheckBox>().Single()).ToArray();
                var labels = headers.Select(header => header.Children.OfType<TextBlock>().Single().Text).ToArray();
                Assert.Contains("포함됨", labels[0]);
                Assert.Contains("화면 밖", labels[2]);
                Assert.Contains("비SOOP", labels[3]);
                Assert.Contains("빈 칸", labels[4]);
                Assert.Contains("마지막 확인", ((TextBlock)panels[0].Children[1]).Text);
                Assert.Equal([1, 2, 3], dialog.EditableIds);
                Assert.Equal([1, 3], dialog.SelectedIds);
                dialog.SelectVisibleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal([1, 2, 3], dialog.SelectedIds);
                var pin = headers[1].Children.OfType<RadioButton>().Single();
                Assert.True(pin.IsEnabled && pin.Focusable);
                pin.IsChecked = true;
                Assert.Equal(2, dialog.ReferenceId);
                Assert.False(dialog.Automatic.IsChecked);
                dialog.ClearVisible.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal([3], dialog.SelectedIds);
                Assert.True(dialog.Automatic.IsChecked);
                Assert.Null(dialog.ReferenceId);
                dialog.Close();
                finished.SetResult();
            }
            catch (Exception ex)
            {
                finished.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task BatchEditsAndPresetRoundTripKeepUniqueMembersAndDelays(int count)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = Enumerable.Range(1, count).ToArray();
        var coordinator = new StreamSyncCoordinator(ids.Select(id => CreateTarget(id, now, 197)).ToArray());
        Assert.True(await coordinator.ApplyMembershipAsync(ids, ids.Concat(ids)));
        foreach (var id in ids) coordinator.SetManualDelay(id, -10 * id);
        Assert.True(coordinator.SetReference(count));
        Assert.False(coordinator.SetReference(17));
        Assert.False(await coordinator.ApplyMembershipAsync(ids, ids));
        Assert.True(await coordinator.StartAsync());
        var reference = coordinator.CreateViewState(now).Members.Last();
        Assert.True(reference.CanBeAudioReference);
        Assert.Equal("소리 기준", reference.StatusText);
        coordinator.SetAudioAlignmentEnabled(false);
        var preset = coordinator.CapturePreset();
        await coordinator.StopAsync();
        coordinator.LoadPreset(new SyncGroupPreset());
        Assert.True(coordinator.IsAudioAlignmentEnabled);
        Assert.Null(coordinator.ReferenceSlotId);
        coordinator.LoadPreset(preset);
        Assert.False(coordinator.IsEnabled);
        Assert.False(coordinator.IsAudioAlignmentEnabled);
        Assert.Equal(count, coordinator.ReferenceSlotId);
        var members = coordinator.CapturePreset().Members;
        Assert.Equal(ids, members.Select(member => member.SlotId));
        Assert.All(members, member => Assert.Equal(member.SlotId * -10, member.ManualDelayMs));
        // 마지막 칸은 화면 밖 멤버로 간주해 보이는 칸만 제거한다.
        Assert.True(await coordinator.ApplyMembershipAsync(ids.SkipLast(1), [count + 1]));
        Assert.Equal(-10 * count, Assert.Single(coordinator.CapturePreset().Members).ManualDelayMs);
        Assert.True(await coordinator.ApplyMembershipAsync([count], []));
        Assert.Null(coordinator.ReferenceSlotId);
        Assert.Contains("제거", coordinator.ReferenceNotice);
    }

    [Fact]
    public async Task ReplaceReferenceWithoutAutomaticTransitionAndRetainWhenAudioDisabled()
    {
        var now = DateTimeOffset.UtcNow;
        var second = CreateTarget(2, now, 197);
        var coordinator = await StartAsync(CreateTarget(1, now, 197), second, CreateTarget(3, now, 197));
        coordinator.SetReference(1);
        var released = 0;
        coordinator.ReferenceReleased += () => released++;
        await coordinator.ApplyMembershipAsync([1, 2, 3], [2, 3], 2, updateReference: true);
        Assert.Equal(2, coordinator.ReferenceSlotId);
        await coordinator.TickAsync(now);
        coordinator.SetAudioAlignmentEnabled(false);
        second.Snapshot = null;
        await coordinator.TickAsync(now);
        await coordinator.TickAsync(now.AddMinutes(1));
        Assert.Equal(2, coordinator.ReferenceSlotId);
        Assert.Equal(0, released);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task ReferenceSignalLossAndReturnKeepDelaysAndShowEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var pinned = CreateTarget(3, now, 197);
        var coordinator = await StartAsync(CreateTarget(1, now, 197), CreateTarget(2, now, 197), pinned);
        coordinator.SetManualDelay(3, 100);
        coordinator.SetReference(3);
        await coordinator.TickAsync(now);
        var before = coordinator.CreateViewState(now).Members.Last();
        Assert.Equal("소리 기준", before.StatusText);
        Assert.Equal(now, before.LastConfirmedAtUtc);
        Assert.Contains("(시간축)", before.DetailText);
        Assert.NotNull(before.ErrorMs);
        foreach (var label in new[] { "보정 근거", "마지막 확인", "버퍼 길이", "수동 지연", "현재 오차" })
            Assert.Contains(label, before.DetailText);
        var saved = pinned.Snapshot;
        pinned.Snapshot = null;
        await coordinator.TickAsync(now);
        var members = coordinator.CreateViewState(now).Members;
        Assert.Null(coordinator.ReferenceSlotId);
        Assert.Contains("자동 선택", coordinator.ReferenceNotice);
        Assert.Equal("소리 기준", members[0].StatusText);
        Assert.Equal("신호 대기", members[2].StatusText);
        Assert.Equal(now, members[2].LastConfirmedAtUtc);
        Assert.Null(members[2].ErrorMs);
        Assert.Null(members[2].BufferSec);
        pinned.Snapshot = saved;
        await coordinator.TickAsync(now);
        var recovered = coordinator.CreateViewState(now).Members.Last();
        Assert.Equal("서버 시각", recovered.StatusText);
        Assert.Equal(100, recovered.ManualDelayMs);
        pinned.Timeline = null;
        await coordinator.TickAsync(now);
        Assert.Contains("추정", coordinator.CreateViewState(now).Members.Last().DetailText);
        await coordinator.StopAsync();
    }

    [Fact]
    public async Task ReplacedReferenceRejoinsWithoutOldCalibration()
    {
        var now = DateTimeOffset.UtcNow;
        var pinned = CreateTarget(2, now, 197);
        var coordinator = await StartAsync(CreateTarget(1, now, 197), pinned, CreateTarget(3, now, 197));
        coordinator.SetManualDelay(1, 180);
        coordinator.SetManualDelay(2, 300);
        coordinator.SetReference(2);
        await coordinator.TickAsync(now);
        pinned.ReplacementUrl = "https://play.sooplive.com/new";
        await coordinator.TickAsync(now);
        Assert.Null(coordinator.ReferenceSlotId);
        Assert.Contains("방송 변경", coordinator.ReferenceNotice);
        var replaced = coordinator.CreateViewState(now).Members[1];
        Assert.Contains("일시 제외", replaced.StatusText);
        Assert.Null(replaced.LastConfirmedAtUtc);
        Assert.Null(replaced.ErrorMs);
        Assert.Equal(0, replaced.ManualDelayMs);
        await coordinator.TickAsync(now);
        await coordinator.TickAsync(now);
        var members = coordinator.CreateViewState(now).Members;
        Assert.Equal(3, members.Count);
        Assert.Equal(180, members[0].ManualDelayMs);
        Assert.Equal("서버 시각", members[1].StatusText);
        await coordinator.StopAsync();
    }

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

        async Task<string> WaitForCorrection(int index)
        {
            for (var attempt = 0; attempt < 60; attempt++)
            {
                await coordinator.TickAsync(now.AddSeconds(1.1 * (attempt + 1)));
                await Task.Delay(100);
                var status = coordinator.CreateViewState(now).Members[index].StatusText;
                if (status.StartsWith("소리 보정", StringComparison.Ordinal)) return status;
            }

            return coordinator.CreateViewState(now).Members[index].StatusText;
        }

        Assert.Equal("소리 보정 -300ms", await WaitForCorrection(1));
        Assert.Equal("소리 기준", coordinator.CreateViewState(now).Members[0].StatusText);

        // 둘 다 같은 미디어 시간에 있었으므로, 이제 other는 0.3초 앞으로 가야 맞는다.
        await coordinator.TickAsync(now);
        Assert.True(
            LastRate(other) - LastRate(reference) >= 0.015,
            $"reference {LastRate(reference)}, other {LastRate(other)}");

        var confirmed = coordinator.CreateViewState(now).Members[1].LastConfirmedAtUtc;
        Assert.NotNull(confirmed);
        var later = now.AddSeconds(30);
        await coordinator.TickAsync(later);
        var held = coordinator.CreateViewState(later).Members[1];
        Assert.Contains("소리 보정 유지", held.StatusText);
        Assert.Equal(confirmed, held.LastConfirmedAtUtc);
        Assert.Contains("(소리)", held.DetailText);
        Assert.Equal(confirmed, coordinator.CreateViewState(later).Members[0].LastConfirmedAtUtc);

        coordinator.SetAudioAlignmentEnabled(false);
        Assert.False(reference.IsCapturing || other.IsCapturing);
        Assert.Equal("서버 시각", coordinator.CreateViewState(now).Members[1].StatusText);
        coordinator.SetAudioAlignmentEnabled(true);
        Assert.True(reference.IsCapturing && other.IsCapturing);
        Assert.Equal("서버 시각", coordinator.CreateViewState(now).Members[1].StatusText);

        coordinator.SetReference(2);
        reference.RaiseAudio(sound, mediaStartSeconds: 150.0);
        other.RaiseAudio(sound, mediaStartSeconds: 150.3);
        Assert.Equal("소리 보정 +300ms", await WaitForCorrection(0));
        Assert.Equal("소리 기준", coordinator.CreateViewState(now).Members[1].StatusText);
        other.ReplacementUrl = "https://play.sooplive.com/replacement";
        await coordinator.TickAsync(now);
        Assert.Null(coordinator.ReferenceSlotId);
        Assert.Equal("서버 시각", coordinator.CreateViewState(now).Members[0].StatusText);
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

        public string? ReplacementUrl { get; set; }

        public string CurrentUrl => ReplacementUrl ?? $"https://play.sooplive.com/channel-{SlotId}";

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
