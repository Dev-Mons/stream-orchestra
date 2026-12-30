using System.Net;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

internal sealed class RecordingClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
    private long _ticks;
    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Jump(int seconds) => _now = _now.AddSeconds(seconds);
    public void Advance(int seconds)
    {
        Jump(seconds);
        _ticks += seconds * TimeSpan.TicksPerSecond;
    }
}

public sealed class RecordingSchedulerTests : IDisposable
{
    private readonly RecordingClock _clock = new();
    private readonly List<RecordingSessionViewModel> _active = [];
    private readonly List<string> _started = [];
    private readonly List<RecordingSessionViewModel> _stopped = [];
    private readonly RecordingScheduler _scheduler;
    private readonly RecordingSchedule _wait = new(null, null, 2, @"D:\video");
    private bool _exit;
    private bool _low;
    private int _lookups;
    private Func<string, CancellationToken, Task<string?>> _lookup =
        (channel, _) => Task.FromResult<string?>(SoopChannel.Play(channel) + "/123");

    public RecordingSchedulerTests()
    {
        _scheduler = new(_clock, 5, _active, () => _exit,
            (channel, token) => { _lookups++; return _lookup(channel, token); }, _ => _low,
            (session, url, _, _, _) => { _started.Add(url); _active.Add(session); }, _stopped.Add);
    }

    private RecordingSessionViewModel Session(string id = "sample", bool auth = false) =>
        new(id, new(SoopChannel.Play(id), _wait.OutputFolder, "720", _clock.GetUtcNow()), requiresCredentials: auth);

    private RecordingSchedule Timed(int start, int end) =>
        new(_clock.GetUtcNow().AddSeconds(start), _clock.GetUtcNow().AddSeconds(end), null, _wait.OutputFolder);

    private void Fail(RecordingSessionViewModel session, RecordingFailure failure)
    {
        _active.Remove(session);
        _scheduler.Completed(session, new(RecordingCompletion.Failed, 1, "failed") { Failure = failure });
    }

