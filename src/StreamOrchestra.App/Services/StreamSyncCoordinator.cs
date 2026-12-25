using System.Diagnostics;
using System.Windows.Threading;
using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

public sealed class StreamSyncCoordinator
{
    private const int MaximumEffectiveSafetyDelayMs = 30000;
    private const double CorrectionDeadbandMs = 350;
    private const double SignificantDriftThresholdMs = 1500;
    private static readonly TimeSpan SnapshotFreshness = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TimelineFreshness = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PreparationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BufferRecoveryMinimum = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan BufferRecoveryMaximum = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StableWindow = TimeSpan.FromSeconds(60);

    // 정밀 시계(조각 번호로 맞춘 고정 오프셋)가 있는 방송에만 쓰는 촘촘한 보정 값들.
    private const double PreciseDeadbandMs = 25;
    private const double PreciseRateGainPerSecond = 0.08;
    private const double PreciseMaximumRateDelta = 0.04;
    private const double PreciseSeekThresholdMs = 1000;
    private const int PreciseSeekConfirmTicks = 3;
    private const double PreciseSeekBufferMarginSeconds = 0.5;
    private const double GroupLagSmoothing = 0.02;
    private const double GroupLagResetMs = 10000;
    private const int GroupLagWindow = 21;

    // 목표 위치에서 각 방송이 실제로 확보하는 버퍼를 보고 그룹 전체를 조금 더 늦추거나 당긴다.
    // 서버 포장 시각과 플레이어가 조각을 받는 시각 사이에는 방송·CDN마다 다른 지연이 있기 때문이다.
    private const double HeadroomMinimumMs = 1500;
    private const double HeadroomComfortMs = 3500;
    private const double HeadroomRaiseStepMs = 15;
    private const double HeadroomLowerStepMs = 3;
    private const double HeadroomMaximumExtraMs = 8000;
    private const int HeadroomWindow = 16;

    // 방송의 시계가 PC 시계와 미세하게 다르면 비례 보정만으로는 일정한 오차가 남는다. 그 몫을 따로 쌓는다.
    private const double PreciseTrimGainPerTick = 0.004;
    private const double PreciseTrimLimit = 0.01;
    private const double PreciseTrimErrorLimitMs = 300;
    private static readonly TimeSpan PreciseSeekCooldown = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AudioSampleFreshness = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AudioAnalysisInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PreciseTimelineFreshness = TimeSpan.FromSeconds(12);

    private readonly IReadOnlyDictionary<int, IStreamSyncTarget> _targets;
    private readonly Dictionary<int, MemberRuntime> _members = [];
    private readonly DispatcherTimer _timer;
    private readonly Func<long> _monotonicTimestampProvider;
    private readonly long _monotonicFrequency;
    private bool _tickInProgress;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _recoveryStartedAtUtc;
    private DateTimeOffset? _stableSinceUtc;
    private bool _pausedForRecovery;
    private int _minimumSafetyDelayMs = SyncPresetNormalizationService.DefaultMinimumSafetyDelayMs;
    private int _effectiveSafetyDelayMs = SyncPresetNormalizationService.DefaultMinimumSafetyDelayMs;
    private double? _groupLagMs;
    private readonly Queue<double> _recentGroupLags = new();
    private readonly Queue<double> _recentHeadrooms = new();
    private double _headroomExtraMs;
    private bool _audioAnalysisRunning;
    private DateTimeOffset _lastAudioAnalysisAtUtc = DateTimeOffset.MinValue;
    private int? _audioReferenceSlotId;
    private int _audioGeneration;
    private bool _referenceWasReady;
    private DateTimeOffset? _referenceWaitSinceUtc;

    // 환경 변수 STREAM_ORCHESTRA_SYNC_TRACE에 파일 경로를 주면 1초마다 동기화 상태를 한 줄씩 남긴다.
    private readonly string? _tracePath = Environment.GetEnvironmentVariable("STREAM_ORCHESTRA_SYNC_TRACE");
    private DateTimeOffset _lastTraceAtUtc = DateTimeOffset.MinValue;

    public StreamSyncCoordinator(
        IEnumerable<IStreamSyncTarget> targets,
        Func<long>? monotonicTimestampProvider = null,
        long monotonicFrequency = 0)
    {
        _targets = targets.ToDictionary(target => target.SlotId);
        _monotonicTimestampProvider = monotonicTimestampProvider ?? Stopwatch.GetTimestamp;
        _monotonicFrequency = monotonicFrequency > 0 ? monotonicFrequency : Stopwatch.Frequency;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += async (_, _) => await RunTimerTickAsync();
        foreach (var source in _targets.Values.OfType<ISyncAudioSource>())
        {
            source.SyncAudioChunkReceived += ReceiveAudioChunk;
        }
    }

    /// <summary>끄면 소리 비교를 멈추고 서버 시각만으로 맞춘다. 이미 구한 보정값도 버린다.</summary>
    public bool IsAudioAlignmentEnabled { get; private set; } = true;

    public void SetAudioAlignmentEnabled(bool enabled)
    {
        if (IsAudioAlignmentEnabled == enabled)
        {
            return;
        }

        IsAudioAlignmentEnabled = enabled;
        _referenceWaitSinceUtc = null;
        _referenceWasReady = false;
        ResetAudioAlignment();
        ApplyAudioCapture();
        StateChanged?.Invoke();
    }

    private void ReceiveAudioChunk(int slotId, SyncAudioChunk chunk)
    {
        if (IsEnabled && IsAudioAlignmentEnabled && _members.TryGetValue(slotId, out var member))
        {
            member.Audio.Add(chunk);
            member.LastAudioAtUtc = DateTimeOffset.UtcNow;
        }
    }

    private void ApplyAudioCapture()
    {
        foreach (var (slotId, target) in _targets)
        {
            if (target is ISyncAudioSource source)
            {
                source.SetSyncAudioCapture(
                    IsEnabled && IsAudioAlignmentEnabled && _members.ContainsKey(slotId));
            }
        }
    }

    public event Action? StateChanged;

    public bool IsEnabled { get; private set; }

    public SyncRuntimeState RuntimeState { get; private set; } = SyncRuntimeState.Stopped;

    public int MemberCount => _members.Count;

    public int MinimumSafetyDelayMs => _minimumSafetyDelayMs;

    public int EffectiveSafetyDelayMs => _effectiveSafetyDelayMs;

    public int? ReferenceSlotId { get; private set; }
    public string ReferenceNotice { get; private set; } = "";
    public event Action? ReferenceReleased;

    public bool SetReference(int? slotId)
    {
        if (slotId == ReferenceSlotId || (slotId is int id && !_members.ContainsKey(id)))
        {
            return false;
        }

        ReferenceSlotId = slotId;
        ReferenceNotice = "";
        _referenceWasReady = false;
        _referenceWaitSinceUtc = null;
        ResetAudioAlignment();
        StateChanged?.Invoke();
        return true;
    }

    private void ReleaseReference(string reason)
    {
        ReferenceNotice = $"{ReferenceSlotId}번 {reason} · 자동 선택으로 전환";
        ReferenceSlotId = null;
        _referenceWasReady = false;
        _referenceWaitSinceUtc = null;
        ResetAudioAlignment();
        ReferenceReleased?.Invoke();
    }

