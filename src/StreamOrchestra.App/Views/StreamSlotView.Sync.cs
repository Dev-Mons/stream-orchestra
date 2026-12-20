using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class StreamSlotView : ISyncAudioSource
{
    private static readonly JsonSerializerOptions SyncJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HlsTimelineParser _hlsTimelineParser = new();
    private readonly HlsPlaylistTracker _hlsPlaylistTracker = new();
    private readonly HlsRenditionCatalog _hlsRenditionCatalog = new();
    private string _syncHlsSessionIdentity = Guid.NewGuid().ToString("N");
    private readonly Dictionary<ulong, SyncPlayerCandidate> _syncPlayerCandidates = [];
    private readonly Dictionary<string, PendingSyncCommand> _pendingSyncCommands = new(StringComparer.Ordinal);
    private string? _syncBridgeScriptId;
    private int _syncNavigationGeneration;
    private CoreWebView2Frame? _syncCommandFrame;
    private Point? _lastSyncPopupAnchor;
    private SyncGroupViewState? _syncGroup;
    private SyncMemberViewState? _syncMember;
    private Brush? _originalSlotBrush;
    private string _syncBroadcasterName = "";
    private int _syncBroadcasterNameConfidence;
    private readonly SoopMediaClockEstimator _soopMediaClock = new();
    private TimelineObservation? _latestTimeline;
    private bool _syncAudioCaptureEnabled;

    public event Action<int, SyncAudioChunk>? SyncAudioChunkReceived;

    public SyncMemberSnapshot? LatestSyncSnapshot { get; private set; }

    public TimelineObservation? LatestTimeline =>
        _latestTimeline is { Source: SyncTimelineSource.SegmentWrappedAt } timeline &&
        _soopMediaClock.MediaToUtcOffsetMs is { } offset
            ? timeline with { MediaToUtcOffsetMs = offset, IsMediaOffsetPrecise = true }
            : _latestTimeline;

    public void SetSyncAudioCapture(bool enabled)
    {
        _syncAudioCaptureEnabled = enabled;
        PostSyncAudioControl();
    }

    private CoreWebView2? GetSyncWebView()
    {
        try
        {
            return Browser.CoreWebView2;
        }
        catch (InvalidOperationException)
        {
            // 브라우저 프로세스 종료 후 컨트롤을 교체하기 전에는 속성 조회 자체가 실패한다.
            return null;
        }
    }

    private void PostSyncAudioControl()
    {
        if (GetSyncWebView() is not { } coreWebView)
        {
            return;
        }

        var json = JsonSerializer.Serialize(new
        {
            type = "stream-sync-audio-control",
            enabled = _syncAudioCaptureEnabled
        });
        try
        {
            if (_syncCommandFrame is { } frame && frame.IsDestroyed() == 0)
            {
                frame.PostWebMessageAsJson(json);
            }
            else
            {
                coreWebView.PostWebMessageAsJson(json);
            }
        }
        catch
        {
            // 페이지가 바뀌는 중이면 다음 상태 보고 때 다시 맞춘다.
        }
    }

    public string SyncDisplayName => _syncBroadcasterNameConfidence >= 2 &&
                                     _navigationService.IsMeaningfulDisplayName(_syncBroadcasterName)
        ? _syncBroadcasterName
        : _navigationService.IsMeaningfulDisplayName(CurrentStreamName)
            ? CurrentStreamName
            : _navigationService.IsMeaningfulDisplayName(_syncBroadcasterName)
                ? _syncBroadcasterName
                : "방송 정보 확인 중";

    private async Task InitializeStreamSyncAsync()
    {
        if (_syncBridgeScriptId is not null || Browser.CoreWebView2 is null)
        {
            return;
        }

        _syncBridgeScriptId = await Browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
            CreateStreamSyncBridgeScript());
        Browser.CoreWebView2.NavigationStarting += (_, _) => ResetStreamSyncObservations();
        Browser.CoreWebView2.WebMessageReceived += (_, args) =>
            ReceiveSyncMessage(frame: null, args);
        Browser.CoreWebView2.FrameCreated += (_, args) => WireSyncFrame(args.Frame);
        Browser.CoreWebView2.WebResourceResponseReceived += ReceiveHlsResponse;
    }

    private void ResetStreamSyncObservations()
    {
        _syncNavigationGeneration++;
        _syncHlsSessionIdentity = Guid.NewGuid().ToString("N");
        _hlsRenditionCatalog.Clear();
        _syncPlayerCandidates.Clear();
        _syncCommandFrame = null;
        CompletePendingSyncCommands("navigation-reset");
        LatestSyncSnapshot = null;
        _latestTimeline = null;
        _soopMediaClock.Reset();
        _syncBroadcasterName = "";
        _syncBroadcasterNameConfidence = 0;
    }

    private void WireSyncFrame(CoreWebView2Frame frame)
    {
        var frameId = frame.FrameId;
        frame.WebMessageReceived += (_, args) => ReceiveSyncMessage(frame, args);
        frame.FrameCreated += (_, args) => WireSyncFrame(args.Frame);
        frame.Destroyed += (_, _) =>
        {
            _syncPlayerCandidates.Remove(frameId);
            if (ReferenceEquals(_syncCommandFrame, frame))
            {
                _syncCommandFrame = null;
                SelectPrimarySyncCandidate();
            }
        };
    }

    private void ReceiveSyncMessage(CoreWebView2Frame? frame, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsTrustedSoopSource(args.Source))
        {
            return;
        }

        SyncStatusMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<SyncStatusMessage>(args.WebMessageAsJson, SyncJsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (message is null)
        {
            return;
        }

        if (message.Type == "stream-sync-select")
        {
            if (_syncGroup is not null)
            {
                SlotSelected?.Invoke(this);
            }

            return;
        }

        if (message.Type.Equals("stream-sync-command-result", StringComparison.OrdinalIgnoreCase))
        {
            ReceiveSyncCommandResult(message);
            return;
        }

        if (message.Type.Equals("stream-sync-audio", StringComparison.OrdinalIgnoreCase))
        {
            ReceiveSyncAudio(frame, message);
            return;
        }

        if (!message.Type.Equals("stream-sync-status", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        UpdateSyncBroadcasterName(message.StreamName, message.StreamNameConfidence);
        var now = DateTimeOffset.UtcNow;
        var hostReceivedMonotonic = Stopwatch.GetTimestamp();
        var bufferedRanges = NormalizeBridgeRanges(message.BufferedRanges);
        var seekableRanges = NormalizeBridgeRanges(message.SeekableRanges);
        var currentBufferedRange = SyncMediaRangePolicy.FindContainingRange(
            bufferedRanges,
            message.CurrentTime);
        var currentSeekableRange = SyncMediaRangePolicy.FindContainingRange(
            seekableRanges,
            message.CurrentTime);
        var snapshot = SyncPlayerMediaClock.Resolve(new SyncMemberSnapshot
        {
            HasVideo = message.HasVideo,
            IsSoop = true,
            CurrentTime = message.CurrentTime,
            PlaybackRate = message.PlaybackRate,
            Paused = message.Paused,
            ReadyState = message.ReadyState,
            Buffering = message.Buffering,
            BufferSec = currentBufferedRange is null
                ? null
                : Math.Max(0, currentBufferedRange.EndSeconds - message.CurrentTime),
            SeekableStart = seekableRanges.FirstOrDefault()?.StartSeconds,
            SeekableEnd = seekableRanges.LastOrDefault()?.EndSeconds,
            BufferedRanges = bufferedRanges,
            SeekableRanges = seekableRanges,
            CurrentBufferedRange = currentBufferedRange,
            CurrentSeekableRange = currentSeekableRange,
            Seeking = message.Seeking,
            PageSampleMonotonicMilliseconds = FiniteOrNull(message.PageSampleMonotonicMilliseconds),
            HostReceivedMonotonicTicks = hostReceivedMonotonic,
            HostMonotonicFrequency = Stopwatch.Frequency,
            UsedVideoFrameCallback = message.UsedVideoFrameCallback,
            PresentedMediaTimeSeconds = FiniteOrNull(message.PresentedMediaTimeSeconds),
            FrameAgeMilliseconds = FiniteOrNull(message.FrameAgeMilliseconds),
            ExpectedDisplayMonotonicMilliseconds = FiniteOrNull(
                message.ExpectedDisplayMonotonicMilliseconds),
            PlayerProgressHealthy = message.PlayerProgressHealthy,
            ViewportArea = Math.Max(0, message.Width) * Math.Max(0, message.Height),
            ObservedAtUtc = now
        });
        var key = frame?.FrameId ?? 0;
        _syncPlayerCandidates[key] = new SyncPlayerCandidate(frame, snapshot);
        SelectPrimarySyncCandidate();
        if (!ReferenceEquals(frame, _syncCommandFrame) || !message.HasVideo)
        {
            return;
        }

        if (bufferedRanges.Count > 0 && !message.Seeking)
        {
            _soopMediaClock.ObserveBufferedEnd(bufferedRanges[^1].EndSeconds);
        }

        // 페이지가 새로 뜨면 캡처 상태가 사라지므로, 상태 보고와 원하는 상태가 다르면 다시 알려 준다.
        if (message.AudioWanted != _syncAudioCaptureEnabled)
        {
            PostSyncAudioControl();
        }
    }

    private void ReceiveSyncAudio(CoreWebView2Frame? frame, SyncStatusMessage message)
    {
        if (!_syncAudioCaptureEnabled || !ReferenceEquals(frame, _syncCommandFrame) ||
            string.IsNullOrEmpty(message.AudioPcm))
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(message.AudioPcm);
        }
        catch (FormatException)
        {
            return;
        }

        var samples = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
        SyncAudioChunkReceived?.Invoke(SlotId, new SyncAudioChunk(
            message.AudioSequence,
            message.AudioMediaTime,
            message.AudioRate,
            samples));
    }

    private void ReceiveSyncCommandResult(SyncStatusMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.CommandId) ||
            !_pendingSyncCommands.TryGetValue(message.CommandId, out var pending))
        {
            return;
        }

        var stage = message.CommandStage?.Trim().ToLowerInvariant();
        if (stage == "applied")
        {
            pending.AppliedAtUtc ??= DateTimeOffset.UtcNow;
            pending.AppliedMonotonicTicks ??= Stopwatch.GetTimestamp();
            return;
        }

        _pendingSyncCommands.Remove(message.CommandId);
        var observedMediaTime = FiniteOrNull(message.CurrentTime);
        var observedRate = FiniteOrNull(message.PlaybackRate);
        var wasVerified = stage == "verified" &&
                          pending.AppliedAtUtc is not null &&
                          pending.AppliedMonotonicTicks is not null &&
                          VerifyCommandResult(
            pending.Command,
            observedMediaTime,
            observedRate,
            message.Paused);
        var result = new SyncCommandResult
        {
            CommandId = message.CommandId,
            Stage = wasVerified ? SyncCommandStage.Verified : SyncCommandStage.Failed,
            WasApplied = message.CommandApplied,
            WasVerified = wasVerified,
            ObservedMediaTimeSeconds = observedMediaTime,
            ObservedPlaybackRate = observedRate,
            ObservedPaused = message.Paused,
            OutcomeCode = wasVerified
                ? "verified"
                : stage == "failed"
                    ? NormalizeCommandOutcome(message.CommandOutcome)
                    : "verification-mismatch",
            IssuedAtUtc = pending.IssuedAtUtc,
            AppliedAtUtc = pending.AppliedAtUtc,
            VerifiedAtUtc = wasVerified ? DateTimeOffset.UtcNow : null,
            IssuedMonotonicTicks = pending.IssuedMonotonicTicks,
            AppliedMonotonicTicks = pending.AppliedMonotonicTicks,
            VerifiedMonotonicTicks = wasVerified ? Stopwatch.GetTimestamp() : null
        };
        pending.Completion.TrySetResult(result);
    }

    private void CompletePendingSyncCommands(string outcome)
    {
        foreach (var pending in _pendingSyncCommands.Values)
        {
            pending.Completion.TrySetResult(new SyncCommandResult
            {
                CommandId = pending.Command.CommandId,
                Stage = SyncCommandStage.Failed,
                WasApplied = pending.AppliedAtUtc is not null,
                OutcomeCode = outcome,
                IssuedAtUtc = pending.IssuedAtUtc,
                AppliedAtUtc = pending.AppliedAtUtc,
                IssuedMonotonicTicks = pending.IssuedMonotonicTicks,
                AppliedMonotonicTicks = pending.AppliedMonotonicTicks
            });
        }

        _pendingSyncCommands.Clear();
    }

    private static IReadOnlyList<MediaTimeRange> NormalizeBridgeRanges(double[][]? ranges)
    {
        if (ranges is null)
        {
            return [];
        }

        return SyncMediaRangePolicy.Normalize(ranges
            .Where(range => range is { Length: >= 2 })
            .Select(range => new MediaTimeRange(range[0], range[1])));
    }

    private static double? FiniteOrNull(double? value) =>
        value is { } number && double.IsFinite(number) ? number : null;

    private static bool VerifyCommandResult(
        SyncCommand command,
        double? observedMediaTime,
        double? observedRate,
        bool paused) => command.Type switch
    {
        SyncCommandType.Seek => command.Value is { } target &&
                                observedMediaTime is { } mediaTime &&
                                Math.Abs(mediaTime - target) <= 0.5,
        SyncCommandType.SetRate => command.Value is { } target &&
                                   observedRate is { } rate &&
                                   Math.Abs(rate - target) <= 0.005,
        SyncCommandType.ResetRate => observedRate is { } rate && Math.Abs(rate - 1) <= 0.005,
        SyncCommandType.Pause => paused,
        SyncCommandType.Resume => !paused,
        _ => false
    };

    private static string NormalizeCommandOutcome(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "rate-assigned" => "rate-assigned",
        "seek-assigned" => "seek-assigned",
        "pause-requested" => "pause-requested",
        "resume-requested" => "resume-requested",
        "reset-rate-assigned" => "reset-rate-assigned",
        "video-unavailable" => "video-unavailable",
        "invalid-value" => "invalid-value",
        "invalid-range" => "invalid-range",
        "rate-mismatch" => "rate-mismatch",
        "rate-not-progressing" => "rate-not-progressing",
        "position-mismatch" => "position-mismatch",
        "seeked-timeout" => "seeked-timeout",
        "pause-mismatch" => "pause-mismatch",
        "resume-mismatch" => "resume-mismatch",
        "resume-rejected" => "resume-rejected",
        "unsupported-command" => "unsupported-command",
        "command-exception" => "command-exception",
        _ => "command-failed"
    };

    private void UpdateSyncBroadcasterName(string? streamName, int confidence)
    {
        if (!_navigationService.IsMeaningfulDisplayName(streamName))
        {
            return;
        }

        var normalized = string.Join(
            " ",
            streamName!.Trim().Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));
        var normalizedConfidence = Math.Clamp(confidence, 0, 3);
        if (_syncBroadcasterName.Equals(normalized, StringComparison.Ordinal))
        {
            _syncBroadcasterNameConfidence = Math.Max(
                _syncBroadcasterNameConfidence,
                normalizedConfidence);
            return;
        }

        if (!string.IsNullOrEmpty(_syncBroadcasterName) &&
            normalizedConfidence <= _syncBroadcasterNameConfidence)
        {
            return;
        }

        _syncBroadcasterName = normalized;
        _syncBroadcasterNameConfidence = normalizedConfidence;
        PlaybackStateChanged?.Invoke(this);
    }

    private void SelectPrimarySyncCandidate()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        foreach (var staleKey in _syncPlayerCandidates
                     .Where(item => item.Value.Snapshot.ObservedAtUtc < cutoff)
                     .Select(item => item.Key)
                     .ToArray())
        {
            _syncPlayerCandidates.Remove(staleKey);
        }

        var primary = _syncPlayerCandidates.Values
            .Where(candidate => candidate.Snapshot.HasVideo)
            .OrderByDescending(candidate => candidate.Snapshot.ViewportArea)
            .ThenByDescending(candidate => candidate.Snapshot.ObservedAtUtc)
            .FirstOrDefault();
        if (primary is null)
        {
            return;
        }

        LatestSyncSnapshot = primary.Snapshot;
        _syncCommandFrame = primary.Frame;
    }

    private async void ReceiveHlsResponse(
        object? sender,
        CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        var generation = _syncNavigationGeneration;
        var rawRequestUri = args.Request.Uri;
        DateTimeOffset? responseDateUtc = null;
        string? contentType = null;
        try
        {
            contentType = args.Response.Headers.GetHeader("Content-Type");
            var dateHeader = args.Response.Headers.GetHeader("Date");
            if (DateTimeOffset.TryParse(
                    dateHeader,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedDate))
            {
                responseDateUtc = parsedDate.ToUniversalTime();
            }
        }
        catch
        {
            // Response metadata is optional. The playlist body is still parsed conservatively.
        }

        if (!HlsTimelineParser.IsHlsPlaylistResource(rawRequestUri, contentType))
        {
            return;
        }

        try
        {
            if (args.Response.StatusCode is < 200 or >= 300)
            {
                return;
            }

            await using var content = await args.Response.GetContentAsync();
            if (content is null)
            {
                return;
            }

            using var reader = new StreamReader(content);
            var playlist = await reader.ReadToEndAsync();
            var observedAt = DateTimeOffset.UtcNow;
            var bodyCompletedMonotonic = Stopwatch.GetTimestamp();

            var parseResult = await Task.Run(() =>
                _hlsTimelineParser.ParsePlaylist(new HlsPlaylistParseRequest(
                    playlist,
                    rawRequestUri,
                    contentType,
                    responseDateUtc,
                    observedAt)));
            if (parseResult is null || generation != _syncNavigationGeneration)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() => UpdateHlsObservation(
                parseResult,
                generation,
                bodyCompletedMonotonic));
        }
        catch
        {
            // HLS responses can expire or be consumed by the player before inspection completes.
        }
    }

    private void UpdateHlsObservation(
        HlsPlaylistParseResult parseResult,
        int generation,
        long bodyCompletedMonotonic)
    {
        if (parseResult.Document.Kind == HlsPlaylistKind.Master)
        {
            _hlsRenditionCatalog.Register(parseResult.Document);
            return;
        }

        parseResult = _hlsRenditionCatalog.Apply(parseResult);
        var document = parseResult.Document;
        var progressKey = parseResult.ProgressKey;
        var observation = parseResult.TimelineCandidate;
        if (generation != _syncNavigationGeneration || document.Kind != HlsPlaylistKind.Media)
        {
            return;
        }

        HlsPlaylistTrackingResult? tracking = null;
        if (progressKey is not null)
        {
            var laneIdentity = document.RenditionKind == HlsRenditionKind.Video
                ? "primary-video"
                : $"{document.RenditionKind}:{document.PlaylistIdentity.PersistenceHash}";
            tracking = _hlsPlaylistTracker.Observe(new HlsPlaylistTrackingContext
            {
                SlotId = SlotId,
                NavigationGeneration = generation,
                SessionIdentity = _syncHlsSessionIdentity,
                TimelineLaneIdentity = laneIdentity,
                PlaylistIdentityHash = document.PlaylistIdentity.PersistenceHash,
                RenditionKind = document.RenditionKind,
                SourceIdentity = $"{document.PlaylistIdentity.HostBucket}:pdt",
                Document = document,
                ProgressKey = progressKey,
                ObservedMonotonicTicks = bodyCompletedMonotonic,
                MonotonicFrequency = Stopwatch.Frequency
            });
        }

        if (progressKey is null || observation is null ||
            document.RenditionKind != HlsRenditionKind.Video || tracking is null)
        {
            return;
        }

        var trackedObservation = observation with
        {
            ObservedMonotonicTicks = bodyCompletedMonotonic,
            MonotonicFrequency = Stopwatch.Frequency,
            StaleAfterSeconds = Math.Max(
                0.001,
                (document.TargetDurationSeconds ?? 6) * 1.5),
            SourceEpoch = tracking.SourceEpoch,
            IsEpochStable = tracking.IsEpochStable,
            IndependentEvidenceCount = tracking.IndependentEvidenceCount
        };
        if (tracking.IsEstimatorEvidence)
        {
            _soopMediaClock.ObservePlaylist(document);
            UpdateTimelineObservation(trackedObservation);
        }
    }

    private void UpdateTimelineObservation(TimelineObservation observation)
    {
        var previous = _latestTimeline;
        if (previous is not null &&
            !previous.PlaylistIdentityHash.Equals(observation.PlaylistIdentityHash, StringComparison.Ordinal))
        {
            var selectionHold = TimeSpan.FromSeconds(Math.Max(3, previous.SegmentDurationSec * 1.5));
            if (observation.ObservedAtUtc - previous.ObservedAtUtc <= selectionHold)
            {
                return;
            }
        }

        if (previous is not null &&
            previous.PlaylistIdentityHash.Equals(observation.PlaylistIdentityHash, StringComparison.Ordinal) &&
            previous.SourceEpoch == observation.SourceEpoch)
        {
            if (observation.ObservedMonotonicTicks <= previous.ObservedMonotonicTicks ||
                observation.EdgeUtc <= previous.EdgeUtc)
            {
                return;
            }

            var elapsedSeconds = (observation.ObservedMonotonicTicks - previous.ObservedMonotonicTicks) /
                                 (double)Stopwatch.Frequency;
            var maximumExpectedJumpMilliseconds = Math.Max(
                8000,
                Math.Max(previous.SegmentDurationSec, observation.SegmentDurationSec) * 3000);
            var projectedPreviousEdge = previous.EdgeUtc.AddSeconds(elapsedSeconds);
            if (Math.Abs((observation.EdgeUtc - projectedPreviousEdge).TotalMilliseconds) >
                maximumExpectedJumpMilliseconds)
            {
                return;
            }
        }

        _latestTimeline = observation;
    }

    public async Task<SyncCommandResult> ExecuteSyncCommandAsync(SyncCommand command)
    {
        if (GetSyncWebView() is not { } coreWebView)
        {
            return SyncCommandResult.Failed(command.CommandId, "webview-unavailable");
        }

        var action = command.Type switch
        {
            SyncCommandType.SetRate => "rate",
            SyncCommandType.Seek => "seek",
            SyncCommandType.Pause => "pause",
            SyncCommandType.Resume => "resume",
            SyncCommandType.ResetRate => "reset-rate",
            _ => ""
        };
        if (string.IsNullOrEmpty(action))
        {
            return SyncCommandResult.Failed(command.CommandId, "unsupported-command");
        }

        var completion = new TaskCompletionSource<SyncCommandResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingSyncCommand(
            command,
            completion,
            DateTimeOffset.UtcNow,
            Stopwatch.GetTimestamp());
        _pendingSyncCommands[command.CommandId] = pending;

        var json = JsonSerializer.Serialize(new
        {
            type = "stream-sync-command",
            commandId = command.CommandId,
            action,
            value = command.Value
        });

        try
        {
            if (_syncCommandFrame is { } frame && frame.IsDestroyed() == 0)
            {
                frame.PostWebMessageAsJson(json);
            }
            else
            {
                coreWebView.PostWebMessageAsJson(json);
            }
        }
        catch
        {
            _pendingSyncCommands.Remove(command.CommandId);
            return SyncCommandResult.Failed(command.CommandId, "delivery-failed");
        }

        var completed = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromMilliseconds(1800)));
        if (completed == completion.Task)
        {
            return await completion.Task;
        }

        _pendingSyncCommands.Remove(command.CommandId);
        return new SyncCommandResult
        {
            CommandId = command.CommandId,
            Stage = SyncCommandStage.TimedOut,
            OutcomeCode = "timed-out",
            IssuedAtUtc = pending.IssuedAtUtc,
            AppliedAtUtc = pending.AppliedAtUtc,
            IssuedMonotonicTicks = pending.IssuedMonotonicTicks,
            AppliedMonotonicTicks = pending.AppliedMonotonicTicks
        };
    }

    public event Action<StreamSlotView, bool>? SyncMembershipRequested;
    public event Action<int, int>? SyncDelayRequested;

    public bool IsOverSyncControls => SyncStatusPopup.IsOpen && SyncStatusBorder.IsMouseOver;

    public void SetSyncBadge(SyncBadgeState state)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetSyncBadge(state));
            return;
        }

        if (state.IsVisible && _syncMember is not null)
        {
            UpdateSyncStatus(state.RuntimeState, _syncMember);
        }
    }

    public bool CanShowSyncControls => IsVisible && IsSoopUrl(CurrentUrl);

    public void UpdateSyncControls(SyncGroupViewState? group)
    {
        _syncGroup = group;
        var show = group is not null && CanShowSyncControls;
        _syncMember = show ? _syncGroup?.Members.FirstOrDefault(member => member.SlotId == SlotId) : null;
        UpdateSyncSelection();
        if (_syncMember is null && _originalSlotBrush is not null)
        {
            SlotBorder.BorderBrush = _originalSlotBrush;
            _originalSlotBrush = null;
        }

        if (!show || _syncGroup is null)
        {
            SyncStatusPopup.IsOpen = false;
            _lastSyncPopupAnchor = null;
            return;
        }

        SyncStreamName.Text = SyncDisplayName;
        SyncAddButton.Visibility = _syncMember is null ? Visibility.Visible : Visibility.Collapsed;
        SyncAddButton.IsEnabled = _syncGroup.Members.Count < SlotProfileGroupMapping.MaxSlotCount;
        SyncStatusPanel.Visibility = SyncDelayControls.Visibility =
            _syncMember is null ? Visibility.Collapsed : Visibility.Visible;
        SyncStatusBorder.ToolTip = null;
        if (_syncMember is { } member)
        {
            UpdateSyncStatus(_syncGroup.RuntimeState, member);
            SyncStatusBorder.ToolTip = $"{SyncDisplayName} · {FormatTimelineSource(member.TimelineSource)} · " +
                                       $"버퍼 {FormatNullableSeconds(member.BufferSec)} · 오차 {FormatError(member.ErrorMs)}";
            if (!SyncDelayInput.IsKeyboardFocusWithin)
            {
                SyncDelayInput.Text = FormatDelay(member.ManualDelayMs);
            }
        }

        UpdateSyncControlWidth();
        if (!SyncStatusPopup.IsOpen)
        {
            SyncStatusPopup.IsOpen = true;
            RefreshSyncBadgePlacement(forceRefresh: true);
            QueueSyncBadgeZOrderCorrection();
            QueueRefreshOpenOverlayPlacement();
        }
    }

    private void UpdateSyncControlWidth()
    {
        if (_syncGroup is null)
        {
            return;
        }

        SyncStatusBorder.MaxWidth = Math.Max(0, SlotBorder.ActualWidth - 16);
        SyncStatusBorder.Width = Math.Min(326, SyncStatusBorder.MaxWidth);
    }

    private void UpdateSyncStatus(SyncRuntimeState state, SyncMemberViewState member)
    {
        var (text, brush) = state switch
        {
            SyncRuntimeState.Stopped => ("정지", Brushes.DeepSkyBlue),
            SyncRuntimeState.Recovering => ("복구", Brushes.Salmon),
            _ when !member.IsReady || member.IsTemporarilyExcluded => ("대기", Brushes.Gold),
            _ when member.TimelineSource == SyncTimelineSource.LiveEdgeEstimate => ("추정", Brushes.Gold),
            SyncRuntimeState.Running or SyncRuntimeState.Degraded => ("정상", Brushes.MediumSpringGreen),
            _ => ("대기", Brushes.Gold)
        };
        _originalSlotBrush ??= SlotBorder.BorderBrush;
        SlotBorder.BorderBrush = SyncMemberDot.Fill = SyncStatusTextBlock.Foreground = brush;
        SyncStatusTextBlock.Text = text;
    }

    private void SyncAddButton_Click(object sender, RoutedEventArgs e) => SyncMembershipRequested?.Invoke(this, true);

    private void SyncRemove_Click(object sender, RoutedEventArgs e) => SyncMembershipRequested?.Invoke(this, false);

    private void SyncReset_Click(object sender, RoutedEventArgs e) => ApplySyncDelay(0);

    private void SyncStep_Click(object sender, RoutedEventArgs e)
    {
        if (_syncMember is not null && sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out var step))
        {
            ApplySyncDelay(_syncMember.ManualDelayMs + step);
        }
    }

    private void SyncControls_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        SlotSelected?.Invoke(this);

    private void UpdateSyncSelection()
    {
        // Grow the highlight outwards into the margin, keeping the WebView bounds unchanged.
        var selected = _isSelected && _syncMember is not null;
        SlotBorder.BorderThickness = new Thickness(selected ? 3 : 1);
        SlotBorder.Margin = new Thickness(selected ? 2 : 4);
    }

    public void AdjustSyncDelay(Key key, ModifierKeys modifiers)
    {
        if (_syncMember is { } member)
        {
            ApplySyncDelayWithIndicator(member.ManualDelayMs + GetArrowStep(key, modifiers));
        }
    }

    private static int GetArrowStep(Key key, ModifierKeys modifiers)
    {
        var step = modifiers.HasFlag(ModifierKeys.Shift) ? 1000 :
            modifiers.HasFlag(ModifierKeys.Control) ? 500 : 100;
        return key == Key.Left ? -step : step;
    }

    private void SyncControls_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_syncMember is null || e.Delta == 0)
        {
            return;
        }

        e.Handled = true;
        var input = SyncDelayInput.IsKeyboardFocusWithin ? SyncDelayInput.Text : null;
        ApplySyncDelayWithIndicator(GetWheelDelay(_syncMember.ManualDelayMs, input, e.Delta,
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)));
    }

    private void ApplySyncDelayWithIndicator(int milliseconds)
    {
        var delay = ApplySyncDelay(milliseconds);
        ShowIndicator($"{delay / 1000d:+0.0;-0.0;0.0}초");
    }

    private static int GetWheelDelay(int currentDelay, string? input, int delta, bool shift)
    {
        var baseline = ParseSyncDelay(input) ?? currentDelay;
        return baseline + Math.Sign(delta) * (shift ? 500 : 100);
    }

    private void SyncDelayInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Keyboard.ClearFocus();
        }
    }

    private void SyncDelayInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_syncMember is null)
        {
            return;
        }

        ApplySyncDelay(ParseSyncDelay(SyncDelayInput.Text) ?? _syncMember.ManualDelayMs);
    }

    private static int? ParseSyncDelay(string? input)
    {
        if ((double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out var seconds) ||
             double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)) &&
            double.IsFinite(seconds))
        {
            return (int)Math.Round(Math.Clamp(seconds, -60, 60) * 10) * 100;
        }

        return null;
    }

    private static string FormatDelay(int milliseconds) => (milliseconds / 1000d).ToString("0.0", CultureInfo.InvariantCulture);

    private int ApplySyncDelay(int milliseconds)
    {
        const int limit = SyncPresetNormalizationService.MaximumManualDelayMs;
        var delay = Math.Clamp(milliseconds, -limit, limit);
        SyncDelayInput.Text = FormatDelay(delay);
        if (_syncMember is not null && delay != _syncMember.ManualDelayMs)
        {
            SyncDelayRequested?.Invoke(SlotId, delay);
        }

        return delay;
    }

    private void QueueSyncBadgeZOrderCorrection()
    {
        Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (SyncStatusPopup.IsOpen)
                {
                    SetPopupNotTopmost(SyncStatusPopup);
                }
            }),
            DispatcherPriority.ApplicationIdle);
    }

    private void RefreshSyncBadgePlacement(bool forceRefresh)
    {
        if (!IsLoaded || !SyncStatusPopup.IsOpen)
        {
            return;
        }

        if (GetSlotScreenPoint(8, 8) is not { } anchor ||
            (!forceRefresh && !HasPointChanged(_lastSyncPopupAnchor, anchor)))
        {
            return;
        }

        _lastSyncPopupAnchor = anchor;
        NudgePopupPlacement(SyncStatusPopup);
        SetPopupScreenPosition(SyncStatusPopup, anchor);
        SetPopupNotTopmost(SyncStatusPopup);
    }

    private static string FormatTimelineSource(SyncTimelineSource source)
    {
        return source switch
        {
            SyncTimelineSource.ProgramDateTime => "플랫폼 HLS 시각",
            SyncTimelineSource.SegmentWrappedAt => "SOOP 서버 시각",
            SyncTimelineSource.LiveEdgeEstimate => "라이브 엣지 추정",
            _ => "시간축 대기"
        };
    }

    private static string FormatNullableSeconds(double? seconds) => seconds is null ? "--" : $"{seconds:0.00}초";

    private static string FormatError(double? errorMs) =>
        errorMs is null ? "--" : $"{errorMs.Value / 1000:+0.00;-0.00;0.00}초";

    private static bool IsTrustedSoopSource(string? source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("sooplive.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".sooplive.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("sooplive.co.kr", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".sooplive.co.kr", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateStreamSyncBridgeScript()
    {
        return """
(() => {
  if (window.__streamOrchestraSyncBridgeInstalled) return;

  const host = location.hostname.toLowerCase();
  const isSoop = host === "sooplive.com" || host.endsWith(".sooplive.com") ||
    host === "sooplive.co.kr" || host.endsWith(".sooplive.co.kr");
  if (!isSoop || !window.chrome?.webview) return;

  window.__streamOrchestraSyncBridgeInstalled = true;
  window.addEventListener("pointerdown", event => {
    if (event.isTrusted && event.button === 0) {
      window.chrome.webview.postMessage({ type: "stream-sync-select" });
    }
  }, true);
  const videoStates = new WeakMap();
  const audioSampleRate = 8000;
  const audioChunkSamples = 2000;
  let audioWanted = false;
  let audioCapture = null;

  function stopAudioCapture() {
    const capture = audioCapture;
    audioCapture = null;
    if (!capture) return;
    try {
      capture.processor.onaudioprocess = null;
      capture.processor.disconnect();
      capture.source.disconnect();
      capture.context.close();
    } catch {}
  }

  // 플레이어 소리를 8kHz 모노로 줄여 호스트로 보낸다. 재생에는 손대지 않고, 음소거·볼륨과도 무관하다.
  // 각 덩어리에는 첫 표본이 재생된 미디어 시간을 붙여서, 배속이 바뀌어도 어느 장면의 소리인지 알 수 있게 한다.
  function startAudioCapture(video) {
    stopAudioCapture();
    if (!video || typeof video.captureStream !== "function") return;
    try {
      const stream = video.captureStream();
      if (!stream.getAudioTracks().length) return;
      const context = new AudioContext({ latencyHint: "interactive" });
      const source = context.createMediaStreamSource(stream);
      const processor = context.createScriptProcessor(4096, 2, 1);
      const silent = context.createGain();
      silent.gain.value = 0;
      source.connect(processor);
      processor.connect(silent);
      silent.connect(context.destination);
      const capture = {
        video, context, source, processor,
        ratio: context.sampleRate / audioSampleRate,
        phase: 0, sum: 0, count: 0, sequence: 0,
        samples: new Int16Array(audioChunkSamples), filled: 0, mediaTime: 0, rate: 1
      };
      processor.onaudioprocess = event => {
        if (audioCapture !== capture) return;
        if (video.paused || video.seeking || video.readyState < 3) {
          capture.filled = 0;
          capture.phase = 0;
          capture.sum = 0;
          capture.count = 0;
          return;
        }
        const input = event.inputBuffer;
        const left = input.getChannelData(0);
        const right = input.numberOfChannels > 1 ? input.getChannelData(1) : left;
        const rate = video.playbackRate || 1;
        // playbackTime은 표본 단위로 정확하고, 같은 순간에 읽은 두 시계로 미디어 시간에 옮긴다.
        const firstMediaTime = video.currentTime +
          (event.playbackTime - context.currentTime - left.length / context.sampleRate) * rate;
        for (let index = 0; index < left.length; index += 1) {
          capture.sum += (left[index] + right[index]) * 0.5;
          capture.count += 1;
          capture.phase += 1;
          if (capture.phase < capture.ratio) continue;
          capture.phase -= capture.ratio;
          if (capture.filled === 0) {
            capture.mediaTime = firstMediaTime + index / context.sampleRate * rate;
            capture.rate = rate;
          }
          const value = Math.max(-1, Math.min(1, capture.sum / capture.count));
          capture.samples[capture.filled] = Math.round(value * 32767);
          capture.filled += 1;
          capture.sum = 0;
          capture.count = 0;
          if (capture.filled < audioChunkSamples) continue;
          const bytes = new Uint8Array(capture.samples.buffer);
          let binary = "";
          for (let offset = 0; offset < bytes.length; offset += 1) binary += String.fromCharCode(bytes[offset]);
          window.chrome.webview.postMessage({
            type: "stream-sync-audio",
            audioSequence: capture.sequence,
            audioMediaTime: capture.mediaTime,
            audioRate: capture.rate,
            audioPcm: btoa(binary)
          });
          capture.sequence += 1;
          capture.filled = 0;
        }
      };
      audioCapture = capture;
      if (context.state === "suspended") context.resume().catch(() => {});
    } catch {
      stopAudioCapture();
    }
  }

  function reconcileAudioCapture(video) {
    if (!audioWanted || !video) {
      stopAudioCapture();
      return;
    }
    if (!audioCapture || audioCapture.video !== video || audioCapture.context.state === "closed") {
      startAudioCapture(video);
    } else if (audioCapture.context.state === "suspended") {
      audioCapture.context.resume().catch(() => {});
    }
  }

  function stateFor(video) {
    let state = videoStates.get(video);
    if (!state) {
      state = {
        latestFrameMetadata: null,
        previousSampleMediaTime: null,
        previousPresentedFrames: null
      };
      videoStates.set(video, state);
    }
    return state;
  }

  function mediaRanges(ranges) {
    const result = [];
    for (let index = 0; index < Math.min(ranges.length, 32); index += 1) {
      result.push([ranges.start(index), ranges.end(index)]);
    }
    return result;
  }

  function containingRange(ranges, mediaTime) {
    return ranges.find(range => mediaTime >= range[0] && mediaTime <= range[1]) || null;
  }

  function primaryVideo() {
    return Array.from(document.querySelectorAll("video"))
      .sort((left, right) => {
        const leftScore = (left.paused ? 0 : 1e12) + left.clientWidth * left.clientHeight;
        const rightScore = (right.paused ? 0 : 1e12) + right.clientWidth * right.clientHeight;
        return rightScore - leftScore;
      })[0] || null;
  }

  function attach(video) {
    if (!video || video.__streamOrchestraSyncWired) return;
    video.__streamOrchestraSyncWired = true;
    const state = stateFor(video);
    for (const eventName of ["waiting", "stalled", "error", "seeking", "seeked", "ratechange"]) {
      video.addEventListener(eventName, () => {
        postStatus(eventName, video);
      }, true);
    }

    if (typeof video.requestVideoFrameCallback === "function") {
      const onFrame = (now, metadata) => {
        state.latestFrameMetadata = {
          callbackNow: now,
          mediaTime: metadata.mediaTime,
          expectedDisplayTime: metadata.expectedDisplayTime,
          presentedFrames: metadata.presentedFrames
        };
        if (video.isConnected) video.requestVideoFrameCallback(onFrame);
      };
      video.requestVideoFrameCallback(onFrame);
    }
  }

  function cleanStreamName(value) {
    const normalized = String(value || "").replace(/\s+/g, " ").trim();
    const withoutServiceName = normalized
      .replace(/\s*(?:[-|·]\s*)?(?:SOOP|AfreecaTV)\s*$/i, "")
      .trim();
    if (!withoutServiceName ||
        /^(?:SOOP|embed|about:blank)$/i.test(withoutServiceName) ||
        /^\d{6,}$/.test(withoutServiceName) ||
        /^https?:\/\//i.test(withoutServiceName) ||
        withoutServiceName.length > 80) {
      return "";
    }

    return withoutServiceName;
  }

  function broadcasterIdentity() {
    const selectors = [
      ".broadcast_information .nickname",
      ".broadcast_info .nickname",
      ".broadcast_information .bj_name",
      ".broadcast_info .bj_name",
      "#player_info .nickname",
      "#bj_nick",
      ".bj_name",
      "[class*='broadcast'] [class*='nickname']",
      "[class*='station'] [class*='nickname']"
    ];
    for (const selector of selectors) {
      const name = cleanStreamName(document.querySelector(selector)?.textContent);
      if (name) return { name, confidence: 3 };
    }

    for (const selector of ["meta[name='author']", "meta[property='og:profile:username']"]) {
      const name = cleanStreamName(document.querySelector(selector)?.content);
      if (name) return { name, confidence: 3 };
    }

    for (const script of document.querySelectorAll("script[type='application/ld+json']")) {
      try {
        const values = JSON.parse(script.textContent || "null");
        const items = Array.isArray(values) ? values : [values];
        for (const item of items) {
          const name = cleanStreamName(item?.author?.name || item?.creator?.name);
          if (name) return { name, confidence: 3 };
        }
      } catch {}
    }

    const openGraphTitle = cleanStreamName(
      document.querySelector("meta[property='og:title']")?.content);
    if (openGraphTitle) return { name: openGraphTitle, confidence: 2 };

    const title = cleanStreamName(document.title);
    return { name: title, confidence: title ? 1 : 0 };
  }

  function postStatus(eventKind = "sample", sourceVideo = null) {
    const selectedVideo = primaryVideo();
    if (sourceVideo && sourceVideo !== selectedVideo) return;
    const video = sourceVideo || selectedVideo;
    const identity = broadcasterIdentity();
    attach(video);
    if (eventKind === "sample") reconcileAudioCapture(video);
    if (!video) {
      window.chrome.webview.postMessage({
        type: "stream-sync-status",
        hasVideo: false,
        pageSampleMonotonicMilliseconds: performance.now(),
        streamName: identity.name,
        streamNameConfidence: identity.confidence
      });
      return;
    }

    const buffered = mediaRanges(video.buffered);
    const seekable = mediaRanges(video.seekable);
    const state = stateFor(video);
    const pageSampleNow = performance.now();
    const frameAgeMilliseconds = state.latestFrameMetadata
      ? pageSampleNow - state.latestFrameMetadata.callbackNow
      : null;
    const frameMetadata = state.latestFrameMetadata &&
      frameAgeMilliseconds >= 0 && frameAgeMilliseconds <= 2000
      ? state.latestFrameMetadata
      : null;
    const currentBuffered = containingRange(buffered, video.currentTime);
    const presentedFrames = Number.isFinite(frameMetadata?.presentedFrames)
      ? frameMetadata.presentedFrames
      : null;
    const progressedByTime = state.previousSampleMediaTime === null ||
      video.currentTime > state.previousSampleMediaTime + 0.001;
    const progressedByFrame = presentedFrames !== null &&
      (state.previousPresentedFrames === null || presentedFrames > state.previousPresentedFrames);
    const playerProgressHealthy = video.paused || video.seeking || progressedByTime || progressedByFrame;
    state.previousSampleMediaTime = video.currentTime;
    state.previousPresentedFrames = presentedFrames;
    window.chrome.webview.postMessage({
      type: "stream-sync-status",
      hasVideo: true,
      streamName: identity.name,
      streamNameConfidence: identity.confidence,
      currentTime: video.currentTime,
      playbackRate: video.playbackRate,
      paused: video.paused,
      seeking: video.seeking,
      readyState: video.readyState,
      buffering: video.readyState < 3 && !video.paused,
      bufferedRanges: buffered,
      seekableRanges: seekable,
      pageSampleMonotonicMilliseconds: pageSampleNow,
      usedVideoFrameCallback: typeof video.requestVideoFrameCallback === "function",
      presentedMediaTimeSeconds: frameMetadata?.mediaTime ?? null,
      frameAgeMilliseconds: frameMetadata ? frameAgeMilliseconds : null,
      expectedDisplayMonotonicMilliseconds: frameMetadata?.expectedDisplayTime ?? null,
      playerProgressHealthy,
      audioWanted,
      width: video.clientWidth || video.videoWidth || 0,
      height: video.clientHeight || video.videoHeight || 0
    });
  }

  function postCommandResult(video, message, stage, outcome, applied) {
    window.chrome.webview.postMessage({
      type: "stream-sync-command-result",
      commandId: String(message.commandId || ""),
      commandStage: stage,
      commandOutcome: outcome,
      commandApplied: applied,
      currentTime: video && Number.isFinite(video.currentTime) ? video.currentTime : 0,
      playbackRate: video && Number.isFinite(video.playbackRate) ? video.playbackRate : 1,
      paused: video ? video.paused : true
    });
  }

  window.chrome.webview.addEventListener("message", event => {
    const message = event.data;
    if (message && message.type === "stream-sync-audio-control") {
      audioWanted = Boolean(message.enabled);
      reconcileAudioCapture(primaryVideo());
      return;
    }
    if (!message || message.type !== "stream-sync-command") return;
    const video = primaryVideo();
    if (!video) {
      postCommandResult(null, message, "failed", "video-unavailable", false);
      return;
    }

    try {
      if (message.action === "rate") {
        const rate = Number(message.value);
        if (!Number.isFinite(rate)) {
          postCommandResult(video, message, "failed", "invalid-value", false);
          return;
        }
        if (Math.abs(video.playbackRate - rate) >= 0.002) video.playbackRate = rate;
        postCommandResult(video, message, "applied", "rate-assigned", true);
        const rateStartMediaTime = video.currentTime;
        setTimeout(() => {
          const state = stateFor(video);
          const frameAdvanced = Number.isFinite(state.latestFrameMetadata?.mediaTime) &&
            state.latestFrameMetadata.mediaTime > rateStartMediaTime + 0.001;
          const mediaAdvanced = video.paused || video.currentTime > rateStartMediaTime + 0.001 || frameAdvanced;
          const verified = Math.abs(video.playbackRate - rate) <= 0.005 && mediaAdvanced;
          postCommandResult(video, message, verified ? "verified" : "failed",
            verified ? "rate-confirmed" : "rate-not-progressing", true);
        }, 250);
      } else if (message.action === "seek") {
        const target = Number(message.value);
        const seekable = mediaRanges(video.seekable);
        if (!Number.isFinite(target) ||
            !seekable.some(range => target >= range[0] && target <= range[1])) {
          postCommandResult(video, message, "failed", "invalid-range", false);
          return;
        }
        let settled = false;
        const finishSeek = () => {
          if (settled) return;
          settled = true;
          const verified = Math.abs(video.currentTime - target) <= 0.5;
          postCommandResult(
            video,
            message,
            verified ? "verified" : "failed",
            verified ? "position-confirmed" : "position-mismatch",
            true);
        };
        video.addEventListener("seeked", finishSeek, { once: true, capture: true });
        video.currentTime = target;
        postCommandResult(video, message, "applied", "seek-assigned", true);
        setTimeout(() => {
          if (settled) return;
          settled = true;
          postCommandResult(video, message, "failed", "seeked-timeout", true);
        }, 1500);
      } else if (message.action === "pause") {
        video.pause();
        postCommandResult(video, message, "applied", "pause-requested", true);
        setTimeout(() => postCommandResult(
          video, message, video.paused ? "verified" : "failed",
          video.paused ? "pause-confirmed" : "pause-mismatch", true), 0);
      } else if (message.action === "resume") {
        postCommandResult(video, message, "applied", "resume-requested", true);
        video.play().then(
          () => postCommandResult(video, message, !video.paused ? "verified" : "failed",
            !video.paused ? "resume-confirmed" : "resume-mismatch", true),
          () => postCommandResult(video, message, "failed", "resume-rejected", true));
      } else if (message.action === "reset-rate") {
        video.playbackRate = 1;
        postCommandResult(video, message, "applied", "reset-rate-assigned", true);
        setTimeout(() => postCommandResult(
          video, message, Math.abs(video.playbackRate - 1) <= 0.005 ? "verified" : "failed",
          Math.abs(video.playbackRate - 1) <= 0.005 ? "rate-confirmed" : "rate-mismatch", true), 100);
      } else {
        postCommandResult(video, message, "failed", "unsupported-command", false);
      }
    } catch {
      postCommandResult(video, message, "failed", "command-exception", false);
    }
  });

  setInterval(() => postStatus("sample"), 500);
  postStatus();
})();
""";
    }

    private sealed record SyncPlayerCandidate(
        CoreWebView2Frame? Frame,
        SyncMemberSnapshot Snapshot);

    private sealed class PendingSyncCommand
    {
        public PendingSyncCommand(
            SyncCommand command,
            TaskCompletionSource<SyncCommandResult> completion,
            DateTimeOffset issuedAtUtc,
            long issuedMonotonicTicks)
        {
            Command = command;
            Completion = completion;
            IssuedAtUtc = issuedAtUtc;
            IssuedMonotonicTicks = issuedMonotonicTicks;
        }

        public SyncCommand Command { get; }

        public TaskCompletionSource<SyncCommandResult> Completion { get; }

        public DateTimeOffset IssuedAtUtc { get; }

        public long IssuedMonotonicTicks { get; }

        public DateTimeOffset? AppliedAtUtc { get; set; }

        public long? AppliedMonotonicTicks { get; set; }
    }

    private sealed class SyncStatusMessage
    {
        public string Type { get; init; } = "";

        public bool HasVideo { get; init; }

        public string? StreamName { get; init; }

        public int StreamNameConfidence { get; init; }

        public double CurrentTime { get; init; }

        public double PlaybackRate { get; init; } = 1;

        public bool Paused { get; init; }

        public bool Seeking { get; init; }

        public int ReadyState { get; init; }

        public bool Buffering { get; init; }

        public double? BufferSec { get; init; }

        public double? SeekableStart { get; init; }

        public double? SeekableEnd { get; init; }

        public double[][]? BufferedRanges { get; init; }

        public double[][]? SeekableRanges { get; init; }

        public double? PageSampleMonotonicMilliseconds { get; init; }

        public bool UsedVideoFrameCallback { get; init; }

        public double? PresentedMediaTimeSeconds { get; init; }

        public double? FrameAgeMilliseconds { get; init; }

        public double? ExpectedDisplayMonotonicMilliseconds { get; init; }

        public bool PlayerProgressHealthy { get; init; } = true;

        public bool AudioWanted { get; init; }

        public long AudioSequence { get; init; }

        public double AudioMediaTime { get; init; }

        public double AudioRate { get; init; } = 1;

        public string? AudioPcm { get; init; }

        public string? CommandId { get; init; }

        public string? CommandStage { get; init; }

        public string? CommandOutcome { get; init; }

        public bool CommandApplied { get; init; }

        public double Width { get; init; }

        public double Height { get; init; }
    }
}
