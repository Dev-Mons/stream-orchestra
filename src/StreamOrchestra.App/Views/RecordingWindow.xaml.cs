using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.App.Views;

public partial class RecordingWindow : Window
{
    private const int MaxConcurrentRecordings = 5;
    private readonly RecordingToolService _toolService;
    private readonly RecordingCatalogStorageService _catalogStorage;
    private readonly Func<int, bool>? _confirmExit;
    private readonly RecordingHistoryService _history;
    private readonly CancellationTokenSource _historyLifetime = new();
    private readonly RecordingMonitor _monitor = new();
    private bool _lowSpace;
    internal event Action<RecordingSummary, bool>? SummaryChanged;
    private readonly SoopStreamMetadataService _metadataService = new();
    private readonly ObservableCollection<RecordingSessionViewModel> _recordings = [];
    private readonly Dictionary<RecordingSessionViewModel, Task<RecordingResult>> _recordingTasks = [];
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
        string outputFolder, Func<int, bool>? confirmExit, RecordingToolService tools)
    {
        _toolService = tools;
        _catalogStorage = storage;
        _confirmExit = confirmExit;
        InitializeComponent();
        _history = new(storage.DataFolder);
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
        SourceInitialized += (_, _) => EnableImmersiveDarkTitleBar();
        Closing += RecordingWindow_Closing;
        Closed += RecordingWindow_Closed;
    }

    private async void RecordingWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadCatalog();
        _uiTimer.Start();
        RefreshChrome();
        RefreshDiskSpace();
        _ = RefreshMissingThumbnailsAsync();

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
        var dialog = new AddRecordingDialog(suggestedUrl) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var existing = _recordings.FirstOrDefault(recording =>
            recording.StreamUrl.Equals(dialog.StreamUrl, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            RecordingListBox.SelectedItem = existing;
            MessageBox.Show(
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
            MessageBox.Show(this, $"저장 폴더를 만들 수 없습니다.\n\n{ex.Message}", "폴더 오류");
            return;
        }

        var request = new RecordingRequest(
            dialog.StreamUrl,
            _outputFolder,
            dialog.QualityId,
            DateTimeOffset.Now,
            dialog.Username,
            dialog.Password);
        var metadata = await TryResolveMetadataAsync(request);
        if (ExitPending) return;
        var recording = new RecordingSessionViewModel(
            Guid.NewGuid().ToString("N"),
            request,
            metadata?.ThumbnailPath,
            metadata?.DisplayName,
            metadata?.Title,
            requiresCredentials: !string.IsNullOrWhiteSpace(dialog.Username));
        recording.PropertyChanged += Recording_PropertyChanged;
        _recordings.Add(recording);
        RecordingListBox.SelectedItem = recording;
        SaveCatalog();
        RefreshChrome();
        await StartRecordingSessionAsync(recording, dialog.Username, dialog.Password);
    }

    private async void RecordingPrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (ExitPending) return;
        if ((sender as FrameworkElement)?.DataContext is not RecordingSessionViewModel recording)
        {
            return;
        }

        if (recording.CanStop)
        {
            recording.RequestStop();
            RefreshChrome();
            return;
        }

        string? username = recording.Request.Username;
        string? password = null;
        if (recording.RequiresCredentials)
        {
            var credentialsDialog = new RecordingCredentialsDialog(username) { Owner = this };
            if (credentialsDialog.ShowDialog() != true)
            {
                return;
            }

            username = credentialsDialog.Username;
            password = credentialsDialog.Password;
        }

        await StartRecordingSessionAsync(recording, username, password);
    }

    private async Task StartRecordingSessionAsync(
        RecordingSessionViewModel recording,
        string? username = null,
        string? password = null)
    {
        if (ExitPending || recording.IsActive)
        {
            return;
        }

        if (_recordings.Count(candidate => candidate.IsActive) >= MaxConcurrentRecordings)
        {
            MessageBox.Show(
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
            MessageBox.Show(this, "녹화 도구를 찾을 수 없습니다.", "녹화 도구 확인");
            return;
        }

        if (string.IsNullOrWhiteSpace(recording.ThumbnailSource))
        {
            var metadataRequest = recording.Request with { Username = username, Password = password };
            var metadata = await TryResolveMetadataAsync(metadataRequest);
            if (metadata is not null)
            {
                recording.UpdateMetadata(metadata);
                SaveCatalog();
            }
        }

        if (ExitPending || recording.IsActive || !_recordings.Contains(recording) ||
            _recordingTasks.Count >= MaxConcurrentRecordings) return;
        recording.History = _history;
        var task = recording.StartAsync(
            executablePath,
            ffmpegExecutablePath,
            _outputFolder,
            username,
            password);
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
            await task;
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
        var executablePath = _toolService.FindExecutable();
        if (executablePath is null)
        {
            return null;
        }

        _isLoadingMetadata = true;
        SystemStatusTextBlock.Text = "실제 방송 정보와 썸네일을 불러오는 중";
        try
        {
            return await _metadataService.ResolveAsync(executablePath, request);
        }
        catch
        {
            return null;
        }
        finally
        {
            _isLoadingMetadata = false;
            RefreshChrome();
        }
    }

    private async Task RefreshMissingThumbnailsAsync()
    {
        var executablePath = _toolService.FindExecutable();
        if (executablePath is null)
        {
            return;
        }

        foreach (var recording in _recordings.Where(recording =>
                     string.IsNullOrWhiteSpace(recording.ThumbnailSource) &&
                     !recording.RequiresCredentials))
        {
            var metadata = await TryResolveMetadataAsync(recording.Request);
            if (metadata is not null)
            {
                recording.UpdateMetadata(metadata);
                SaveCatalog();
            }
        }
    }

    private async Task<bool> EnsureRecordingToolsAsync()
    {
        if (_toolService.AreRequiredToolsAvailable())
        {
            return true;
        }

        var answer = MessageBox.Show(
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
            MessageBox.Show(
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
        OpenFolder(_outputFolder);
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
            MessageBox.Show(this, "진행 중인 녹화를 먼저 중지해 주세요.", "방송 제거");
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"'{recording.DisplayName}' 방송을 목록에서 제거할까요?\n저장된 영상 파일은 삭제되지 않습니다.",
            "방송 제거",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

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
            MessageBox.Show(
                this,
                "녹화 중에는 저장 위치를 변경할 수 없습니다.\n진행 중인 녹화를 먼저 중지해 주세요.",
                "저장 위치 변경",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "모든 방송의 녹화 파일을 저장할 폴더 선택",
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
            recording.UpdateOutputFolder(_outputFolder);
        }

        SaveCatalog();
        RefreshDiskSpace();
    }

    private async void RecordingToolSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _toolService.AreRequiredToolsAvailable() ? "업데이트" : "설치";
        var answer = MessageBox.Show(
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
        if (e.PropertyName is nameof(RecordingSessionViewModel.State) or
            nameof(RecordingSessionViewModel.DisplayName) or
            nameof(RecordingSessionViewModel.DetailTitle) or
            nameof(RecordingSessionViewModel.ThumbnailSource))
        {
            _recordingsView.Refresh();
            SaveCatalog();
            RefreshChrome();
        }
    }

    private void RefreshLiveState()
    {
        var now = DateTimeOffset.Now;
        foreach (var recording in _recordings)
        {
            recording.Tick(now);
        }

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

        var summary = RecordingSummary.Count(_recordings.Select(r => r.State));
        SummaryChanged?.Invoke(summary, _lowSpace);
        var problems = summary.Problems > 0;
        ProblemsButton.Visibility = problems ? Visibility.Visible : Visibility.Collapsed;
        CapacityHint.Visibility = problems ? Visibility.Collapsed : Visibility.Visible;
        StatusLight.Fill = problems || _lowSpace ? System.Windows.Media.Brushes.Orange :
            (System.Windows.Media.Brush)FindResource("SuccessBrush");
        if ((_isInstalling || _isLoadingMetadata) && !problems && !_lowSpace) return;
        SystemStatusTextBlock.Text = summary.Text +
            (_lowSpace ? " · 공간 부족" : summary.Active == 0 && !problems && !_toolService.AreRequiredToolsAvailable()
                ? " · 도구 설치 필요" : "");
    }

    private void ProblemsButton_Click(object sender, RoutedEventArgs e)
    {
        ShowHistory(false);
        RecordingSearchTextBox.Clear();
        var failed = _recordings.Where(r => r.State == RecordingSessionState.Failed).ToList();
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
    }

    private void RefreshDiskSpace()
    {
        StorageStatusTextBlock.Text = _outputFolder;
        var estimates = _monitor.Sample(DateTimeOffset.UtcNow, _outputFolder,
            _recordings.Select(r => r.LiveFile).OfType<FileSample>(), ReadSpace);
        var space = estimates[0].Space;
        DiskSpaceProgressBar.Value = space is { Total: > 0 } ? 100d * (1 - (double)space.Free / space.Total) : 0;
        DiskSpaceTextBlock.Text = space == null ? "공간 정보 없음" : $"여유 공간 {FormatBytes(space.Free)}";
        EstimateText.Text = string.Join(Environment.NewLine, estimates.Select(d => $"{d.Root} 녹화 가능 · {d.Remaining}"));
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

    private void RefreshHistoryCount()
    {
        var count = _history.Items.Count(item => item.NeedsAttention);
        HistoryButton.Content = count == 0 ? "녹화 파일 이력" : $"녹화 파일 이력 · 확인 필요 {count}";
        HistoryButton.Foreground = count == 0 ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Orange;
        EmptyHistory.Visibility = _history.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
            else MessageBox.Show(this, "녹화 당시 저장 폴더를 찾을 수 없습니다.", "폴더 열기");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show(this, ex.Message, "폴더 열기");
        }
    }

    private async void RecheckHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RecordingHistoryEntry item } button) return;
        button.IsEnabled = false;
        button.Content = "검사 중…";
        try { await _history.RecheckAsync(item, _toolService.FindFfprobeExecutable, _historyLifetime.Token); }
        finally
        {
            button.Content = "파일 재검사";
            button.IsEnabled = true;
        }
    }

    private void RemoveHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecordingHistoryEntry item } &&
            MessageBox.Show(this, "이력만 삭제할까요? 녹화 파일은 그대로 유지됩니다.", "이력 삭제",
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
        _catalogStorage.Save(new RecordingCatalogState(
            _outputFolder,
            _recordings.Select(recording => recording.ToCatalogItem()).ToArray()));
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
            _confirmExit ?? (count => MessageBox.Show(owner,
                $"연결·녹화·정리 중인 작업이 {count}개 있습니다.\n\n예 — 정리 후 종료\n아니요 — 계속 녹화",
                "녹화 종료 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                == MessageBoxResult.Yes),
            () =>
            {
                foreach (var recording in jobs) recording.RequestStop();
                return completion;
            },
            message => MessageBox.Show(owner, message, "녹화 정리", MessageBoxButton.OK, MessageBoxImage.Warning));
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
        var action = SessionPolicy.Closing(_allowClose, ExitPending, HasActiveRecordings);
        e.Cancel = action != CloseAction.Allow;
        if (action == CloseAction.Confirm) _ = StopAllThenCloseAsync();
    }

    private async Task StopAllThenCloseAsync()
    {
        if (!await PrepareExitAsync(this)) return;
        await System.Windows.Threading.Dispatcher.Yield();
        _allowClose = true;
        Close();
    }

    private void RecordingWindow_Closed(object? sender, EventArgs e)
    {
        _allowClose = true;
        _historyLifetime.Cancel();
        _historyLifetime.Dispose();
        _uiTimer.Stop();
        SaveCatalog();
        foreach (var recording in _recordings)
        {
            recording.PropertyChanged -= Recording_PropertyChanged;
            recording.Dispose();
        }
    }

    private void EnableImmersiveDarkTitleBar()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var enabled = 1;
            _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
        }
        catch (DllNotFoundException)
        {
            // 구형 Windows에서는 기본 제목 표시줄을 사용한다.
        }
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);
}
