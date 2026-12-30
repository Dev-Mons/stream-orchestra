using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class RecordingWindow : Window
{
    private const int MaxConcurrentRecordings = 5;
    private readonly RecordingToolService _toolService;
    internal Func<RecordingRequest, CancellationToken, Task<Uri>>? ExplorerStream { get; init; }
    private readonly RecordingCatalogStorageService _catalogStorage;
    private readonly Func<int, bool>? _confirmExit;
    private readonly RecordingHistoryService _history;
    private readonly ICollectionView _highlightView;
    private ShortcutKey _highlightKey = new ShortcutSettings().HighlightKey;
    internal Action<string> CopyHighlightText { get; init; } = Clipboard.SetText;
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly RecordingMonitor _monitor = new();
    private bool _lowSpace;
    internal event Action<RecordingSummary, bool>? SummaryChanged;
    private readonly Func<string, RecordingRequest, CancellationToken, Task<SoopResolvedStreamMetadata>> _resolveMetadata;
    internal Task ThumbnailRefresh { get; private set; } = Task.CompletedTask;
    private readonly ObservableCollection<RecordingSessionViewModel> _recordings = [];
    private readonly Dictionary<RecordingSessionViewModel, Task<RecordingResult>> _recordingTasks = [];
    private readonly RecordingScheduler _scheduler;
    private readonly DispatcherTimer _uiTimer;
    private readonly string? _suggestedUrl;
    private readonly ICollectionView _recordingsView;
    private string _outputFolder;
    private bool _isInstalling;
    private bool _isLoadingMetadata;
    private bool _allowClose;
    private readonly RecordingExitGuard _exit = new();
    internal bool ExitPending => _exit.Busy || _allowClose;
    internal bool HasActiveRecordings => _recordingTasks.Count != 0;
    private int _diskRefreshTick;

    public RecordingWindow(string? suggestedUrl = null) : this(suggestedUrl, new(), GetDefaultOutputFolder(), null, new()) { }

    internal RecordingWindow(string? suggestedUrl, RecordingCatalogStorageService storage,
        string outputFolder, Func<int, bool>? confirmExit, RecordingToolService tools,
        Func<string, RecordingRequest, CancellationToken, Task<SoopResolvedStreamMetadata>>? resolveMetadata = null,
        TimeProvider? clock = null, Func<string, CancellationToken, Task<string?>>? lookup = null)
    {
        _toolService = tools;
        _resolveMetadata = resolveMetadata ?? new SoopStreamMetadataService().ResolveAsync;
        _catalogStorage = storage;
        _confirmExit = confirmExit;
        _scheduler = new(clock ?? TimeProvider.System, MaxConcurrentRecordings, _recordingTasks.Keys,
            () => ExitPending, lookup ?? SoopChannel.LookupAsync,
            folder => ReadSpace(Path.GetPathRoot(folder) ?? "")?.Free <= (1L << 30),
            StartScheduled, session => session.RequestStop());
        InitializeComponent();
        _history = new(storage.DataFolder, clock);
        if (_history.Highlights.LoadError is { } error) HighlightFeedback.Text = error;
        SetHighlightKey(_highlightKey);
        PreviewKeyDown += RecordingWindow_PreviewKeyDown;
        _highlightView = CollectionViewSource.GetDefaultView(_history.Highlights.Items);
        _highlightView.Filter = item => ((RecordingHighlight)item).Matches(HighlightSearch.Text);
        HighlightList.ItemsSource = _highlightView;
        _highlightView.CollectionChanged += (_, _) => RefreshHighlightSelection();
        RefreshHighlightSelection();
        _history.SaveFailed += message =>
        {
            HistoryWarning.Text = "이력 저장 실패 · " + message;
            HistoryWarning.Visibility = Visibility.Visible;
        };
        _history.SaveSucceeded += () => HistoryWarning.Visibility = Visibility.Collapsed;
        HistoryList.ItemsSource = _history.Items;
        ((System.Collections.Specialized.INotifyCollectionChanged)_history.Items).CollectionChanged +=
            (_, _) => RefreshHistoryCount();
        _history.DetectInterruptions();
        RefreshHistoryCount();
        _suggestedUrl = suggestedUrl;
        _outputFolder = outputFolder;
        RecordingListBox.ItemsSource = _recordings;
        _recordingsView = CollectionViewSource.GetDefaultView(_recordings);
        _recordingsView.Filter = FilterRecording;
        _recordings.CollectionChanged += (_, _) => RefreshChrome();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => RefreshLiveState();
        Loaded += RecordingWindow_Loaded;
        Closing += RecordingWindow_Closing;
        Closed += RecordingWindow_Closed;
    }

    private async void RecordingWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadCatalog();
        _uiTimer.Start();
        RefreshChrome();
        RefreshDiskSpace();
        ThumbnailRefresh = RefreshMissingThumbnailsAsync();

        if (!string.IsNullOrWhiteSpace(_suggestedUrl))
        {
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            await ShowAddRecordingDialogAsync(_suggestedUrl);
        }
    }

    private async void AddRecordingButton_Click(object sender, RoutedEventArgs e)
    {
        await ShowAddRecordingDialogAsync();
    }

    private void MinimizeWindowButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeWindowButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e) => Close();

    private async Task ShowAddRecordingDialogAsync(string? suggestedUrl = null)
    {
        if (ExitPending) return;
        var dialog = new AddRecordingDialog(suggestedUrl, _outputFolder, ExplorerStream != null) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (dialog.Schedule is not null)
        {
            if (await EnsureRecordingToolsAsync() && !ExitPending && !AddSchedule(dialog))
                DarkMessageDialog.Show(this, "중복 방송입니다. 기존 예약을 취소하거나 녹화를 중지한 뒤 다시 시도하세요.", "예약 확인");
            return;
        }

        var existing = _recordings.FirstOrDefault(recording =>
            recording.StreamUrl.Equals(dialog.StreamUrl, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            RecordingListBox.SelectedItem = existing;
            DarkMessageDialog.Show(
                this,
                "이 방송은 이미 목록에 있습니다.",
                "방송 목록 확인",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!await EnsureRecordingToolsAsync())
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_outputFolder);
        }
        catch (Exception ex)
        {
            DarkMessageDialog.Show(this, $"저장 폴더를 만들 수 없습니다.\n\n{ex.Message}", "폴더 오류");
            return;
        }

        var request = new RecordingRequest(
            dialog.StreamUrl,
            _outputFolder,
            dialog.QualityId,
            DateTimeOffset.Now,
            dialog.Username);
        // yt-dlp logs in on each invocation. Only the recording process should receive credentials.
        var metadata = dialog.RequiresCredentials ? null : await TryResolveMetadataAsync(request);
        if (ExitPending || _recordings.Any(r => r.StreamUrl.Equals(request.StreamUrl, StringComparison.OrdinalIgnoreCase)))
            return;
        var recording = new RecordingSessionViewModel(
            Guid.NewGuid().ToString("N"),
            request,
            metadata?.ThumbnailPath,
            metadata?.DisplayName,
            metadata?.Title,
            requiresCredentials: dialog.RequiresCredentials);
        recording.PropertyChanged += Recording_PropertyChanged;
        _recordings.Add(recording);
        RecordingListBox.SelectedItem = recording;
        SaveCatalog();
        RefreshChrome();
        await StartRecordingSessionAsync(recording, dialog.Username, dialog.Password, dialog.UseExplorer, refreshMetadata: false);
    }

    internal bool AddSchedule(AddRecordingDialog dialog)
    {
        if (ExitPending || dialog.Schedule is not { } schedule) return false;
        var session = _recordings.FirstOrDefault(r =>
            r.StreamUrl.Equals(dialog.StreamUrl, StringComparison.OrdinalIgnoreCase));
        if (session == null)
        {
            session = new RecordingSessionViewModel(Guid.NewGuid().ToString("N"),
                new(dialog.StreamUrl, schedule.OutputFolder, dialog.QualityId, DateTimeOffset.Now));
            session.PropertyChanged += Recording_PropertyChanged;
            _recordings.Add(session);
        }
        RecordingSearchTextBox.Clear();
        RecordingListBox.SelectedItem = session;
        RecordingListBox.ScrollIntoView(session);
        if (session.HasSchedule || session.IsActive || _recordingTasks.ContainsKey(session)) return false;
        session.ConfigureSchedule(dialog.QualityId, schedule.OutputFolder, dialog.RequiresCredentials);
        _scheduler.Arm(session, schedule);
        return true;
    }

    private void StartScheduled(RecordingSessionViewModel recording, string broadcast, string? username, string? password,
        bool useExplorer)
    {
        if (_toolService.FindExecutable() is not { } executable ||
            _toolService.FindFfmpegExecutable() is not { } ffmpeg)
        {
            _scheduler.Pause(recording, "녹화 도구 설치 필요 · 일시 정지");
            return;
        }
        recording.History = _history;
        Track(recording, recording.StartAsync(executable, ffmpeg, recording.OutputFolder, username, password, broadcast,
            useExplorer ? ExplorerStream : null));
    }

    private void CancelSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!ExitPending && sender is Button { DataContext: RecordingSessionViewModel session })
            _scheduler.Cancel(session);
    }

    private async void RecordingPrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (ExitPending) return;
        if ((sender as FrameworkElement)?.DataContext is not RecordingSessionViewModel recording)
        {
            return;
        }

        if (recording.HasSchedule && !recording.SchedulePaused)
        {
            _scheduler.Cancel(recording);
            return;
        }
        if (recording.CanStop)
        {
            recording.RequestStop();
            RefreshChrome();
            return;
        }

        string? username = null;
        string? password = null;
        var useExplorer = false;
        if (recording.RequiresCredentials)
        {
            var credentialsDialog = new RecordingCredentialsDialog(recording.Request.Username,
                allowPublicRecording: !recording.HasSchedule,
                allowExplorer: ExplorerStream != null && ExplorerLiveStream.Supports(recording.StreamUrl)) { Owner = this };
            if (credentialsDialog.ShowDialog() != true)
            {
                return;
            }

            username = credentialsDialog.Username;
            useExplorer = credentialsDialog.UseExplorer;
            password = username == null ? null : credentialsDialog.Password;
        }

        if (recording.Schedule is { } schedule)
        {
            if (await EnsureRecordingToolsAsync() && _recordings.Contains(recording) && recording.SchedulePaused)
                _scheduler.Arm(recording, schedule, username, password, useExplorer);
            return;
        }
        await StartRecordingSessionAsync(recording, username, password, useExplorer);
    }

    private async Task StartRecordingSessionAsync(
        RecordingSessionViewModel recording,
        string? username = null,
        string? password = null,
        bool useExplorer = false,
        bool refreshMetadata = true)
    {
        if (ExitPending || recording.IsActive || recording.HasSchedule)
        {
            return;
        }

        if (_recordingTasks.Count >= MaxConcurrentRecordings)
        {
            DarkMessageDialog.Show(
                this,
                $"동시에 녹화할 수 있는 방송은 최대 {MaxConcurrentRecordings}개입니다.\n진행 중인 녹화가 끝난 뒤 다시 시작해 주세요.",
                "동시 녹화 수 확인",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!await EnsureRecordingToolsAsync())
        {
            return;
        }

        var executablePath = _toolService.FindExecutable();
        var ffmpegExecutablePath = _toolService.FindFfmpegExecutable();
        if (executablePath is null || ffmpegExecutablePath is null)
        {
            DarkMessageDialog.Show(this, "녹화 도구를 찾을 수 없습니다.", "녹화 도구 확인");
            return;
        }

        if (refreshMetadata && !useExplorer && username == null && string.IsNullOrWhiteSpace(recording.ThumbnailSource))
        {
            var metadataRequest = recording.Request with { Username = null, Password = null };
            await RefreshMetadataAsync(recording, metadataRequest);
        }

        if (ExitPending || recording.IsActive || recording.HasSchedule || !_recordings.Contains(recording)) return;
        var duplicate = _scheduler.Duplicate(recording);
        if (duplicate || _recordingTasks.Count >= MaxConcurrentRecordings)
        {
            recording.SetSchedule(null, duplicate
                ? "중복 방송 · 이미 녹화 중이라 건너뜀" : "동시 5개 한도 · 녹화 시작 불가");
            return;
        }
        recording.History = _history;
        var task = recording.StartAsync(
            executablePath,
            ffmpegExecutablePath,
            _outputFolder,
            username,
            password,
            explorer: useExplorer ? ExplorerStream : null);
        Track(recording, task);
    }

    internal void Track(RecordingSessionViewModel recording, Task<RecordingResult> task)
    {
        if (!_recordings.Contains(recording))
        {
            recording.PropertyChanged += Recording_PropertyChanged;
            _recordings.Add(recording);
        }
        _recordingTasks[recording] = task;
        RefreshChrome();
        _ = ObserveRecordingCompletionAsync(recording, task);
    }

    private async Task ObserveRecordingCompletionAsync(
        RecordingSessionViewModel recording,
        Task<RecordingResult> task)
    {
        try
        {
            _scheduler.Completed(recording, await task);
        }
        finally
        {
            _recordingTasks.Remove(recording);
            SaveCatalog();
            RefreshChrome();
            RefreshDiskSpace();
        }
    }

    private async Task<SoopResolvedStreamMetadata?> TryResolveMetadataAsync(RecordingRequest request)
    {
        if (_windowLifetime.IsCancellationRequested) return null;
        var executablePath = _toolService.FindExecutable();
        if (executablePath is null)
        {
            return null;
        }

        _isLoadingMetadata = true;
        SystemStatusTextBlock.Text = "실제 방송 정보와 썸네일을 불러오는 중";
        try
        {
            return await _resolveMetadata(executablePath, request, _windowLifetime.Token);
        }
        catch
        {
            return null;
        }
        finally
        {
            _isLoadingMetadata = false;
            if (!_windowLifetime.IsCancellationRequested) RefreshChrome();
        }
    }

    private async Task RefreshMetadataAsync(RecordingSessionViewModel recording, RecordingRequest request)
    {
        var metadata = await TryResolveMetadataAsync(request);
        if (metadata is null || _windowLifetime.IsCancellationRequested || !_recordings.Contains(recording))
        {
            return;
        }

        recording.UpdateMetadata(metadata);
        SaveCatalog();
    }

    private async Task RefreshMissingThumbnailsAsync()
    {
        var executablePath = _toolService.FindExecutable();
        if (executablePath is null)
        {
            return;
        }

        // The dispatcher can add or remove entries while a lookup is pending.
        foreach (var recording in _recordings.ToArray())
        {
            if (_windowLifetime.IsCancellationRequested) return;
            if (recording.HasSchedule || recording.RequiresCredentials || !string.IsNullOrWhiteSpace(recording.ThumbnailSource) ||
                !_recordings.Contains(recording))
            {
                continue;
            }

            await RefreshMetadataAsync(recording, recording.Request);
        }
    }

    private async Task<bool> EnsureRecordingToolsAsync()
    {
        if (_toolService.AreRequiredToolsAvailable())
        {
            return true;
        }

        var answer = DarkMessageDialog.Show(
            this,
            "라이브 녹화에 필요한 yt-dlp와 FFmpeg를 처음 한 번 설치해야 합니다.\n지금 공식 릴리스에서 안전하게 설치할까요?",
            "녹화 도구 설치",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes && await InstallRecordingToolsAsync();
    }

    private async Task<bool> InstallRecordingToolsAsync()
    {
        if (_isInstalling)
        {
            return false;
        }

        _isInstalling = true;
        AddRecordingButton.IsEnabled = false;
        SystemStatusTextBlock.Text = "녹화 도구를 내려받는 중 · 0%";
        try
        {
            var progress = new Progress<double>(value =>
                SystemStatusTextBlock.Text = $"녹화 도구를 내려받는 중 · {value:P0}");
            await _toolService.InstallLatestAsync(progress);
            SystemStatusTextBlock.Text = "녹화 도구 준비됨";
            return true;
        }
        catch (Exception ex)
        {
            SystemStatusTextBlock.Text = "녹화 도구 설치 실패";
            DarkMessageDialog.Show(
                this,
                $"녹화 도구를 설치하지 못했습니다.\n\n{ex.Message}",
                "설치 실패",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _isInstalling = false;
            AddRecordingButton.IsEnabled = true;
            RefreshChrome();
        }
    }

    private void OpenSelectedFolderButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFolder(sender is Button { DataContext: RecordingSessionViewModel session }
            ? session.OutputFolder : _outputFolder);
    }

    private void RemoveRecordingButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecordingSessionViewModel recording)
        {
            RemoveRecording(recording);
        }
    }

    private void RemoveRecording(RecordingSessionViewModel recording)
    {
        if (recording.IsActive)
        {
            DarkMessageDialog.Show(this, "진행 중인 녹화를 먼저 중지해 주세요.", "방송 제거");
            return;
        }

        var answer = DarkMessageDialog.Show(
            this,
            $"'{recording.DisplayName}' 방송을 목록에서 제거할까요?\n저장된 영상 파일은 삭제되지 않습니다.",
            "방송 제거",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        if (ExitPending || recording.IsActive) return;
        _scheduler.Cancel(recording);
        recording.PropertyChanged -= Recording_PropertyChanged;
        _recordings.Remove(recording);
        recording.Dispose();
        RecordingListBox.SelectedItem = _recordings.FirstOrDefault();
        SaveCatalog();
        RefreshChrome();
    }

    private void ChangeOutputFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recordings.Any(recording => recording.IsActive))
        {
            DarkMessageDialog.Show(
                this,
                "녹화 중에는 저장 위치를 변경할 수 없습니다.\n진행 중인 녹화를 먼저 중지해 주세요.",
                "저장 위치 변경",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "수동 녹화 저장 폴더 선택 (예약 폴더는 유지)",
            InitialDirectory = Directory.Exists(_outputFolder)
                ? _outputFolder
                : GetDefaultOutputFolder()
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _outputFolder = dialog.FolderName;
        foreach (var recording in _recordings)
        {
            if (!recording.HasSchedule && !recording.IsActive) recording.UpdateOutputFolder(_outputFolder);
        }

        SaveCatalog();
        RefreshDiskSpace();
    }

    private async void RecordingToolSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _toolService.AreRequiredToolsAvailable() ? "업데이트" : "설치";
        var answer = DarkMessageDialog.Show(
            this,
            $"녹화 도구를 최신 버전으로 {action}할까요?",
            "녹화 도구 설정",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
        {
            await InstallRecordingToolsAsync();
        }
    }

    private void RecordingSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHintTextBlock.Visibility = string.IsNullOrEmpty(RecordingSearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _recordingsView.Refresh();
    }

    private bool FilterRecording(object item)
    {
        if (item is not RecordingSessionViewModel recording)
        {
            return false;
        }

        var query = RecordingSearchTextBox.Text.Trim();
        return query.Length == 0 ||
               recording.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
               recording.DetailTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
               recording.StreamUrl.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RecordingListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectedDetailHost.Content = RecordingListBox.SelectedItem;
        RefreshSelectedState();
    }

    private void Recording_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecordingSessionViewModel.SchedulePaused)) RefreshChrome();
        if (e.PropertyName is nameof(RecordingSessionViewModel.State) or
            nameof(RecordingSessionViewModel.Schedule) or
            nameof(RecordingSessionViewModel.DisplayName) or
            nameof(RecordingSessionViewModel.DetailTitle) or
            nameof(RecordingSessionViewModel.ThumbnailSource))
        {
            _recordingsView.Refresh();
            SaveCatalog();
            RefreshChrome();
        }
    }

    internal Task CheckSchedulesAsync() => _scheduler.TickAsync();

    private void RefreshLiveState()
    {
        var now = DateTimeOffset.Now;
        foreach (var recording in _recordings)
        {
            recording.Tick(now);
        }
        _ = CheckSchedulesAsync();

        if (++_diskRefreshTick >= 10)
        {
            _diskRefreshTick = 0;
            RefreshDiskSpace();
        }
    }

    private void RefreshChrome()
    {
        RecordingCountTextBlock.Text = _recordings.Count.ToString();
        EmptyQueuePanel.Visibility = _recordings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSelectedState();

        var summary = RecordingSummary.Count(_recordings.Select(r =>
            NeedsAttention(r) ? RecordingSessionState.Failed : r.State));
        SummaryChanged?.Invoke(summary, _lowSpace);
        var problems = summary.Problems > 0;
        ProblemsButton.Visibility = problems ? Visibility.Visible : Visibility.Collapsed;
        CapacityHint.Visibility = problems ? Visibility.Collapsed : Visibility.Visible;
        StatusLight.Fill = (Brush)FindResource(problems || _lowSpace ? "Brush.Status.Warning" : "Brush.Status.Success");
        if ((_isInstalling || _isLoadingMetadata) && !problems && !_lowSpace) return;
        var baseStatus = summary.Active == 0 && !problems ? "대기 중" : summary.Text;
        SystemStatusTextBlock.Text = baseStatus +
            (_lowSpace ? " · 공간 부족" : summary.Active == 0 && !problems && !_toolService.AreRequiredToolsAvailable()
                ? " · 도구 설치 필요" : "");
    }

    private static bool NeedsAttention(RecordingSessionViewModel recording) =>
        recording.State == RecordingSessionState.Failed || recording.SchedulePaused && recording.RequiresCredentials;

    private void ProblemsButton_Click(object sender, RoutedEventArgs e)
    {
        ShowHistory(false);
        RecordingSearchTextBox.Clear();
        var failed = _recordings.Where(NeedsAttention).ToList();
        if (failed.Count == 0) return;
        var index = failed.FindIndex(r => r == RecordingListBox.SelectedItem);
        var next = failed[(index + 1) % failed.Count];
        RecordingListBox.SelectedItem = next;
        RecordingListBox.ScrollIntoView(next);
    }

    private void RefreshSelectedState()
    {
        var hasSelection = RecordingListBox.SelectedItem is RecordingSessionViewModel;
        SelectedDetailHost.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        EmptyDetailPanel.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
        AddRecordingButton.Style = (Style)FindResource(_recordings.Count > 0 ? "Button.Primary" : "Button.Default");
    }

    private void RefreshDiskSpace()
    {
        var folderLabel = Path.GetFileName(_outputFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        StorageStatusTextBlock.Text = string.IsNullOrWhiteSpace(folderLabel) ? _outputFolder : folderLabel;
        StorageStatusTextBlock.ToolTip = _outputFolder;
        var estimates = _monitor.Sample(DateTimeOffset.UtcNow, _outputFolder,
            _recordings.Select(r => r.LiveFile).OfType<FileSample>(), ReadSpace);
        var space = estimates[0].Space;
        DiskSpaceProgressBar.Value = space is { Total: > 0 } ? 100d * (1 - (double)space.Free / space.Total) : 0;
        DiskSpaceTextBlock.Text = space == null ? "공간 정보 없음" : $"여유 {FormatBytes(space.Free)}";
        var hasActive = _recordings.Any(r => r.IsActive);
        EstimateText.Text = hasActive
            ? string.Join(Environment.NewLine, estimates.Select(d => $"{d.Root} 녹화 가능 · {d.Remaining}"))
            : "";
        EstimateText.Visibility = string.IsNullOrWhiteSpace(EstimateText.Text) ? Visibility.Collapsed : Visibility.Visible;
        var low = estimates.Where(d => d.WarningLevel > 0).ToArray();
        _lowSpace = low.Length > 0;
        var warning = string.Join(Environment.NewLine, low.Select(d =>
            $"{d.Root} 공간 부족 · {(d.WarningLevel == 2 ? 1 : 5)} GiB 이하"));
        if (SpaceWarning.Text != warning) SpaceWarning.Text = warning;
        if (low.Any(d => d.Notify))
            System.Media.SystemSounds.Exclamation.Play();
        RefreshChrome();
    }

    private static DriveSpace? ReadSpace(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            return new(drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal void SetHighlightKey(ShortcutKey key)
    {
        _highlightKey = key;
        HighlightButton.Content = $"하이라이트 ({key.Name})";
    }

    private void RecordingWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true } ||
            e.OriginalSource is TextBoxBase or PasswordBox or ComboBox { IsEditable: true } ||
            !ShortcutKeyResolver.TryResolveVirtualKey(e, out var key) || key != _highlightKey.VirtualKey) return;
        e.Handled = true;
        if (!e.IsRepeat) MarkHighlight();
    }

    private void HighlightButton_Click(object sender, RoutedEventArgs e) => MarkHighlight();

    internal string MarkHighlight()
    {
        if (ExitPending) return "녹화를 정리하고 있습니다.";
        try
        {
            var samples = _recordingTasks.Keys.Select(r => r.SampleHighlight()).OfType<HighlightSample>();
            var marker = _history.Highlights.Mark(samples, HighlightMemo.Text);
            if (marker == null)
                return HighlightFeedback.Text = "현재 데이터가 기록 중인 파일이 없습니다.";
            HighlightMemo.Clear();
            RefreshHistoryCount();
            return HighlightFeedback.Text = $"{marker.MarkedAt:HH:mm:ss} · 녹화 {marker.Points.Count}개에 하이라이트를 표시했습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HighlightFeedback.Text = "하이라이트 저장 실패 · " + ex.Message;
        }
    }

    private void HighlightHistory_Click(object sender, RoutedEventArgs e)
    {
        var show = HighlightPanel.Visibility != Visibility.Visible;
        HighlightPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HistoryList.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        RefreshHistoryCount();
    }

    private void HighlightSearch_Changed(object sender, TextChangedEventArgs e) => _highlightView.Refresh();

    private void RefreshHighlightSelection()
    {
        CopyHighlights.IsEnabled = HighlightList.HasItems;
        NoHighlights.Visibility = HighlightList.HasItems ? Visibility.Collapsed : Visibility.Visible;
        if (HighlightList.SelectedIndex < 0 && HighlightList.HasItems) HighlightList.SelectedIndex = 0;
    }

    private void HighlightList_Changed(object sender, SelectionChangedEventArgs e)
    {
        var marker = HighlightList.SelectedItem as RecordingHighlight;
        HighlightDetail.DataContext = marker;
        HighlightDetail.Visibility = marker == null ? Visibility.Collapsed : Visibility.Visible;
        EditedHighlightMemo.Text = marker?.Memo ?? "";
    }

    private void SaveHighlightMemo_Click(object sender, RoutedEventArgs e)
    {
        if (HighlightList.SelectedItem is not RecordingHighlight marker) return;
        try
        {
            _history.Highlights.EditMemo(marker.Id, EditedHighlightMemo.Text);
            HighlightList.SelectedItem = HighlightList.Items.Cast<RecordingHighlight>()
                .FirstOrDefault(m => m.Id == marker.Id);
            RefreshHighlightSelection();
            HighlightFeedback.Text = "공통 메모를 저장했습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HighlightFeedback.Text = "메모 저장 실패 · " + ex.Message;
        }
    }

    private void CopyHighlights_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CopyHighlightText(_history.Highlights.Export(HighlightSearch.Text));
            HighlightFeedback.Text = $"하이라이트 {HighlightList.Items.Count}개를 JSON으로 복사했습니다.";
        }
        catch (ExternalException ex) { HighlightFeedback.Text = "클립보드 복사 실패 · " + ex.Message; }
    }

    private void RefreshHistoryCount()
    {
        var count = _history.Items.Count(item => item.NeedsAttention);
        HistoryButton.Content = count == 0 ? "녹화 파일 이력" : $"녹화 파일 이력 · 확인 필요 {count}";
        HistoryButton.Foreground = (Brush)FindResource(count == 0 ? "Brush.Text.Primary" : "Brush.Text.Warning");
        var show = HighlightPanel.Visibility == Visibility.Visible;
        HighlightHistoryButton.Content = show ? "파일 이력 보기" : $"하이라이트 보기 · {_history.Highlights.Items.Count}";
        EmptyHistory.Visibility = !show && _history.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HistoryButton_Click(object sender, RoutedEventArgs e) =>
        ShowHistory(HistoryPanel.Visibility != Visibility.Visible);

    private void ShowHistory(bool show)
    {
        HistoryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CatalogPanel.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HistoryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RecordingHistoryEntry item }) return;
        try
        {
            if (Directory.Exists(item.OutputFolder)) OpenFolder(item.OutputFolder);
            else DarkMessageDialog.Show(this, "녹화 당시 저장 폴더를 찾을 수 없습니다.", "폴더 열기");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            DarkMessageDialog.Show(this, ex.Message, "폴더 열기");
        }
    }

    private async void RecheckHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RecordingHistoryEntry item } button) return;
        button.SetCurrentValue(IsEnabledProperty, false);
        button.Content = "검사 중…";
        try { await _history.RecheckAsync(item, _toolService.FindFfprobeExecutable, _windowLifetime.Token); }
        finally
        {
            button.Content = "파일 재검사";
            button.GetBindingExpression(IsEnabledProperty)?.UpdateTarget();
        }
    }

    private void RemoveHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecordingHistoryEntry item } &&
            DarkMessageDialog.Show(this, "이력만 삭제할까요? 녹화 파일은 그대로 유지됩니다.", "이력 삭제",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _history.Remove(item);
    }

    private void LoadCatalog()
    {
        var state = _catalogStorage.Load(_outputFolder);
        _outputFolder = state.OutputFolder;
        foreach (var item in state.Items)
        {
            var recording = RecordingSessionViewModel.FromCatalogItem(item, _outputFolder);
            recording.PropertyChanged += Recording_PropertyChanged;
            _recordings.Add(recording);
        }

        RecordingListBox.SelectedItem = _recordings.FirstOrDefault();
    }

    private void SaveCatalog()
    {
        try
        {
            _catalogStorage.Save(new RecordingCatalogState(
                _outputFolder,
                _recordings.Select(recording => recording.ToCatalogItem()).ToArray()));
            CatalogWarning.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CatalogWarning.Text = "녹화 목록과 예약 변경 사항 저장 실패 · " + ex.Message;
            CatalogWarning.Visibility = Visibility.Visible;
        }
    }

    private void OpenFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(folder);
        Process.Start(startInfo);
    }

    internal async Task<bool> PrepareExitAsync(Window owner)
    {
        if (ExitPending) return false;
        CatalogPanel.IsEnabled = false;
        // The modal prompt pumps the dispatcher. Jobs can finish and leave the dictionary meanwhile.
        var jobs = _recordingTasks.Keys.ToArray();
        var completion = Task.WhenAll(_recordingTasks.Values.ToArray());
        var accepted = await _exit.PrepareAsync(jobs.Length,
            _confirmExit ?? (count => DarkMessageDialog.Show(owner,
                $"연결·녹화·정리 중인 작업이 {count}개 있습니다.\n\n예 — 정리 후 종료\n아니요 — 계속 녹화",
                "녹화 종료 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                == MessageBoxResult.Yes),
            () =>
            {
                foreach (var recording in jobs)
                {
                    _scheduler.Pause(recording);
                    recording.RequestStop();
                }
                return completion;
            },
            message => DarkMessageDialog.Show(owner, message, "녹화 정리", MessageBoxButton.OK, MessageBoxImage.Warning));
        if (!accepted) CatalogPanel.IsEnabled = true;
        return accepted;
    }

    internal void ReleaseExit()
    {
        _exit.Release();
        CatalogPanel.IsEnabled = true;
    }

    private void RecordingWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (e.Cancel) return;
        // Keep the dispatcher timer alive while the owner is open. The main window
        // restores a minimized recording window when its recording button is clicked.
        if (Owner != null && !ExitPending && !HasActiveRecordings && _scheduler.HasPending)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized;
            return;
        }
        var action = SessionPolicy.Closing(_allowClose, ExitPending, HasActiveRecordings);
        e.Cancel = action != CloseAction.Allow;
        if (action == CloseAction.Confirm) _ = StopAllThenCloseAsync();
    }

    private async Task StopAllThenCloseAsync()
    {
        if (!await PrepareExitAsync(this)) return;
        await System.Windows.Threading.Dispatcher.Yield();
        if (Owner != null && _scheduler.HasPending)
        {
            ReleaseExit();
            WindowState = WindowState.Minimized;
            return;
        }
        _allowClose = true;
        Close();
    }

    private void RecordingWindow_Closed(object? sender, EventArgs e)
    {
        _allowClose = true;
        _scheduler.Dispose();
        _windowLifetime.Cancel();
        _windowLifetime.Dispose();
        _uiTimer.Stop();
        SaveCatalog();
        foreach (var recording in _recordings)
        {
            recording.PropertyChanged -= Recording_PropertyChanged;
            recording.Dispose();
        }
    }

    private void ThumbnailBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var border = (Border)sender;
        var radius = border.CornerRadius.TopLeft;
        border.Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    private static string GetDefaultOutputFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
        {
            videos = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        return Path.Combine(videos, "Stream Orchestra");
    }
}
