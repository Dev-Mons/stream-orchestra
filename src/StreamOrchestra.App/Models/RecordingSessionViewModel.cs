using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Models;

public enum RecordingSessionState
{
    Idle,
    Connecting,
    Recording,
    Stopping,
    Completed,
    Stopped,
    Failed
}

public sealed record RecordingActivity(string TimeText, string Message);

public sealed partial class RecordingSessionViewModel : INotifyPropertyChanged, IDisposable
{
    private SoopRecordingService? _recordingService;
    private CancellationTokenSource? _cancellationTokenSource;
    private RecordingRequest _request;
    private DateTimeOffset _startedAt;
    private RecordingSessionState _state = RecordingSessionState.Idle;
    private DateTimeOffset? _finishedAt;
    private string _elapsedText = "00:00:00";
    private string _fileSizeText = "아직 녹화하지 않음";
    private string _latestTechnicalMessage = "";
    private string _displayName;
    private string _detailTitle;
    private string? _thumbnailSource;
    private bool _disposed;
    private RecordingOutputStatus? _outputStatus;
    internal RecordingHistoryService? History { get; set; }
    private Guid _jobId;
    internal Func<string?>? ProbeResolver { get; init; }
    internal FileSample? LiveFile => !IsActive ? null :
        _recordingService?.OutputPath is { } path
            ? new(path, _recordingService.OutputBytes)
            : new(OutputFolder, -1);

    public string? OutputPath => _recordingService?.OutputPath;

    internal HighlightSample? SampleHighlight()
    {
        // Refresh at the keystroke as a segment may have changed since the last UI tick.
        if (!CanStop || _jobId == Guid.Empty ||
            _recordingService is not { IsRecording: true, OutputPath: { } path } service) return null;
        var bytes = service.OutputBytes;
        return bytes > 0 && path == service.OutputPath
            ? new(_jobId, CatalogId, DisplayName, path, bytes) : null;
    }

    public RecordingSessionViewModel(
        string catalogId,
        RecordingRequest request,
        string? thumbnailSource = null,
        string? displayName = null,
        string? detailTitle = null,
        bool requiresCredentials = false,
        DateTimeOffset? addedAt = null)
    {
        CatalogId = catalogId;
        _request = request with { Password = null };
        _thumbnailSource = thumbnailSource;
        _startedAt = request.StartedAt;
        var fallbackNames = CreateFriendlyNames(request.StreamUrl);
        _displayName = string.IsNullOrWhiteSpace(displayName) ? fallbackNames.DisplayName : displayName.Trim();
        _detailTitle = string.IsNullOrWhiteSpace(detailTitle) ? fallbackNames.DetailTitle : detailTitle.Trim();
        RequiresCredentials = requiresCredentials;
        AddedAt = addedAt ?? DateTimeOffset.Now;
        AddActivity("녹화할 준비가 되었어요");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CatalogId { get; }

    public DateTimeOffset AddedAt { get; }

    public bool RequiresCredentials { get; private set; }

    internal RecordingSchedule? Schedule { get; private set; }
    public bool HasSchedule => Schedule != null;
    public bool SchedulePaused { get; private set; }
    public string ScheduleDescription => Schedule?.Description ?? "";
    public string ScheduleStatus { get; private set; } = "";
    public string QueueLabel => !IsActive && ScheduleStatus.Length > 0 ? ScheduleStatus : StateLabel;

    internal void SetSchedule(RecordingSchedule? schedule, string status, bool paused = false,
        bool authentication = false)
    {
        var changed = Schedule != schedule || authentication && !RequiresCredentials;
        var pauseChanged = SchedulePaused != paused;
        if (!changed && ScheduleStatus == status && !pauseChanged) return;
        Schedule = schedule;
        ScheduleStatus = status;
        SchedulePaused = paused;
        RequiresCredentials |= authentication;
        OnPropertyChanged(nameof(ScheduleStatus));
        OnPropertyChanged(nameof(QueueLabel));
        if (pauseChanged) OnPropertyChanged(nameof(SchedulePaused));
        if (changed || pauseChanged) OnPropertyChanged(nameof(PrimaryActionLabel));
        if (!changed) return;
        OnPropertyChanged(nameof(ScheduleDescription));
        OnPropertyChanged(nameof(HasSchedule));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(Schedule));
    }

    internal void ConfigureSchedule(string qualityId, string folder, bool requiresCredentials)
    {
        RequiresCredentials |= requiresCredentials;
        _request = _request with { QualityId = qualityId };
        UpdateOutputFolder(folder);
        OnPropertyChanged(nameof(QualityLabel));
    }