    private void ResetAudioAlignment()
    {
        _audioGeneration++;
        _audioReferenceSlotId = null;
        _lastAudioAnalysisAtUtc = DateTimeOffset.MinValue;
        foreach (var member in _members.Values)
        {
            member.ResetAudio();
            member.RateTrim = 0;
            member.LargeErrorTicks = 0;
            member.LastErrorMs = null;
        }
    }

    public bool ContainsMember(int slotId) => _members.ContainsKey(slotId);

    public void LoadPreset(SyncGroupPreset? preset)
    {
        var normalized = SyncPresetNormalizationService.Normalize(preset);
        _members.Clear();
        foreach (var member in normalized.Members)
        {
            if (_targets.ContainsKey(member.SlotId))
            {
                _members[member.SlotId] = new MemberRuntime(
                    member.SlotId,
                    member.ManualDelayMs,
                    member.CalibratedStreamUrl);
            }
        }

        _timer.Stop();
        _startedAtUtc = null;
        IsEnabled = false;
        IsAudioAlignmentEnabled = normalized.AudioAlignmentEnabled;
        ReferenceSlotId = normalized.ReferenceSlotId is int id && _members.ContainsKey(id) ? id : null;
        ReferenceNotice = "";
        _referenceWasReady = false;
        _referenceWaitSinceUtc = null;
        ResetAudioAlignment();
        ApplyAudioCapture();
        _minimumSafetyDelayMs = normalized.MinimumSafetyDelayMs;
        _effectiveSafetyDelayMs = _minimumSafetyDelayMs;
        RuntimeState = SyncRuntimeState.Stopped;
        UpdateBadges(DateTimeOffset.UtcNow);
        StateChanged?.Invoke();
    }

    public SyncGroupPreset CapturePreset()
    {
        return SyncPresetNormalizationService.Normalize(new SyncGroupPreset
        {
            AudioAlignmentEnabled = IsAudioAlignmentEnabled,
            ReferenceSlotId = ReferenceSlotId,
            MinimumSafetyDelayMs = _minimumSafetyDelayMs,
            Members = _members.Values
                .OrderBy(member => member.SlotId)
                .Select(member => new SyncMemberPreset
                {
                    SlotId = member.SlotId,
                    ManualDelayMs = member.ManualDelayMs,
                    CalibratedStreamUrl = member.CalibratedStreamUrl
                })
                .ToArray()
        });
    }

    public bool AddMember(int slotId)
    {
        if (!TryAddMember(slotId)) return false;

        ApplyAudioCapture();
        StateChanged?.Invoke();
        return true;
    }

    private bool TryAddMember(int slotId)
    {
        if (_members.ContainsKey(slotId) ||
            _members.Count >= SlotProfileGroupMapping.MaxSlotCount ||
            !_targets.TryGetValue(slotId, out var target))
        {
            return false;
        }

        _members[slotId] = new MemberRuntime(
            slotId,
            0,
            SyncPresetNormalizationService.CreateStreamKey(target.CurrentUrl));
        if (IsEnabled)
        {
            _members[slotId].IsTemporarilyExcluded = true;
            _members[slotId].RejoinReadyTicks = 0;
        }
        return true;
    }

    public Task<bool> RemoveMemberAsync(int slotId) => ApplyMembershipAsync([slotId], []);