    [Fact]
    public async Task WaitDurationAllowsExactlySevenDaysFromActualStart()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait with { MaxMinutes = 10080 });
        _clock.Advance(10);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        _clock.Advance(7 * 24 * 60 * 60 - 1);
        await _scheduler.TickAsync();
        Assert.Empty(_stopped);
        _clock.Advance(1);
        await _scheduler.TickAsync();
        Assert.Same(session, Assert.Single(_stopped));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10081)]
    [InlineData(15372287)]
    [InlineData(int.MaxValue)]
    public async Task InvalidWaitDurationNeverRunsOrSurvivesCatalogNormalization(int minutes)
    {
        using var session = Session();
        var schedule = _wait with { MaxMinutes = minutes };
        Assert.False(schedule.IsValid);
        var item = session.ToCatalogItem() with { Schedule = schedule };
        var catalog = RecordingCatalogStorageService.Normalize(new(_wait.OutputFolder, [item]), _wait.OutputFolder);
        Assert.Null(Assert.Single(catalog.Items).Schedule);
        Assert.Throws<ArgumentException>(() => _scheduler.Arm(session, schedule));
        await _scheduler.TickAsync();
        Assert.Empty(_started);
        Assert.Equal(0, _lookups);
    }

    [Fact]
    public async Task ConcurrentTicksAndChannelAliasesOnlyStartOnce()
    {
        var pending = new TaskCompletionSource<string?>();
        _lookup = (_, _) => pending.Task;
        using var session = Session();
        _scheduler.Arm(session, _wait);
        var tick = _scheduler.TickAsync();
        await _scheduler.TickAsync();
        Assert.Equal(1, _lookups);
        pending.SetResult(session.StreamUrl + "/123");
        await tick;
        using var alias = Session("SAMPLE/123");
        _scheduler.Arm(alias, _wait);
        await _scheduler.TickAsync();
        Assert.Contains("중복 방송", alias.ScheduleStatus);
        Assert.False(alias.HasSchedule);
        Assert.Single(_started);
        Assert.True(_scheduler.Duplicate(alias));
    }

    [Fact]
    public async Task SixthWaitsAndRechecksSlotsAfterLookupAndDuringExit()
    {
        for (int i = 0; i < 4; i++) _active.Add(Session("manual" + i));
        using var scheduled = Session();
        using var sixth = Session("sixth");
        var pending = new TaskCompletionSource<string?>();
        _lookup = (_, _) => pending.Task;
        _scheduler.Arm(sixth, _wait);
        var tick = _scheduler.TickAsync();
        _active.Add(Session("manual5"));
        pending.SetResult(sixth.StreamUrl + "/123");
        await tick;
        Assert.Contains("5개 한도", sixth.ScheduleStatus);
        Assert.Empty(_started);
        _active.RemoveAt(0);
        _exit = true;
        await _scheduler.TickAsync();
        Assert.Empty(_started);
        _exit = false;
        await _scheduler.TickAsync();
        _scheduler.Arm(scheduled, _wait);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        Assert.Equal(5, _active.Count);
        Assert.Contains("빈자리", scheduled.ScheduleStatus);
        _active.RemoveAt(0);
        _lookup = (channel, _) => Task.FromResult<string?>(SoopChannel.Play(channel) + "/996");
        await _scheduler.TickAsync();
        Assert.Equal(5, _active.Count);
        Assert.Equal([sixth.StreamUrl + "/123", scheduled.StreamUrl + "/996"], _started);
    }

    [Fact]
    public async Task OfflinePollThenReconnectUsesSameBroadcastAndOriginalDeadline()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        var live = _lookup;
        _lookup = (_, _) => Task.FromResult<string?>(null);
        await _scheduler.TickAsync();
        Assert.Contains("방송 시작 대기", session.ScheduleStatus);
        _clock.Advance(29);
        await _scheduler.TickAsync();
        Assert.Equal(1, _lookups);
        _lookup = live;
        _clock.Advance(1);
        await _scheduler.TickAsync();
        Fail(session, RecordingFailure.Transient);
        Assert.Contains("5초", session.ScheduleStatus);
        _clock.Jump(3600);
        _clock.Advance(4);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        _clock.Advance(1);
        await _scheduler.TickAsync();
        Assert.Equal(2, _started.Count);
        Assert.Equal(_started[0], _started[1]);
        _clock.Jump(-7200);
        _clock.Advance(114);
        await _scheduler.TickAsync();
        Assert.Empty(_stopped);
        _clock.Advance(1);
        await _scheduler.TickAsync();
        Assert.Same(session, Assert.Single(_stopped));
        Assert.Contains("최대 길이", session.ScheduleStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://play.sooplive.com/sample/124")]
    public async Task DisconnectionNeverRollsOverToAnotherBroadcast(string? next)
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        Fail(session, RecordingFailure.Transient);
        _lookup = (_, _) => Task.FromResult(next);
        _clock.Advance(5);
        await _scheduler.TickAsync();
        Assert.False(session.HasSchedule);
        Assert.Contains("방송 종료", session.ScheduleStatus);
        Assert.Single(_started);
    }

    [Fact]
    public async Task LookupAndConnectionShareBoundedBackoff()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        Fail(session, RecordingFailure.Transient);
        _lookup = (_, _) => throw new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable);
        foreach (var seconds in new[] { 5, 15, 30 })
        {
            var before = _lookups;
            Assert.Contains($"{seconds}초 후", session.ScheduleStatus);
            _clock.Advance(seconds - 1);
            await _scheduler.TickAsync();
            Assert.Equal(before, _lookups);
            _clock.Advance(1);
            await _scheduler.TickAsync();
            Assert.Equal(before + 1, _lookups);
        }
        Assert.Contains("재시도 한도", session.ScheduleStatus);
        _clock.Advance(100);
        await _scheduler.TickAsync();
        Assert.Equal(4, _lookups);
        Assert.False(session.HasSchedule);
    }

    [Theory]
    [InlineData("ERROR: HTTP Error 403: Forbidden", "인증 필요")]
    [InlineData("ERROR: Login required", "인증 필요")]
    [InlineData("ERROR: This video is DRM protected", "DRM 보호")]
    [InlineData("ERROR: [Errno 28] No space left on device", "공간 부족")]
    [InlineData("ERROR: Permission denied", "권한 없음")]
    [InlineData("ERROR: stream has ended", "방송 종료")]
    [InlineData("ERROR: unknown format", "원인 확인")]
    public async Task TerminalFailuresNeverRetry(string line, string reason)
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        Fail(session, RecordingFailurePolicy.FromDiagnostic(line));
        _clock.Advance(50);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        Assert.Contains(reason, session.ScheduleStatus);
        Assert.Equal(reason == "인증 필요", session.SchedulePaused);
        Assert.False(_scheduler.HasPending);
    }

    [Fact]
    public async Task AuthenticationPausesBeforeLookupAndAfterRejection()
    {
        using var session = Session(auth: true);
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        Assert.Equal(0, _lookups);
        Assert.Contains("인증", session.PrimaryActionLabel);
        _lookup = (_, _) => throw new HttpRequestException("401", null, HttpStatusCode.Unauthorized);
        _scheduler.Arm(session, _wait, "user", "do-not-store");
        await _scheduler.TickAsync();
        await _scheduler.TickAsync();
        Assert.Equal(1, _lookups);
        Assert.True(session.SchedulePaused);
        Assert.Empty(_started);
        Assert.Null(session.Request.Password);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoSpaceStopsBeforeOrDuringRecording(bool before)
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        _low = before;
        await _scheduler.TickAsync();
        _low = true;
        await _scheduler.TickAsync();
        Assert.Equal(before ? 0 : 1, _started.Count);
        Assert.Equal(_started.Count, _stopped.Count);
        Assert.Contains("공간 부족", session.ScheduleStatus);
        Assert.False(session.HasSchedule);
    }

    [Fact]
    public async Task SleepAcrossWindowAndClockChangesHaveExplicitReasons()
    {
        using var missed = Session();
        using var valid = Session("valid");
        _scheduler.Arm(missed, Timed(10, 50));
        _scheduler.Arm(valid, Timed(10, 150));
        _clock.Jump(-60);
        await _scheduler.TickAsync();
        Assert.Contains("시스템 시간 변경", missed.ScheduleStatus);
        Assert.Contains("대기", missed.ScheduleStatus);
        _clock.Advance(120);
        await _scheduler.TickAsync();
        Assert.Contains("절전 복귀", missed.ScheduleStatus);
        Assert.Contains("건너뜀", missed.ScheduleStatus);
        Assert.False(missed.HasSchedule);
        Assert.Single(_started);
        Assert.Contains("절전 복귀", valid.ScheduleStatus);
        _clock.Jump(90);
        await _scheduler.TickAsync();
        Assert.Contains("시스템 시간 변경", valid.ScheduleStatus);
        Assert.Contains("종료 시각", valid.ScheduleStatus);
        Assert.Same(valid, Assert.Single(_stopped));
        _clock.Jump(-95);
        await _scheduler.TickAsync();
        Assert.Single(_started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateLookupCannotStartAfterCancelOrDeadline(bool cancel)
    {
        using var session = Session();
        var pending = new TaskCompletionSource<string?>();
        CancellationToken lookupToken = default;
        _lookup = (_, token) => { lookupToken = token; return pending.Task; };
        _scheduler.Arm(session, Timed(-1, 5));
        var tick = _scheduler.TickAsync();
        if (cancel) _scheduler.Cancel(session);
        else _clock.Advance(5);
        pending.SetResult(session.StreamUrl + "/123");
        await tick;
        Assert.True(lookupToken.IsCancellationRequested);
        Assert.Empty(_started);
        Assert.False(session.HasSchedule);
    }

    [Fact]
    public async Task SuccessfulBroadcastEndConsumesScheduleWithoutRetry()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        _active.Remove(session);
        _scheduler.Completed(session, new(RecordingCompletion.Completed, 0, "verified"));
        _clock.Advance(300);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        Assert.Empty(_stopped);
        Assert.Contains("방송 종료", session.ScheduleStatus);
        Assert.False(session.HasSchedule);
    }

    [Fact]
    public async Task ExitCleanupPreservesScheduleAndLateCompletionCannotArmIt()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        _exit = true;
        _scheduler.Pause(session);
        Fail(session, RecordingFailure.Transient);
        _exit = false;
        _clock.Advance(300);
        await _scheduler.TickAsync();
        Assert.Single(_started);
        Assert.True(session.SchedulePaused);
        Assert.Equal(_wait, session.ToCatalogItem().Schedule);
        Assert.False(_scheduler.HasPending);
    }

    [Fact]
    public async Task InvalidStationResponseIsNeitherOfflineNorRetryable()
    {
        using var session = Session();
        _lookup = (_, _) => throw new InvalidDataException();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        _clock.Advance(300);
        await _scheduler.TickAsync();
        Assert.Equal(1, _lookups);
        Assert.Contains("조회 실패", session.ScheduleStatus);
        Assert.False(session.HasSchedule);
        Assert.Empty(_started);
    }

    [Fact]
    public async Task UserStopSuppressesLateErrorAndRetries()
    {
        using var session = Session();
        _scheduler.Arm(session, _wait);
        await _scheduler.TickAsync();
        _scheduler.Cancel(session);
        Fail(session, RecordingFailure.Transient);
        _clock.Advance(20);
        await _scheduler.TickAsync();
        Assert.Contains("사용자 취소", session.ScheduleStatus);
        Assert.Single(_started);
        Assert.Single(_stopped);
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        foreach (var session in _active) session.Dispose();
    }
}