    public RecordingRequest Request => _request;

    public string StreamUrl => _request.StreamUrl;

    public string OutputFolder => _request.OutputFolder;

    public string? ThumbnailSource
    {
        get => _thumbnailSource;
        private set => SetField(ref _thumbnailSource, value);
    }

    public string DisplayName
    {
        get => _displayName;
        private set => SetField(ref _displayName, value);
    }

    public string DetailTitle
    {
        get => _detailTitle;
        private set => SetField(ref _detailTitle, value);
    }

    public RecordingSessionState State
    {
        get => _state;
        private set
        {
            if (!SetField(ref _state, value))
            {
                return;
            }

            OnPropertyChanged(nameof(StateLabel));
            OnPropertyChanged(nameof(QueueLabel));
            OnPropertyChanged(nameof(CanStop));
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(CanUsePrimaryAction));
            OnPropertyChanged(nameof(PrimaryActionLabel));
        }
    }

    public string StateLabel => State switch
    {
        RecordingSessionState.Idle => "대기 중",
        RecordingSessionState.Connecting => "연결 중",
        RecordingSessionState.Recording => "녹화 중",
        RecordingSessionState.Stopping => "정리 중",
        RecordingSessionState.Completed => "완료",
        RecordingSessionState.Stopped => "중지됨",
        RecordingSessionState.Failed => _outputStatus switch
        {
            RecordingOutputStatus.AuthenticationRequired => "인증 필요",
            RecordingOutputStatus.Protected => "DRM 보호 · 녹화 불가",
            RecordingOutputStatus.Missing => "파일 없음",
            RecordingOutputStatus.Empty => "0바이트",
            RecordingOutputStatus.Partial => "부분 저장",
            RecordingOutputStatus.Unverified => "검증 전",
            _ => "확인 필요"
        },
        _ => "대기 중"
    };

    public string QualityLabel => _request.QualityId switch
    {
        "1080" => "1080p 이하",
        "720" => "720p 이하",
        "540" => "540p 이하",
        "360" => "360p 이하",
        _ => "최고 화질"
    };

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetField(ref _elapsedText, value);
    }

    public string FileSizeText
    {
        get => _fileSizeText;
        private set => SetField(ref _fileSizeText, value);
    }

    public string LatestTechnicalMessage
    {
        get => _latestTechnicalMessage;
        private set => SetField(ref _latestTechnicalMessage, value);
    }

    public bool CanStop => State is RecordingSessionState.Connecting or RecordingSessionState.Recording;

    public bool CanStart => !IsActive && !HasSchedule;

    public bool IsActive => State is RecordingSessionState.Connecting or RecordingSessionState.Recording or RecordingSessionState.Stopping;

    public bool CanUsePrimaryAction => State != RecordingSessionState.Stopping;

    public string PrimaryActionLabel => State switch
    {
        RecordingSessionState.Stopping => "정리 중",
        _ when CanStop => "녹화 중지",
        _ when SchedulePaused => RequiresCredentials ? "인증 후 재개" : "예약 재개",
        _ when HasSchedule => "예약 취소",
        _ when _outputStatus == RecordingOutputStatus.Protected => "다시 시도",
        _ when RequiresCredentials => "인증 후 녹화",
        _ => "녹화 시작",
    };

    public ObservableCollection<RecordingActivity> Activities { get; } = [];

    public async Task<RecordingResult> StartAsync(
        string executablePath,
        string ffmpegExecutablePath,
        string outputFolder,
        string? username = null,
        string? password = null,
        string? scheduledStream = null,
        Func<RecordingRequest, CancellationToken, Task<Uri>>? explorer = null)
    {
        ThrowIfDisposed();
        if (IsActive)
        {
            throw new InvalidOperationException("이미 녹화가 진행 중입니다.");
        }

        if (scheduledStream == null) SetSchedule(null, "");

        _recordingService?.Dispose();
        _cancellationTokenSource?.Dispose();
        _outputStatus = null;
        if (ProbeResolver is null)
            _recordingService = new SoopRecordingService();
        else
            _recordingService = new SoopRecordingService { FindProbe = ProbeResolver };
        _cancellationTokenSource = new CancellationTokenSource();
        _startedAt = DateTimeOffset.Now;
        _finishedAt = null;
        _request = _request with
        {
            OutputFolder = outputFolder,
            StartedAt = _startedAt,
            Username = string.IsNullOrWhiteSpace(username) ? null : username.Trim(),
            Password = null
        };
        if (scheduledStream == null && _request.Username == null && RequiresCredentials != (explorer != null))
        {
            RequiresCredentials = explorer != null;
            OnPropertyChanged(nameof(RequiresCredentials));
        }
        OnPropertyChanged(nameof(Request));
        OnPropertyChanged(nameof(OutputFolder));
        ElapsedText = "00:00:00";
        FileSizeText = "준비 중";
        LatestTechnicalMessage = "";
        State = RecordingSessionState.Connecting;
        AddActivity("방송에 연결하고 있어요");

        RecordingResult result;
        try
        {
            var current = _recordingService;
            _jobId = History?.Begin(this) ?? Guid.NewGuid();
            current.FinalizingOutput += () =>
            {
                State = RecordingSessionState.Stopping;
                History?.Update(_jobId, current.OutputPath, current.OutputBytes, true);
            };
            var progress = new Progress<string>(line =>
            {
                if (current == _recordingService && IsActive)
                    LatestTechnicalMessage = Redact(line);
            });
            var jobRequest = _request with { StreamUrl = scheduledStream ?? StreamUrl, Password = password,
                Scheduled = scheduledStream != null };
            var token = _cancellationTokenSource.Token;
            var media = explorer == null ? null : await explorer(jobRequest, token);
            token.ThrowIfCancellationRequested();
            result = await _recordingService.RecordJobAsync(
                _jobId,
                executablePath,
                ffmpegExecutablePath,
                jobRequest,
                progress,
                token,
                media);
        }
        catch (ProtectedBroadcastException)
        {
            result = RecordingResult.ProtectedBroadcast(-1);
        }
        catch (Exception ex) when (explorer != null)
        {
            var failure = RecordingFailurePolicy.Classify(ex);
            var stopped = _cancellationTokenSource.IsCancellationRequested;
            var message = stopped ? "연결 중에 녹화를 중지했습니다."
                : ex is InvalidDataException ? "SOOP 라이브 방송 주소와 방송 중 여부를 확인해 주세요."
                : "탐색 프로필로 방송에 연결하지 못했습니다. 잠시 후 다시 시도하세요.";
            result = failure == RecordingFailure.Authentication && !stopped
                ? SoopRecordingService.ExplorerLoginRequired(-1)
                : new RecordingResult(stopped ? RecordingCompletion.Stopped : RecordingCompletion.Failed, -1, message)
                {
                    Failure = failure,
                    OutputStatus = RecordingOutputStatus.ExecutionFailed
                };
        }
        catch (Exception ex)
        {
            LatestTechnicalMessage = Redact(ex.ToString());
            result = new RecordingResult(RecordingCompletion.Failed, -1, Redact(ex.Message))
            {
                Failure = RecordingFailurePolicy.Classify(ex),
                OutputStatus = RecordingOutputStatus.ExecutionFailed
            };
        }

        _finishedAt = DateTimeOffset.Now;
        if (_jobId != Guid.Empty) History?.Finish(_jobId, result, _finishedAt.Value);
        _jobId = Guid.Empty;
        _outputStatus = result.OutputStatus;
        if (_outputStatus == RecordingOutputStatus.AuthenticationRequired && !RequiresCredentials)
        {
            RequiresCredentials = true;
            OnPropertyChanged(nameof(RequiresCredentials));
        }
        State = result.Completion switch
        {
            RecordingCompletion.Completed => RecordingSessionState.Completed,
            RecordingCompletion.Stopped => RecordingSessionState.Stopped,
            _ => RecordingSessionState.Failed
        };
        AddActivity(result.Message);
        OnPropertyChanged(nameof(OutputPath));
        FileSizeText = result.OutputStatus switch
        {
            RecordingOutputStatus.AuthenticationRequired => "녹화 시작 전",
            RecordingOutputStatus.Protected => "저장 안 됨",
            RecordingOutputStatus.Missing => "파일 없음",
            RecordingOutputStatus.ExecutionFailed => "파일 확인 불가",
            RecordingOutputStatus.Unverified when result.Bytes == 0 => "파일 확인 불가",
            _ => FormatSize(result.Bytes)
        };
        Tick(_finishedAt.Value);
        return result;

        string Redact(string value) => string.IsNullOrEmpty(password) ? value : value.Replace(password, "***");
    }

    public void RequestStop()
    {
        if (!CanStop)
        {
            return;
        }

        State = RecordingSessionState.Stopping;
        AddActivity("녹화를 안전하게 마무리하고 있어요");
        if (_recordingService is { } service)
            History?.Update(_jobId, service.OutputPath, service.OutputBytes, true);
        _cancellationTokenSource?.Cancel();
        _recordingService?.Stop();
    }

    public void Tick(DateTimeOffset now)
    {
        if (State == RecordingSessionState.Idle)
        {
            return;
        }

        if (IsActive && _recordingService is { } service)
        {
            var path = service.OutputPath;
            var bytes = service.OutputBytes;
            if (path == service.OutputPath)
                History?.Update(_jobId, path, bytes, State == RecordingSessionState.Stopping);
            OnPropertyChanged(nameof(OutputPath));
            if (bytes >= 0) FileSizeText = FormatSize(bytes);
            if (bytes > 0 && State == RecordingSessionState.Connecting)
            {
                State = RecordingSessionState.Recording;
                AddActivity($"{QualityLabel}로 저장을 시작했어요");
            }
        }

        var end = _finishedAt ?? now;
        var elapsed = end - _startedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        ElapsedText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    public void UpdateMetadata(SoopResolvedStreamMetadata metadata)
    {
        DisplayName = metadata.DisplayName;
        DetailTitle = metadata.Title;
        if (!string.IsNullOrWhiteSpace(metadata.ThumbnailPath))
        {
            ThumbnailSource = metadata.ThumbnailPath;
        }
    }

    public void UpdateOutputFolder(string outputFolder)
    {
        _request = _request with { OutputFolder = outputFolder };
        OnPropertyChanged(nameof(Request));
        OnPropertyChanged(nameof(OutputFolder));
    }

    public RecordingCatalogItem ToCatalogItem() => new(
        CatalogId,
        StreamUrl,
        DisplayName,
        DetailTitle,
        _request.QualityId,
        ThumbnailSource,
        RequiresCredentials,
        _request.Username,
        AddedAt) { Schedule = Schedule };

    public static RecordingSessionViewModel FromCatalogItem(
        RecordingCatalogItem item,
        string outputFolder)
    {
        var session = new RecordingSessionViewModel(
            item.Id,
            new RecordingRequest(
                item.StreamUrl,
                item.Schedule?.OutputFolder ?? outputFolder,
                item.QualityId,
                DateTimeOffset.Now,
                item.Username),
            File.Exists(item.ThumbnailPath) ? item.ThumbnailPath : null,
            item.DisplayName,
            item.DetailTitle,
            item.RequiresCredentials,
            item.AddedAt);
        if (item.Schedule is { } schedule)
            session.SetSchedule(schedule, item.RequiresCredentials
                ? "일시 정지 · 인증 후 재개 필요" : "일시 정지 · 재개 대기", paused: true);
        return session;
    }

    public static (string DisplayName, string DetailTitle) CreateFriendlyNames(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out var uri))
        {
            return ("SOOP 방송", "새 라이브 방송");
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Uri.UnescapeDataString)
            .Where(segment => !string.IsNullOrWhiteSpace(segment))
            .ToArray();
        var channel = segments.FirstOrDefault() ?? "SOOP";
        var broadcast = segments.Skip(1).FirstOrDefault();

        return (
            channel,
            broadcast is null ? $"{channel} 라이브 방송" : $"{channel} 방송 · {broadcast}");
    }

    public static bool TryExtractTransferredSize(string line, out string size)
    {
        var matches = TransferSizePattern().Matches(line);
        if (matches.Count == 0)
        {
            size = "";
            return false;
        }

        var raw = matches[0].Groups["size"].Value;
        size = raw
            .Replace("KiB", " KB", StringComparison.OrdinalIgnoreCase)
            .Replace("MiB", " MB", StringComparison.OrdinalIgnoreCase)
            .Replace("GiB", " GB", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GB",
        >= 1048576 => $"{bytes / 1048576d:0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };

    private void AddActivity(string message)
    {
        Activities.Insert(0, new RecordingActivity(
            DateTimeOffset.Now.ToString("tt h:mm", CultureInfo.GetCultureInfo("ko-KR")),
            message));
        while (Activities.Count > 4)
        {
            Activities.RemoveAt(Activities.Count - 1);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellationTokenSource?.Cancel();
        _recordingService?.Dispose();
        _cancellationTokenSource?.Dispose();
    }

    [GeneratedRegex(@"(?<size>\d+(?:\.\d+)?\s*(?:KiB|MiB|GiB))", RegexOptions.IgnoreCase)]
    private static partial Regex TransferSizePattern();
}
