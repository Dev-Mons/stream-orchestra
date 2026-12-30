using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

// All entry points and continuations run on the recording window's dispatcher.
// No await between the final slot check and registering the job with the window.
internal sealed class RecordingScheduler(
    TimeProvider clock,
    int capacity,
    IReadOnlyCollection<RecordingSessionViewModel> active,
    Func<bool> exitPending,
    Func<string, CancellationToken, Task<string?>> lookup,
    Func<string, bool> lowSpace,
    Action<RecordingSessionViewModel, string, string?, string?, bool> start,
    Action<RecordingSessionViewModel> stop) : IDisposable
{
    private static readonly int[] RetrySeconds = [5, 15, 30];
    private readonly Dictionary<RecordingSessionViewModel, Job> _jobs = [];
    private readonly long _origin = clock.GetTimestamp();
    private TimeSpan Elapsed => clock.GetElapsedTime(_origin);

    private sealed class Job(RecordingSchedule schedule, string channel, string? username, string? password,
        DateTimeOffset now, TimeSpan elapsed, bool useExplorer) : IDisposable
    {
        public readonly RecordingSchedule Schedule = schedule;
        public readonly string Channel = channel;
        public readonly string? Username = username;
        public readonly string? Password = password;
        public readonly bool UseExplorer = useExplorer;
        public readonly CancellationTokenSource Lifetime = new();
        public DateTimeOffset LastUtc = now;
        public TimeSpan LastTick = elapsed;
        public string ClockNote = "";
        public string WaitingReason = "";
        public TimeSpan NextCheck;
        public TimeSpan? FirstStart;
        public int Retries;
        public bool Checking;
        public bool Running;
        public string? Broadcast;

        public void Dispose()
        {
            Lifetime.Cancel();
            Lifetime.Dispose();
        }
    }

    public bool HasPending => _jobs.Count > 0;

    public bool Duplicate(RecordingSessionViewModel session)
    {
        var key = ChannelKey(session.StreamUrl);
        return active.Any(other => other == session ||
            StringComparer.OrdinalIgnoreCase.Equals(ChannelKey(other.StreamUrl), key));
    }

    private static string ChannelKey(string url)
    {
        if (SoopChannel.Id(url) is { } id) return id;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.Host is "play.afreecatv.com" or "bj.afreecatv.com" &&
            uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var legacy, ..])
            return legacy;
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public void Arm(RecordingSessionViewModel session, RecordingSchedule schedule,
        string? username = null, string? password = null, bool useExplorer = false)
    {
        if (exitPending() || session.IsActive || _jobs.ContainsKey(session)) return;
        if (!schedule.IsValid || SoopChannel.Id(session.StreamUrl) is not { } channel)
            throw new ArgumentException("예약 채널과 시간, 폴더를 확인해 주세요.");
        if (!useExplorer && session.RequiresCredentials && (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)))
        {
            session.SetSchedule(schedule, "인증 필요 · 일시 정지", paused: true);
            return;
        }
        _jobs.Add(session, new(schedule, channel, username, password, clock.GetUtcNow(), Elapsed, useExplorer));
        session.SetSchedule(schedule, schedule.StartAt == null ? "방송 시작 대기" : "예약 시각 대기");
    }

    public void Cancel(RecordingSessionViewModel session)
    {
        if (session.HasSchedule) Finish(session, "사용자 취소 · 예약 중지");
    }

    public void Pause(RecordingSessionViewModel session, string reason = "일시 정지 · 재개 대기")
    {
        if (!_jobs.Remove(session, out var job)) return;
        job.Dispose();
        session.SetSchedule(job.Schedule, reason, paused: true);
    }

    private void Finish(RecordingSessionViewModel session, string message, bool authenticate = false)
    {
        if (_jobs.Remove(session, out var job))
        {
            message = job.ClockNote + message;
            job.Dispose();
            if (job.Running) stop(session);
        }
        session.SetSchedule(authenticate ? session.Schedule : null, message, authenticate, authenticate);
    }

    public Task TickAsync() => _jobs.Count == 0 ? Task.CompletedTask :
        Task.WhenAll(_jobs.ToArray().Select(pair => CheckAsync(pair.Key, pair.Value)));

    // Wall time sets absolute boundaries. Backoff and maximum duration use monotonic time.
    private bool Due(RecordingSessionViewModel session, Job job)
    {
        var now = clock.GetUtcNow();
        var elapsed = Elapsed;
        var interval = elapsed - job.LastTick;
        if ((now - job.LastUtc - interval).Duration() > TimeSpan.FromSeconds(2))
            job.ClockNote = "시스템 시간 변경 · ";
        else if (interval >= TimeSpan.FromSeconds(30))
            job.ClockNote = "절전 복귀 또는 타이머 지연 · ";
        job.LastUtc = now;
        job.LastTick = elapsed;

        if (now >= job.Schedule.EndAt ||
            job.FirstStart is { } startTime && job.Schedule.MaxDuration is { } duration && elapsed - startTime >= duration)
        {
            Finish(session, job.Broadcast == null ? "종료 시각 경과 · 예약 건너뜀" :
                job.Schedule.MaxDuration != null ? "최대 길이 도달 · 예약 종료" : "종료 시각 도달 · 예약 종료");
            return false;
        }
        if (job.Running)
        {
            if (lowSpace(session.OutputFolder)) Finish(session, "저장 공간 부족 · 녹화 중지");
            else session.SetSchedule(job.Schedule, job.ClockNote + "예약 녹화 중");
            return false;
        }
        if (exitPending()) return false;
        if (now < job.Schedule.StartAt)
        {
            session.SetSchedule(job.Schedule, job.ClockNote + "예약 시각 대기");
            return false;
        }
        if (elapsed < job.NextCheck)
        {
            session.SetSchedule(job.Schedule, job.ClockNote + job.WaitingReason);
            return false;
        }
        if (Duplicate(session))
        {
            Finish(session, "중복 방송 · 이미 녹화 중이라 건너뜀");
            return false;
        }
        if (active.Count >= capacity)
        {
            session.SetSchedule(job.Schedule, job.ClockNote + $"동시 {capacity}개 한도 · 빈자리 대기");
            return false;
        }
        return true;
    }

    private async Task CheckAsync(RecordingSessionViewModel session, Job job)
    {
        if (!Due(session, job) || job.Checking) return;
        job.Checking = true;
        var token = job.Lifetime.Token;
        try
        {
            session.SetSchedule(job.Schedule, job.ClockNote + "방송 상태 확인 중");
            string? broadcast;
            try
            {
                broadcast = await lookup(job.Channel, token);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Failed(session, job, RecordingFailurePolicy.Classify(ex), "방송 조회");
                return;
            }

            if (token.IsCancellationRequested || !Due(session, job)) return;
            if (job.Broadcast != null && job.Broadcast != broadcast)
            {
                Finish(session, "방송 종료 · 재연결 중단");
                return;
            }
            if (broadcast is null)
            {
                job.NextCheck = Elapsed + TimeSpan.FromSeconds(30);
                job.WaitingReason = "방송 시작 대기 · 30초마다 확인";
                session.SetSchedule(job.Schedule, job.ClockNote + job.WaitingReason);
                return;
            }
            if (lowSpace(session.OutputFolder))
            {
                Finish(session, "저장 공간 부족 · 예약 건너뜀");
                return;
            }
            job.Broadcast = broadcast;
            job.FirstStart ??= Elapsed;
            job.Running = true;
            session.SetSchedule(job.Schedule, job.ClockNote + "예약 녹화 중");
            start(session, broadcast, job.Username, job.Password, job.UseExplorer);
        }
        finally
        {
            job.Checking = false;
        }
    }

    public void Completed(RecordingSessionViewModel session, RecordingResult result)
    {
        if (!_jobs.TryGetValue(session, out var job) || !job.Running) return;
        job.Running = false;
        if (result.Completion == RecordingCompletion.Completed)
            Finish(session, "방송 종료 · 녹화 완료");
        else if (result.Completion == RecordingCompletion.Stopped)
            Finish(session, "녹화 중지");
        else
            Failed(session, job, result.Failure, "녹화 연결");
    }

    private void Failed(RecordingSessionViewModel session, Job job, RecordingFailure failure, string step)
    {
        if (failure == RecordingFailure.Transient && job.Retries < RetrySeconds.Length)
        {
            var seconds = RetrySeconds[job.Retries++];
            job.NextCheck = Elapsed + TimeSpan.FromSeconds(seconds);
            job.WaitingReason = $"{step} 일시 오류 · {seconds}초 후 재시도 {job.Retries}/{RetrySeconds.Length}";
            session.SetSchedule(job.Schedule, job.ClockNote + job.WaitingReason);
            return;
        }
        Finish(session, failure switch
        {
            RecordingFailure.Authentication => "인증 필요 · 예약 일시 정지",
            RecordingFailure.Protected => "DRM 보호 · 예약 종료",
            RecordingFailure.Permission => "저장 권한 없음 · 예약 중지",
            RecordingFailure.DiskFull => "저장 공간 부족 · 예약 중지",
            RecordingFailure.Ended => "방송 종료 · 예약 종료",
            RecordingFailure.Transient => $"{step} 실패 · 재시도 한도 도달",
            _ => $"{step} 실패 · 원인 확인 필요"
        }, failure == RecordingFailure.Authentication);
    }

    public void Dispose()
    {
        foreach (var job in _jobs.Values) job.Dispose();
        _jobs.Clear();
    }
}