    public async Task<bool> ApplyMembershipAsync(IEnumerable<int> editableIds, IEnumerable<int> selectedIds,
        int? referenceId = null, bool updateReference = false)
    {
        var editable = editableIds.ToHashSet();
        var selected = selectedIds.Intersect(editable).ToHashSet();
        var removed = editable.Except(selected).Where(_members.ContainsKey).ToArray();
        foreach (var id in removed)
        {
            _members.Remove(id);
        }

        var changed = removed.Length > 0;
        foreach (var id in selected)
        {
            changed |= TryAddMember(id);
        }

        if (updateReference) changed |= SetReference(referenceId);
        if (!changed) return false;

        if (ReferenceSlotId is int pinned && removed.Contains(pinned))
        {
            ReleaseReference("그룹에서 제거됨");
        }
        else if (_audioReferenceSlotId is int reference && removed.Contains(reference))
        {
            ResetAudioAlignment();
        }

        ApplyAudioCapture();
        var resume = _pausedForRecovery;
        await Task.WhenAll(removed.Select(async id =>
        {
            var target = _targets[id];
            target.SetSyncBadge(new SyncBadgeState(false, RuntimeState, SyncTimelineSource.None, null, ""));
            await target.ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate));
            if (resume && !_members.ContainsKey(id))
            {
                await target.ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.Resume));
            }
        }));

        if (IsEnabled && _members.Count < 2)
        {
            await EnterWaitingStateAsync(DateTimeOffset.UtcNow);
        }
        else
        {
            StateChanged?.Invoke();
        }

        return true;
    }

    public bool SetManualDelay(int slotId, int manualDelayMs)
    {
        if (!_members.TryGetValue(slotId, out var member))
        {
            return false;
        }

        member.LastErrorMs = null;
        member.ManualDelayMs = Math.Clamp(
            manualDelayMs,
            -SyncPresetNormalizationService.MaximumManualDelayMs,
            SyncPresetNormalizationService.MaximumManualDelayMs);
        PrepareMemberForRealign(member, requestImmediateUserSeek: true);
        if (_targets.TryGetValue(slotId, out var target) &&
            SyncPresetNormalizationService.CreateStreamKey(target.CurrentUrl) is { Length: > 0 } streamKey)
        {
            member.CalibratedStreamUrl = streamKey;
        }
        StateChanged?.Invoke();
        return true;
    }

    public bool SetMinimumSafetyDelay(int minimumSafetyDelayMs)
    {
        var clamped = Math.Clamp(
            minimumSafetyDelayMs,
            SyncPresetNormalizationService.MinimumSafetyDelayMs,
            SyncPresetNormalizationService.MaximumSafetyDelayMs);
        if (_minimumSafetyDelayMs == clamped)
        {
            return false;
        }

        _minimumSafetyDelayMs = clamped;
        _effectiveSafetyDelayMs = Math.Max(_effectiveSafetyDelayMs, _minimumSafetyDelayMs);
        _stableSinceUtc = DateTimeOffset.UtcNow;
        StateChanged?.Invoke();
        return true;
    }

    private void PrepareMemberForRealign(
        MemberRuntime member,
        bool requestImmediateUserSeek)
    {
        member.ForceUserSeek = IsEnabled && requestImmediateUserSeek;
    }

    public bool ReconcileMemberStreamIdentity(int slotId)
    {
        if (!_members.TryGetValue(slotId, out var member) || !_targets.TryGetValue(slotId, out var target))
        {
            return false;
        }

        var nextKey = SyncPresetNormalizationService.CreateStreamKey(target.CurrentUrl);
        if (string.IsNullOrWhiteSpace(nextKey))
        {
            if (IsEnabled && IsAudioAlignmentEnabled && ReferenceSlotId == slotId && _referenceWasReady)
            {
                ReleaseReference("방송 연결 종료");
                return true;
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(member.CalibratedStreamUrl))
        {
            member.CalibratedStreamUrl = nextKey;
            return true;
        }

        if (member.CalibratedStreamUrl.Equals(nextKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 교체 전의 속도, 오차, 소리 샘플과 대기 중인 분석 결과를 모두 폐기한다.
        _members[slotId] = new MemberRuntime(slotId, 0, nextKey)
        {
            IsTemporarilyExcluded = IsEnabled
        };
        _audioGeneration++;
        if (ReferenceSlotId == slotId)
        {
            ReleaseReference("방송 변경");
        }
        else if (_audioReferenceSlotId == slotId)
        {
            ResetAudioAlignment();
        }
        return true;
    }

    public async Task<bool> StartAsync()
    {
        if (_members.Count < 2)
        {
            return false;
        }

        IsEnabled = true;
        RuntimeState = SyncRuntimeState.Preparing;
        var now = DateTimeOffset.UtcNow;
        _startedAtUtc = now;
        _stableSinceUtc = now;
        _recoveryStartedAtUtc = null;
        _pausedForRecovery = false;
        foreach (var member in _members.Values)
        {
            member.IsTemporarilyExcluded = false;
            member.BufferingSinceUtc = null;
            member.RejoinReadyTicks = 0;
            member.LastErrorMs = null;
            member.ForceUserSeek = member.ManualDelayMs != 0;
            member.LargeErrorTicks = 0;
            member.LastAutoSeekAtUtc = null;
            member.RateTrim = 0;
            member.Audio.Clear();
        }

        _groupLagMs = null;
        _recentGroupLags.Clear();
        _recentHeadrooms.Clear();
        _headroomExtraMs = 0;
        ApplyAudioCapture();
        _effectiveSafetyDelayMs = CalculateBaseSafetyDelay(now, GetControllableMembers(now));
        _timer.Start();
        StateChanged?.Invoke();
        await TickAsync(now);
        return true;
    }

    public async Task StopAsync()
    {
        _timer.Stop();
        IsEnabled = false;
        _referenceWasReady = false;
        _referenceWaitSinceUtc = null;
        ResetAudioAlignment();
        RuntimeState = SyncRuntimeState.Stopped;
        _startedAtUtc = null;
        _recoveryStartedAtUtc = null;
        _stableSinceUtc = null;
        ApplyAudioCapture();

        var resumePausedMembers = _pausedForRecovery;
        _pausedForRecovery = false;
        await Task.WhenAll(_members.Keys.Select(async slotId =>
        {
            if (_targets.TryGetValue(slotId, out var target))
            {
                await target.ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate));
                if (resumePausedMembers)
                {
                    await target.ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.Resume));
                }
                target.SetSyncBadge(new SyncBadgeState(false, RuntimeState, SyncTimelineSource.None, null, ""));
            }
        }));

        StateChanged?.Invoke();
    }

    public async Task TickAsync(DateTimeOffset now)
    {
        if (!IsEnabled)
        {
            return;
        }

        foreach (var slotId in _members.Keys.ToArray())
        {
            ReconcileMemberStreamIdentity(slotId);
        }

        var controllable = GetControllableMembers(now);
        SelectAudioReference(now, controllable);
        if (await TryRejoinRecoveredMembersAsync(now, controllable))
        {
            return;
        }

        var active = controllable.Where(item => !item.Member.IsTemporarilyExcluded).ToArray();
        if (active.Length < 2)
        {
            if (RuntimeState == SyncRuntimeState.Preparing &&
                now - (_startedAtUtc ?? now) < PreparationTimeout)
            {
                UpdateBadges(now);
                StateChanged?.Invoke();
                return;
            }

            await EnterWaitingStateAsync(now);
            return;
        }

        var allConfiguredMembersReady = _members.Count == active.Length;
        if (RuntimeState == SyncRuntimeState.Preparing &&
            !allConfiguredMembersReady &&
            now - (_startedAtUtc ?? now) < PreparationTimeout)
        {
            UpdateBadges(now);
            StateChanged?.Invoke();
            return;
        }

        if (RuntimeState == SyncRuntimeState.Recovering)
        {
            await ContinueRecoveryAsync(now, controllable);
            return;
        }

        foreach (var item in active)
        {
            if (item.Snapshot.Buffering)
            {
                item.Member.BufferingSinceUtc ??= now;
                var bufferingDuration = now - item.Member.BufferingSinceUtc;
                var hasSignificantDrift = item.Member.LastErrorMs is { } lastError &&
                                          Math.Abs(lastError) >= SignificantDriftThresholdMs;
                if ((bufferingDuration >= BufferRecoveryMinimum && hasSignificantDrift) ||
                    bufferingDuration >= BufferRecoveryMaximum)
                {
                    await BeginRecoveryAsync(now, controllable);
                    return;
                }
            }
            else
            {
                item.Member.BufferingSinceUtc = null;
            }
        }

        var firstAlignment = RuntimeState is SyncRuntimeState.Preparing or SyncRuntimeState.Waiting;
        var generation = _audioGeneration;
        await AlignMembersAsync(now, active, resumeAfter: firstAlignment);
        if (generation == _audioGeneration && IsEnabled)
        {
            ScheduleAudioAnalysis(now, active);
        }
    }

    private void SelectAudioReference(DateTimeOffset now, IReadOnlyList<ControllableMember> controllable)
    {
        var eligible = controllable
            .Where(item => !item.Member.IsTemporarilyExcluded && !item.Snapshot.Buffering &&
                           GetPreciseOffset(item.Target, now) is not null)
            .Select(item => item.Member.SlotId)
            .Order()
            .ToArray();
        if (IsAudioAlignmentEnabled && ReferenceSlotId is int pinned)
        {
            if (eligible.Contains(pinned))
            {
                _referenceWasReady = true;
            }
            else if (_referenceWasReady || now - (_referenceWaitSinceUtc ??= now) >= PreparationTimeout)
            {
                ReleaseReference("신호 또는 정밀 시각 끊김");
            }
        }

        int? next = IsAudioAlignmentEnabled && eligible.Length >= 2
            ? ReferenceSlotId is int id && eligible.Contains(id) ? id : eligible[0]
            : null;
        if (_audioReferenceSlotId != next)
        {
            if (_audioReferenceSlotId is not null)
            {
                ResetAudioAlignment();
            }

            _audioReferenceSlotId = next;
        }
    }

    private void ScheduleAudioAnalysis(DateTimeOffset now, IReadOnlyList<ControllableMember> active)
    {
        if (_audioReferenceSlotId is not int referenceId || _audioAnalysisRunning ||
            now - _lastAudioAnalysisAtUtc < AudioAnalysisInterval)
        {
            return;
        }

        // 오래된 샘플을 다시 분석해 마지막 확인 시각을 갱신하지 않는다.
        var precise = active
            .Where(item => !item.Snapshot.Buffering && now - item.Member.LastAudioAtUtc <= AudioSampleFreshness)
            .Select(item => (item.Member, Offset: GetPreciseOffset(item.Target, now)))
            .Where(item => item.Offset is not null)
            .OrderByDescending(item => item.Member.SlotId == referenceId)
            .ToArray();
        if (precise.Length < 2 || precise[0].Member.SlotId != referenceId)
        {
            return;
        }

        var generation = _audioGeneration;
        var reference = precise[0];
        var referenceFrames = reference.Member.Audio.Snapshot();
        var referenceCorrection = reference.Member.AudioTracker.OffsetMs ?? 0;
        var jobs = precise.Skip(1).Select(item => (
            item.Member,
            Frames: item.Member.Audio.Snapshot(),
            Offset: item.Offset!.Value,
            CenterLagMs: referenceCorrection - (item.Member.AudioTracker.OffsetMs ?? 0),
            RangeMs: item.Member.AudioTracker.SearchRangeMs(now))).ToArray();
        _audioAnalysisRunning = true;
        _lastAudioAnalysisAtUtc = now;
        _ = RunAudioAnalysisAsync();

        async Task RunAudioAnalysisAsync()
        {
            try
            {
                var matches = await Task.Run(() => jobs.Select(job => SyncAudioCorrelator.Match(
                    referenceFrames,
                    reference.Offset!.Value,
                    job.Frames,
                    job.Offset,
                    job.CenterLagMs,
                    job.RangeMs)).ToArray());
                if (generation != _audioGeneration)
                {
                    return;
                }

                for (var index = 0; index < jobs.Length; index++)
                {
                    // 추적기는 "기준의 보정 − 시차"를 이 방송의 보정으로 삼는다.
                    var match = matches[index];
                    jobs[index].Member.AudioTracker.Add(
                        match is null ? null : match with { LagMs = match.LagMs - referenceCorrection },
                        now);
                    jobs[index].Member.LastAudioScore = match?.Score;
                    if (jobs[index].Member.AudioTracker.LastConfirmedAtUtc == now)
                    {
                        reference.Member.LastReferenceMatchAtUtc = now;
                    }
                }
            }
            catch
            {
                // 분석 실패는 동기화를 멈출 이유가 아니다. 다음 주기에 다시 시도한다.
            }
            finally
            {
                _audioAnalysisRunning = false;
            }
        }
    }

    private double? GetPreciseOffset(IStreamSyncTarget target, DateTimeOffset now) =>
        GetFreshTimeline(target, now) is { IsMediaOffsetPrecise: true, MediaToUtcOffsetMs: { } offset }
            ? offset
            : null;

    public SyncGroupViewState CreateViewState(DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var members = _members.Values
            .OrderBy(member => member.SlotId)
            .Select(member => CreateMemberViewState(member, now))
            .ToArray();
        var notice = RuntimeState switch
        {
            SyncRuntimeState.Stopped when members.Length < 2 => "방송을 2개 이상 추가해 주세요.",
            SyncRuntimeState.Stopped => "그룹이 준비되었습니다. 시작을 누르면 동기화합니다.",
            SyncRuntimeState.Preparing => "HLS 시간축과 플레이어 상태를 확인하고 있습니다.",
            SyncRuntimeState.Waiting => "동기화 가능한 SOOP 방송 2개를 기다리고 있습니다.",
            SyncRuntimeState.Recovering => "버퍼를 확보한 뒤 그룹 전체를 다시 정렬합니다.",
            SyncRuntimeState.Degraded => "일부 방송은 라이브 엣지 기반 추정 모드입니다.",
            _ => "동기화가 실행 중입니다."
        };

        return new SyncGroupViewState(
            RuntimeState,
            IsEnabled,
            _minimumSafetyDelayMs,
            _effectiveSafetyDelayMs,
            members.Count(member => member.IsReady && !member.IsTemporarilyExcluded),
            members,
            notice);
    }

    public static SyncCommand CalculateCorrection(double errorMs)
    {
        return new SyncCommand(SyncCommandType.SetRate, CalculateRateCorrection(errorMs));
    }

    private async Task RunTimerTickAsync()
    {
        if (_tickInProgress)
        {
            return;
        }

        _tickInProgress = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            await TickAsync(now);
            WriteTrace(now);
        }
        finally
        {
            _tickInProgress = false;
        }
    }

    private async Task<bool> TryRejoinRecoveredMembersAsync(
        DateTimeOffset now,
        IReadOnlyList<ControllableMember> controllable)
    {
        var recovered = false;
        foreach (var item in controllable.Where(item => item.Member.IsTemporarilyExcluded))
        {
            if (!item.Snapshot.Buffering && item.Snapshot.ReadyState >= 3 && item.Snapshot.BufferSec >= 1)
            {
                item.Member.RejoinReadyTicks++;
                if (item.Member.RejoinReadyTicks >= 2)
                {
                    item.Member.IsTemporarilyExcluded = false;
                    item.Member.RejoinReadyTicks = 0;
                    recovered = true;
                }
            }
            else
            {
                item.Member.RejoinReadyTicks = 0;
            }
        }

        if (!recovered || controllable.Count(item => !item.Member.IsTemporarilyExcluded) < 2)
        {
            return false;
        }

        await BeginRecoveryAsync(now, controllable);
        return true;
    }

    private async Task EnterWaitingStateAsync(DateTimeOffset now)
    {
        var changed = RuntimeState != SyncRuntimeState.Waiting;
        RuntimeState = SyncRuntimeState.Waiting;
        if (changed)
        {
            var resumePausedMembers = _pausedForRecovery;
            _pausedForRecovery = false;
            await Task.WhenAll(_members.Keys.Select(async slotId =>
            {
                await _targets[slotId].ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate));
                if (resumePausedMembers)
                {
                    await _targets[slotId].ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.Resume));
                }
            }));
        }

        UpdateBadges(now);
        StateChanged?.Invoke();
    }

    private async Task BeginRecoveryAsync(
        DateTimeOffset now,
        IReadOnlyList<ControllableMember> controllable)
    {
        RuntimeState = SyncRuntimeState.Recovering;
        _pausedForRecovery = true;
        _recoveryStartedAtUtc = now;
        _stableSinceUtc = now;
        var segmentValues = controllable
            .Select(item => GetFreshTimeline(item.Target, now)?.SegmentDurationSec * 1000)
            .OfType<double>()
            .Where(value => value > 0)
            .OrderBy(value => value)
            .ToArray();
        var segmentMs = segmentValues.Length == 0 ? 1000 : segmentValues[segmentValues.Length / 2];
        _effectiveSafetyDelayMs = Math.Clamp(
            _effectiveSafetyDelayMs + (int)Math.Max(1000, segmentMs),
            _minimumSafetyDelayMs,
            MaximumEffectiveSafetyDelayMs);

        var pauseCommands = controllable.Select(item =>
        {
            var command = new SyncCommand(SyncCommandType.Pause);
            return (item.Member, Command: command, Task: item.Target.ExecuteSyncCommandAsync(command));
        }).ToArray();
        var pauseResults = await Task.WhenAll(pauseCommands.Select(item => item.Task));
        for (var index = 0; index < pauseCommands.Length; index++)
        {
            pauseCommands[index].Member.LastCommandFailed = !IsCommandVerified(
                pauseCommands[index].Command,
                pauseResults[index]);
        }
        UpdateBadges(now);
        StateChanged?.Invoke();
    }

    private async Task ContinueRecoveryAsync(
        DateTimeOffset now,
        IReadOnlyList<ControllableMember> controllable)
    {
        var active = controllable.Where(item => !item.Member.IsTemporarilyExcluded).ToArray();
        var recovered = active.Length >= 2 && active.All(item =>
            !item.Snapshot.Buffering && item.Snapshot.ReadyState >= 3 && item.Snapshot.BufferSec >= 1);

        if (recovered)
        {
            await AlignMembersAsync(now, active, resumeAfter: true);
            _recoveryStartedAtUtc = null;
            _pausedForRecovery = false;
            return;
        }

        if (now - (_recoveryStartedAtUtc ?? now) < RecoveryTimeout)
        {
            UpdateBadges(now);
            StateChanged?.Invoke();
            return;
        }

        foreach (var item in active.Where(item =>
                     item.Snapshot.Buffering || item.Snapshot.ReadyState < 3 || item.Snapshot.BufferSec < 1))
        {
            item.Member.IsTemporarilyExcluded = true;
            item.Member.RejoinReadyTicks = 0;
        }

        var healthy = controllable.Where(item => !item.Member.IsTemporarilyExcluded).ToArray();
        var resumeCommands = controllable.Select(item =>
        {
            var command = new SyncCommand(SyncCommandType.Resume);
            return (item.Member, Command: command, Task: item.Target.ExecuteSyncCommandAsync(command));
        }).ToArray();
        var resumeResults = await Task.WhenAll(resumeCommands.Select(item => item.Task));
        var resumeFailed = false;
        for (var index = 0; index < resumeCommands.Length; index++)
        {
            var verified = IsCommandVerified(resumeCommands[index].Command, resumeResults[index]);
            resumeCommands[index].Member.LastCommandFailed = !verified;
            resumeFailed |= !verified;
        }
        _recoveryStartedAtUtc = null;
        _pausedForRecovery = false;

        if (healthy.Length < 2)
        {
            await EnterWaitingStateAsync(now);
            return;
        }

        await AlignMembersAsync(now, healthy, resumeAfter: false);
        if (resumeFailed)
        {
            RuntimeState = SyncRuntimeState.Degraded;
            UpdateBadges(now);
            StateChanged?.Invoke();
        }
    }

    private async Task AlignMembersAsync(
        DateTimeOffset now,
        IReadOnlyList<ControllableMember> active,
        bool resumeAfter)
    {
        var started = _startedAtUtc;
        var baseSafety = CalculateBaseSafetyDelay(now, active);
        _effectiveSafetyDelayMs = Math.Max(_effectiveSafetyDelayMs, baseSafety);
        var timelines = active
            .Select(item => (item.Member, Timeline: GetFreshTimeline(item.Target, now)))
            .Where(item => item.Timeline is not null)
            .ToArray();
        var absoluteEdges = timelines
            .Select(item => ProjectEdgeUtcMs(item.Timeline!, now) + GetAudioCorrectionMs(item.Member, item.Timeline))
            .ToArray();
        var commonEdgeUtcMs = absoluteEdges.Length == 0 ? (double?)null : absoluteEdges.Min();
        var isPreciseGroup = commonEdgeUtcMs is not null &&
                             timelines.All(item => item.Timeline!.IsMediaOffsetPrecise);
        if (isPreciseGroup)
        {
            commonEdgeUtcMs = SmoothCommonEdge(now, commonEdgeUtcMs!.Value);
        }
        else
        {
            _groupLagMs = null;
            _recentGroupLags.Clear();
            _recentHeadrooms.Clear();
            _headroomExtraMs = 0;
        }

        double? minimumHeadroomMs = null;
        var hasEstimatedMember = false;
        var errors = new List<double>();
        var commands = new List<(MemberRuntime Member, SyncCommand Command, Task<SyncCommandResult> Task)>();
        foreach (var item in active)
        {
            var timeline = GetFreshTimeline(item.Target, now);
            var target = CalculateMediaTarget(item, timeline, commonEdgeUtcMs, now);
            if (target is null)
            {
                item.Member.LastErrorMs = null;
                continue;
            }

            var effectiveMediaTime = SyncPlayerMediaClock.GetEffectiveMediaTime(item.Snapshot);
            var errorMs = (effectiveMediaTime - target.Value) * 1000;
            item.Member.LastErrorMs = errorMs;
            item.Member.LastConfirmedAtUtc = timeline?.ObservedAtUtc ?? item.Snapshot.ObservedAtUtc;
            errors.Add(errorMs);
            hasEstimatedMember |= timeline is null;
            if (isPreciseGroup && item.Snapshot.BufferSec is { } bufferSec)
            {
                // 지금 버퍼 + 목표까지 남은 거리 = 목표 위치에 가 있을 때의 버퍼.
                var headroom = bufferSec * 1000 + errorMs;
                minimumHeadroomMs = Math.Min(minimumHeadroomMs ?? headroom, headroom);
            }

            if (item.Snapshot.Buffering)
            {
                continue;
            }

            var userSeekRequested = item.Member.ForceUserSeek;
            item.Member.ForceUserSeek = false;
            var isPrecise = timeline?.IsMediaOffsetPrecise == true;
            var isUserInitiatedSeek = userSeekRequested &&
                                      Math.Abs(errorMs) > (isPrecise ? PreciseDeadbandMs : CorrectionDeadbandMs);
            var command = isUserInitiatedSeek
                ? new SyncCommand(SyncCommandType.Seek, target.Value)
                : isPrecise
                    ? CalculatePreciseCorrection(item, errorMs, target.Value, now)
                    : CalculateCorrection(errorMs);

            if (command.Type == SyncCommandType.Seek)
            {
                var seekTargetIsValid = SyncMediaRangePolicy.IsSeekTargetValid(
                    item.Snapshot,
                    target.Value,
                    marginSeconds: 0);
                if (!seekTargetIsValid)
                {
                    item.Member.LastCommandFailed = true;
                    continue;
                }
            }

            item.Member.LastCommandFailed = false;
            commands.Add((item.Member, command, item.Target.ExecuteSyncCommandAsync(command)));
        }

        UpdateHeadroom(minimumHeadroomMs);
        if (commands.Count > 0)
        {
            var results = await Task.WhenAll(commands.Select(item => item.Task));
            var recoveryTasks = new List<Task<SyncCommandResult>>();
            for (var index = 0; index < commands.Count; index++)
            {
                var issued = commands[index];
                var result = results[index];
                var verified = IsCommandVerified(issued.Command, result);
                issued.Member.LastCommandFailed = !verified;
                if (!verified)
                {
                    recoveryTasks.Add(_targets[issued.Member.SlotId]
                        .ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate)));
                }
            }

            if (recoveryTasks.Count > 0)
            {
                await Task.WhenAll(recoveryTasks);
            }
        }
        if (!IsEnabled || started != _startedAtUtc) return;
        if (resumeAfter)
        {
            var resumeCommands = active.Select(item =>
            {
                var command = new SyncCommand(SyncCommandType.Resume);
                return (item.Member, Command: command, Task: item.Target.ExecuteSyncCommandAsync(command));
            }).ToArray();
            var resumeResults = await Task.WhenAll(resumeCommands.Select(item => item.Task));
            var resumeRecoveryTasks = new List<Task<SyncCommandResult>>();
            for (var index = 0; index < resumeCommands.Length; index++)
            {
                if (!IsCommandVerified(resumeCommands[index].Command, resumeResults[index]))
                {
                    resumeCommands[index].Member.LastCommandFailed = true;
                    resumeRecoveryTasks.Add(_targets[resumeCommands[index].Member.SlotId]
                        .ExecuteSyncCommandAsync(new SyncCommand(SyncCommandType.ResetRate)));
                }
            }

            if (resumeRecoveryTasks.Count > 0)
            {
                await Task.WhenAll(resumeRecoveryTasks);
            }
        }

        if (!IsEnabled || started != _startedAtUtc) return;
        var hasExcludedMember = _members.Values.Any(member => member.IsTemporarilyExcluded);
        RuntimeState = hasEstimatedMember || hasExcludedMember || _members.Values.Any(member => member.LastCommandFailed)
            ? SyncRuntimeState.Degraded
            : SyncRuntimeState.Running;

        UpdateStableSafety(now, baseSafety, errors);
        UpdateBadges(now);
        StateChanged?.Invoke();
        foreach (var member in _members.Values)
        {
            member.LastCommand = commands.FirstOrDefault(item => item.Member == member).Command;
        }
    }

    private void WriteTrace(DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(_tracePath) || now - _lastTraceAtUtc < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _lastTraceAtUtc = now;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var members = _members.Values.OrderBy(member => member.SlotId).Select(member =>
        {
            var target = _targets[member.SlotId];
            var timeline = GetFreshTimeline(target, now);
            var snapshot = target.LatestSyncSnapshot;
            return string.Create(culture,
                $"[{member.SlotId} {(timeline?.IsMediaOffsetPrecise == true ? "precise" : timeline?.Source.ToString() ?? "none")} " +
                $"err={member.LastErrorMs:0} cmd={member.LastCommand?.Type}:{member.LastCommand?.Value:0.###} " +
                $"ct={snapshot?.CurrentTime:0.00} buf={snapshot?.BufferSec:0.0} rate={snapshot?.PlaybackRate:0.###} " +
                $"paused={snapshot?.Paused} excl={member.IsTemporarilyExcluded} " +
                $"audio={member.AudioTracker.OffsetMs:0} score={member.LastAudioScore:0.00} " +
                $"frames={member.Audio.FrameCount} ref={member.SlotId == _audioReferenceSlotId}]");
        });
        try
        {
            System.IO.File.AppendAllText(
                _tracePath,
                string.Create(culture, $"{now:HH:mm:ss.fff} {RuntimeState} safety={_effectiveSafetyDelayMs} lag={_groupLagMs:0} extra={_headroomExtraMs:0} ") +
                string.Join(" ", members) + Environment.NewLine);
        }
        catch
        {
            // 진단 기록 실패가 동기화를 방해하면 안 된다.
        }
    }

    /// <summary>
    /// 공통 엣지는 재생목록이 올 때마다 수백 ms씩 흔들리고, 한 방송의 재생목록이 잠깐 늦으면 조각 하나
    /// (약 2초)만큼 통째로 물러난다. 그대로 따라가면 모든 방송이 함께 배속을 출렁이게 된다.
    /// 그래서 "현재 시각 − 엣지"의 최근 가운데 값을 느리게 따라간다. 잠깐 늦는 동안은 안전 딜레이가
    /// 버퍼로 받아 주고, 계속 늦으면 목표가 천천히 옮겨 간다.
    /// </summary>
    private double SmoothCommonEdge(DateTimeOffset now, double rawEdgeUtcMs)
    {
        var nowMs = (double)now.ToUnixTimeMilliseconds();
        var rawLag = nowMs - rawEdgeUtcMs;
        if (_groupLagMs is not { } lag || Math.Abs(rawLag - lag) > GroupLagResetMs)
        {
            _recentGroupLags.Clear();
            _groupLagMs = rawLag;
            return rawEdgeUtcMs;
        }

        _recentGroupLags.Enqueue(rawLag);
        while (_recentGroupLags.Count > GroupLagWindow)
        {
            _recentGroupLags.Dequeue();
        }

        var ordered = _recentGroupLags.Order().ToArray();
        _groupLagMs = lag + (ordered[ordered.Length / 2] - lag) * GroupLagSmoothing;
        return nowMs - _groupLagMs.Value - _headroomExtraMs;
    }

    private void UpdateHeadroom(double? minimumHeadroomMs)
    {
        if (minimumHeadroomMs is not { } headroom)
        {
            return;
        }

        _recentHeadrooms.Enqueue(headroom);
        while (_recentHeadrooms.Count > HeadroomWindow)
        {
            _recentHeadrooms.Dequeue();
        }

        // 버퍼는 조각이 들어올 때마다 톱니처럼 오르내리므로 최근 구간의 바닥을 본다.
        var floor = _recentHeadrooms.Min();
        if (floor < HeadroomMinimumMs)
        {
            _headroomExtraMs = Math.Min(HeadroomMaximumExtraMs, _headroomExtraMs + HeadroomRaiseStepMs);
        }
        else if (floor > HeadroomComfortMs && _recentHeadrooms.Count == HeadroomWindow)
        {
            _headroomExtraMs = Math.Max(0, _headroomExtraMs - HeadroomLowerStepMs);
        }
    }

    /// <summary>
    /// 큰 오차는 버퍼 안에서 한 번 건너뛰고, 작은 오차는 오차에 비례한 배속으로 줄인다.
    /// 건너뛰기는 같은 방향의 큰 오차가 연속으로 확인되고 직전 건너뛰기에서 충분히 지났을 때만 한다.
    /// </summary>
    private static SyncCommand CalculatePreciseCorrection(
        ControllableMember item,
        double errorMs,
        double mediaTarget,
        DateTimeOffset now)
    {
        var member = item.Member;
        member.LargeErrorTicks = Math.Abs(errorMs) >= PreciseSeekThresholdMs ? member.LargeErrorTicks + 1 : 0;
        if (member.LargeErrorTicks >= PreciseSeekConfirmTicks &&
            (member.LastAutoSeekAtUtc is not { } lastSeek || now - lastSeek >= PreciseSeekCooldown) &&
            SyncMediaRangePolicy.IsHighConfidenceSeekTargetValid(
                item.Snapshot,
                mediaTarget,
                PreciseSeekBufferMarginSeconds))
        {
            member.LargeErrorTicks = 0;
            member.LastAutoSeekAtUtc = now;
            return new SyncCommand(SyncCommandType.Seek, mediaTarget);
        }

        if (Math.Abs(errorMs) <= PreciseTrimErrorLimitMs)
        {
            member.RateTrim = Math.Clamp(
                member.RateTrim - errorMs / 1000 * PreciseTrimGainPerTick,
                -PreciseTrimLimit,
                PreciseTrimLimit);
        }

        var proportional = Math.Abs(errorMs) <= PreciseDeadbandMs
            ? 0
            : -errorMs / 1000 * PreciseRateGainPerSecond;
        var delta = Math.Clamp(
            member.RateTrim + proportional,
            -PreciseMaximumRateDelta,
            PreciseMaximumRateDelta);
        return new SyncCommand(SyncCommandType.SetRate, Math.Round(1 + delta, 3));
    }

    private static double GetAudioCorrectionMs(MemberRuntime member, TimelineObservation? timeline) =>
        timeline?.IsMediaOffsetPrecise == true ? member.AudioTracker.OffsetMs ?? 0 : 0;

    private double? CalculateMediaTarget(
        ControllableMember item,
        TimelineObservation? timeline,
        double? commonEdgeUtcMs,
        DateTimeOffset now)
    {
        var manualDelaySec = item.Member.ManualDelayMs / 1000d;
        if (timeline is not null && commonEdgeUtcMs is not null)
        {
            var mediaToUtcOffsetMs = ResolveMediaToUtcOffset(timeline, item.Snapshot) +
                                     GetAudioCorrectionMs(item.Member, timeline);
            var snapshotAgeMs = Math.Max(0, (now - item.Snapshot.ObservedAtUtc).TotalMilliseconds);
            var commonEdgeAtSnapshotUtcMs = commonEdgeUtcMs.Value - snapshotAgeMs;
            var mappedTarget = (commonEdgeAtSnapshotUtcMs - _effectiveSafetyDelayMs - mediaToUtcOffsetMs) / 1000 -
                               manualDelaySec;
            return SyncMediaRangePolicy.IsSeekTargetValid(item.Snapshot, mappedTarget, marginSeconds: 0)
                ? mappedTarget
                : null;
        }

        var estimatedTarget = item.Snapshot.SeekableEnd!.Value - _effectiveSafetyDelayMs / 1000d - manualDelaySec;
        return SyncMediaRangePolicy.IsSeekTargetValid(item.Snapshot, estimatedTarget, marginSeconds: 0)
            ? estimatedTarget
            : null;
    }

    private static double ResolveMediaToUtcOffset(
        TimelineObservation timeline,
        SyncMemberSnapshot snapshot)
    {
        if (timeline is { IsMediaOffsetPrecise: true, MediaToUtcOffsetMs: { } preciseOffset })
        {
            return preciseOffset;
        }

        var edgeUtcMs = ProjectEdgeUtcMs(timeline, snapshot.ObservedAtUtc);
        if (timeline.MediaToUtcOffsetMs is { } parsedOffset && snapshot.SeekableEnd is { } seekableEnd)
        {
            var impliedEdgeMediaTime = (edgeUtcMs - parsedOffset) / 1000;
            var toleranceSec = Math.Max(5, timeline.SegmentDurationSec * 3);
            if (Math.Abs(impliedEdgeMediaTime - seekableEnd) <= toleranceSec)
            {
                return parsedOffset;
            }
        }

        return edgeUtcMs - snapshot.SeekableEnd!.Value * 1000;
    }

    private static double ProjectEdgeUtcMs(TimelineObservation timeline, DateTimeOffset atUtc)
    {
        var elapsedMs = Math.Max(0, (atUtc - timeline.ObservedAtUtc).TotalMilliseconds);
        return timeline.EdgeUtc.ToUnixTimeMilliseconds() + elapsedMs;
    }

    private static double CalculateRateCorrection(double errorMs)
    {
        if (Math.Abs(errorMs) <= CorrectionDeadbandMs)
        {
            return 1;
        }

        return Math.Clamp(1 - errorMs / 1000 * 0.02, 0.98, 1.02);
    }

    private int CalculateBaseSafetyDelay(
        DateTimeOffset now,
        IReadOnlyList<ControllableMember> active)
    {
        var segmentDurations = active
            .Select(item => GetFreshTimeline(item.Target, now)?.SegmentDurationSec)
            .OfType<double>()
            .Where(duration => duration > 0)
            .OrderBy(duration => duration)
            .ToArray();
        var medianSegmentMs = segmentDurations.Length == 0
            ? 0
            : segmentDurations[segmentDurations.Length / 2] * 2000;
        var hasEstimatedMember = active.Any(item => GetFreshTimeline(item.Target, now) is null);

        return Math.Clamp(
            (int)Math.Max(
                Math.Max(_minimumSafetyDelayMs, medianSegmentMs),
                hasEstimatedMember ? 5000 : 0),
            _minimumSafetyDelayMs,
            MaximumEffectiveSafetyDelayMs);
    }

    private void UpdateStableSafety(DateTimeOffset now, int baseSafety, IReadOnlyList<double> errors)
    {
        if (errors.Count == 0 || errors.Any(error => Math.Abs(error) > 300))
        {
            _stableSinceUtc = now;
            return;
        }

        _stableSinceUtc ??= now;
        if (now - _stableSinceUtc < StableWindow)
        {
            return;
        }

        _effectiveSafetyDelayMs = Math.Max(baseSafety, _effectiveSafetyDelayMs - 500);
        _stableSinceUtc = now;
    }

    private SyncMemberSnapshot? GetReadySnapshot(IStreamSyncTarget target, DateTimeOffset now)
    {
        if (target.LatestSyncSnapshot is not
                { HasVideo: true, IsSoop: true, PlayerProgressHealthy: true, Seeking: false } snapshot ||
            !IsSnapshotFresh(snapshot, now))
        {
            return null;
        }

        var ranges = SyncMediaRangePolicy.GetSeekableRanges(snapshot);
        var current = SyncMediaRangePolicy.FindContainingRange(ranges,
            SyncPlayerMediaClock.GetEffectiveMediaTime(snapshot));
        return current is null ? null : snapshot with
        {
            SeekableRanges = ranges,
            SeekableStart = ranges[0].StartSeconds,
            SeekableEnd = ranges[^1].EndSeconds,
            CurrentSeekableRange = current
        };
    }

    internal bool IsReferenceCandidate(int slotId)
    {
        var now = DateTimeOffset.UtcNow;
        return _targets.TryGetValue(slotId, out var target) &&
               GetReadySnapshot(target, now) is { Buffering: false } &&
               GetPreciseOffset(target, now) is not null;
    }

    private IReadOnlyList<ControllableMember> GetControllableMembers(DateTimeOffset now)
    {
        var result = new List<ControllableMember>();
        foreach (var member in _members.Values)
        {
            var target = _targets[member.SlotId];
            if (GetReadySnapshot(target, now) is { } snapshot)
            {
                result.Add(new ControllableMember(member, target, snapshot));
            }
        }

        return result;
    }

    private static bool IsCommandVerified(SyncCommand command, SyncCommandResult result) =>
        result.CommandId.Equals(command.CommandId, StringComparison.Ordinal) &&
        result.WasApplied &&
        result.WasVerified &&
        result.Stage == SyncCommandStage.Verified &&
        command.Type switch
        {
            SyncCommandType.Seek => command.Value is { } target &&
                                    result.ObservedMediaTimeSeconds is { } mediaTime &&
                                    Math.Abs(mediaTime - target) <= 0.5,
            SyncCommandType.SetRate => command.Value is { } target &&
                                       result.ObservedPlaybackRate is { } rate &&
                                       Math.Abs(rate - target) <= 0.005,
            SyncCommandType.ResetRate => result.ObservedPlaybackRate is { } rate &&
                                         Math.Abs(rate - 1) <= 0.005,
            SyncCommandType.Pause => result.ObservedPaused == true,
            SyncCommandType.Resume => result.ObservedPaused == false,
            _ => false
        };

    private TimelineObservation? GetFreshTimeline(IStreamSyncTarget target, DateTimeOffset now)
    {
        if (target.LatestTimeline is not { } timeline)
        {
            return null;
        }

        var freshness = GetTimelineFreshness(timeline);
        var hasMonotonicClock = HasCompatibleMonotonicClock(
            timeline.ObservedMonotonicTicks,
            timeline.MonotonicFrequency);
        var monotonicAge = hasMonotonicClock
            ? GetMonotonicAge(timeline.ObservedMonotonicTicks, timeline.MonotonicFrequency)
            : null;
        var isFresh = hasMonotonicClock
            ? monotonicAge is { } age && age <= freshness
            : now >= timeline.ObservedAtUtc && now - timeline.ObservedAtUtc <= freshness;
        return isFresh ? timeline : null;
    }

    private static TimeSpan GetTimelineFreshness(TimelineObservation timeline)
    {
        var freshness = double.IsFinite(timeline.StaleAfterSeconds) && timeline.StaleAfterSeconds > 0
            ? TimeSpan.FromSeconds(timeline.StaleAfterSeconds)
            : TimelineFreshness;
        // 정밀 오프셋은 고정값이라 재생목록이 몇 초 늦어도 그대로 유효하다. 잠깐 늦었다고 추정 모드로
        // 떨어뜨리면 목표가 크게 튄다.
        return timeline.IsMediaOffsetPrecise && freshness < PreciseTimelineFreshness
            ? PreciseTimelineFreshness
            : freshness;
    }

    private bool IsSnapshotFresh(SyncMemberSnapshot snapshot, DateTimeOffset now)
    {
        var hasMonotonicClock = HasCompatibleMonotonicClock(
            snapshot.HostReceivedMonotonicTicks,
            snapshot.HostMonotonicFrequency);
        var monotonicAge = hasMonotonicClock
            ? GetMonotonicAge(snapshot.HostReceivedMonotonicTicks, snapshot.HostMonotonicFrequency)
            : null;
        return hasMonotonicClock
            ? monotonicAge is { } age && age <= SnapshotFreshness
            : now >= snapshot.ObservedAtUtc && now - snapshot.ObservedAtUtc <= SnapshotFreshness;
    }

    private bool IsMonotonicallyFresh(
        long observedTicks,
        long observedFrequency,
        TimeSpan freshness) =>
        GetMonotonicAge(observedTicks, observedFrequency) is { } age && age <= freshness;

    private TimeSpan? GetMonotonicAge(long observedTicks, long observedFrequency)
    {
        if (!HasCompatibleMonotonicClock(observedTicks, observedFrequency))
        {
            return null;
        }

        var nowTicks = _monotonicTimestampProvider();
        if (nowTicks < observedTicks)
        {
            return null;
        }

        return TimeSpan.FromSeconds((nowTicks - observedTicks) / (double)_monotonicFrequency);
    }

    private bool HasCompatibleMonotonicClock(long observedTicks, long observedFrequency) =>
        observedTicks > 0 &&
        observedFrequency > 0 &&
        observedFrequency == _monotonicFrequency;

    private SyncMemberViewState CreateMemberViewState(MemberRuntime member, DateTimeOffset now)
    {
        var target = _targets[member.SlotId];
        var snapshot = GetReadySnapshot(target, now);
        var ready = snapshot is not null;
        var timeline = ready ? GetFreshTimeline(target, now) : null;
        var source = ready ? timeline?.Source ?? SyncTimelineSource.LiveEdgeEstimate : SyncTimelineSource.None;
        var excluded = IsEnabled && member.IsTemporarilyExcluded;
        var precise = timeline is { IsMediaOffsetPrecise: true, MediaToUtcOffsetMs: not null };
        var audio = precise && IsAudioAlignmentEnabled ? member.AudioTracker.OffsetMs : null;
        var statusText = (IsEnabled, excluded, ready) switch
        {
            (false, _, _) => "정지",
            (_, true, _) => "일시 제외 · 복구 대기",
            (_, _, false) => "신호 대기",
            _ when source == SyncTimelineSource.LiveEdgeEstimate => "라이브 엣지 추정",
            _ when member.SlotId == _audioReferenceSlotId && precise => "소리 기준",
            _ when audio is { } offset => member.AudioTracker.IsTracking(now)
                ? $"소리 보정 {offset:+0;-0;0}ms"
                : $"소리 보정 유지 {offset:+0;-0;0}ms",
            _ when source == SyncTimelineSource.ProgramDateTime => "플랫폼 시각 (PDT)",
            _ => "서버 시각"
        };

        var audioConfirmed = member.SlotId == _audioReferenceSlotId && precise
            ? member.LastReferenceMatchAtUtc
            : audio is not null ? member.AudioTracker.LastConfirmedAtUtc : null;
        return new SyncMemberViewState(
            member.SlotId,
            target.SyncDisplayName,
            target.CurrentUrl,
            ready,
            excluded,
            source,
            snapshot?.BufferSec,
            ready && !excluded && RuntimeState is SyncRuntimeState.Running or SyncRuntimeState.Degraded
                ? member.LastErrorMs : null,
            member.ManualDelayMs,
            statusText)
        {
            CanBeAudioReference = precise && !excluded && snapshot?.Buffering == false,
            IsAudioConfirmation = audioConfirmed is not null,
            LastConfirmedAtUtc = audioConfirmed ?? member.LastConfirmedAtUtc
        };
    }

    private void UpdateBadges(DateTimeOffset now)
    {
        foreach (var member in _members.Values)
        {
            if (!_targets.TryGetValue(member.SlotId, out var target))
            {
                continue;
            }

            if (!IsEnabled)
            {
                target.SetSyncBadge(new SyncBadgeState(false, RuntimeState, SyncTimelineSource.None, null, ""));
                continue;
            }

            var view = CreateMemberViewState(member, now);
            var streamName = string.IsNullOrWhiteSpace(target.SyncDisplayName)
                ? "이름 없는 방송"
                : target.SyncDisplayName;
            var text = RuntimeState == SyncRuntimeState.Recovering
                ? $"SYNC · {streamName} · 버퍼 복구"
                : !view.IsReady || view.IsTemporarilyExcluded
                    ? $"SYNC · {streamName} · 신호 대기"
                    : view.TimelineSource == SyncTimelineSource.LiveEdgeEstimate
                        ? $"SYNC 추정 · {streamName}"
                        : $"SYNC · {streamName}";
            target.SetSyncBadge(new SyncBadgeState(
                true,
                RuntimeState,
                view.TimelineSource,
                view.ErrorMs,
                text));
        }
    }

    private sealed class MemberRuntime
    {
        public MemberRuntime(
            int slotId,
            int manualDelayMs,
            string calibratedStreamUrl)
        {
            SlotId = slotId;
            ManualDelayMs = manualDelayMs;
            CalibratedStreamUrl = calibratedStreamUrl;
        }

        public int SlotId { get; }

        public int ManualDelayMs { get; set; }

        public string CalibratedStreamUrl { get; set; }

        public double? LastErrorMs { get; set; }

        public DateTimeOffset? BufferingSinceUtc { get; set; }

        public bool ForceUserSeek { get; set; }

        public bool LastCommandFailed { get; set; }

        public bool IsTemporarilyExcluded { get; set; }

        public int RejoinReadyTicks { get; set; }

        public int LargeErrorTicks { get; set; }

        public double RateTrim { get; set; }

        public DateTimeOffset? LastAutoSeekAtUtc { get; set; }

        public SyncAudioFeatureBuffer Audio { get; } = new();

        public SyncAudioOffsetTracker AudioTracker { get; } = new();

        public DateTimeOffset? LastReferenceMatchAtUtc { get; set; }

        public DateTimeOffset? LastAudioAtUtc { get; set; }

        public DateTimeOffset? LastConfirmedAtUtc { get; set; }

        public double? LastAudioScore { get; set; }

        public SyncCommand? LastCommand { get; set; }

        public void ResetAudio()
        {
            LastReferenceMatchAtUtc = null;
            LastAudioAtUtc = null;
            Audio.Clear();
            AudioTracker.Reset();
            LastAudioScore = null;
        }
    }

    private sealed record ControllableMember(
        MemberRuntime Member,
        IStreamSyncTarget Target,
        SyncMemberSnapshot Snapshot);
}
