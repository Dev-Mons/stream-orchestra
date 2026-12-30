using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Diagnostics;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow : Window
{
    private const int KeyPressedMask = 0x8000;
    private static readonly TimeSpan SoopSlotReplacementReleaseDelay = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan SoopGroupRecoveryReleaseDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan SoopGroupRecoveryStepDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SoopGroupRecoveryCooldown = TimeSpan.FromSeconds(30);

    // 사이드탭 토글 버튼 아이콘: 열린 상태에선 닫기(close), 닫힌 상태에선 열기(open) 아이콘을 표시한다.
    private static readonly ImageSource SidebarCloseIcon =
        new BitmapImage(new Uri("pack://application:,,,/StreamOrchestra.App;component/Assets/sidebar-close.png"));
    private static readonly ImageSource SidebarOpenIcon =
        new BitmapImage(new Uri("pack://application:,,,/StreamOrchestra.App;component/Assets/sidebar-open.png"));

    private readonly WebViewProfileService _profileService;
    private readonly WebViewBrowsingDataService _webViewBrowsingDataService = new();
    private readonly BrowserCacheUsageService _browserCacheUsageService = new();
    private readonly WebViewRuntimeDiagnosticsService _diagnosticsService = new();
    private readonly PresetStorageService _presetStorageService;
    private readonly LayoutPresetService _layoutPresetService;
    private readonly StreamNavigationService _streamNavigationService = new();
    private readonly SlotSelectionService _slotSelectionService = new();
    private readonly SlotSwapService _slotSwapService = new();
    private readonly SlotExternalBrowserService _slotExternalBrowserService = new();
    private readonly SlotRemovalSelectionService _slotRemovalSelectionService = new();
    private readonly LayoutTemplateCandidateService _layoutTemplateCandidateService = new();
    private readonly LayoutTransitionPlanner _layoutTransitionPlanner = new();
    private readonly LayoutTransitionCoordinator _layoutTransitionCoordinator = new();
    private readonly AppWindowPlacementService _appWindowPlacementService = new();
    private readonly WorkspaceSlotVisibilityService _workspaceSlotVisibilityService = new();
    private readonly WorkspacePresetNormalizationService _workspacePresetNormalizationService;
    private readonly WorkspaceRestoreService _workspaceRestoreService;
    private readonly UpdateService? _updateService;
    private readonly CancellationTokenSource _updateCancellationTokenSource = new();
    private readonly List<StreamSlotView> _slots = [];
    private IReadOnlyList<LayoutPreset> _builtInLayouts = [];
    private List<LayoutPreset> _customLayouts = [];
    private IReadOnlyList<LayoutPreset> _layouts = [];
    private List<WorkspacePreset> _workspaces = [];
    private AppState? _loadedAppState;
    private bool _restoreMaximizedAfterBoundsApplied;
    private readonly DispatcherTimer _diagnosticsTimer;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly DispatcherTimer _swapModeKeyboardPollTimer;
    private DispatcherTimer? _statusToastTimer;
    private DispatcherTimer? _centerVolumeTimer;
    private readonly AppStateSaveQueue _saves;
    private readonly RestoreGroupLocks _restoreGroups = new();
    private WorkspaceRestoreRun _restore;
    private bool _closed;
    private bool _restartPending;
    private bool _closeAfterCleanup;
    private RecordingWindow? _recordingWindow;
    private WorkspacePreset? _activeWorkspace;
    private StreamSlotView? _selectedSlot;
    private ExplorerPanel? _explorerPanel;
    private ChromeWindowPlacementWatcher? _chromeWindowPlacementWatcher;
    private readonly LayoutCardPresenter _layoutCardPresenter = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSoopLimitRecoveryByGroup = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _recoveringSoopLimitGroups = new(StringComparer.OrdinalIgnoreCase);
    private LayoutCardMode _layoutCardMode = LayoutCardMode.Add;
    private bool _isExplorerPanelVisible = true;
    private bool _isBrowserDataClearInProgress;
    private bool _isUpdateOperationInProgress;
    private bool _isAppStateAutoSaveReady;
    private GridLength _lastExplorerColumnWidth = new(360);
    private LayoutPreset? _selectedLayout;
    private ShortcutSettings _shortcutSettings = new();

    internal static AppStateSaveQueue CreateSaveQueue(Action save, Action<Exception> report) =>
        new(save, report, new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) });

    public MainWindow() : this(new WebViewProfileService(), new PresetStorageService()) { }

    internal MainWindow(WebViewProfileService profiles, PresetStorageService storage)
    {
        _restore = new WorkspaceRestoreRun(1, _restoreGroups);
        _restore.KeepUnopened([]);
        _profileService = profiles;
        _presetStorageService = storage;
        _saves = CreateSaveQueue(() => _presetStorageService.SaveAppState(CaptureAppState()),
            ex => StatusTextBlock.Text = $"세션 저장 실패: {ex.Message}");
        _layoutPresetService = new LayoutPresetService(_presetStorageService.DataFolder);
        _workspacePresetNormalizationService = new WorkspacePresetNormalizationService(_streamNavigationService);
        _workspaceRestoreService = new WorkspaceRestoreService(
            _workspacePresetNormalizationService,
            _workspaceSlotVisibilityService);
        InitializeComponent();
        _layoutCardPresenter.CardChosen += LayoutCardPresenter_CardChosen;

        _loadedAppState = _presetStorageService.LoadAppState();
        RestoreWindowPlacement(_loadedAppState?.Window);
        _shortcutSettings = _loadedAppState?.Shortcuts ?? new ShortcutSettings();
        HighlightMenu.InputGestureText = _shortcutSettings.HighlightKey.Name;
        UpdateStreamMenuGestures();

        _updateService = TryCreateUpdateService(_loadedAppState?.AutoUpdate ?? new AutoUpdateState());

        CreateExplorerPanel();
        Chat.CloseRequested += CloseChat;
        _playback = _loadedAppState?.Playback ?? new();
        CreateSlots();
        RefreshListening();
        InitializeSyncFeature();
        ApplyShortcutLabelsToSlots();
        UpdateMuteAllTooltip();
        LoadLayouts(_loadedAppState?.LastSession?.LayoutId);
        LoadWorkspacePresets();
        ApplyViewState(_loadedAppState);
        RefreshQualityMenuChecks();
        _diagnosticsTimer = CreateDiagnosticsTimer();
        StatusTextBlock.Text = $"브라우저 프로필 저장 위치 · {_profileService.BaseProfileFolder}";
        UpdateDiagnostics();
        _diagnosticsTimer.Start();
        _swapModeKeyboardPollTimer = CreateSwapModeKeyboardPollTimer();
        _updateCheckTimer = CreateUpdateCheckTimer();

        Loaded += MainWindow_Loaded;
        ContentRendered += ShowUpdateRestartNotice;
        Loaded += (_, _) => StartChannelMonitoring();
        Activated += (_, _) => ShowNextChannelAlert();
        SourceInitialized += MainWindow_SourceInitialized;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        PreviewKeyUp += MainWindow_PreviewKeyUp;
        SizeChanged += (_, _) =>
        {
            ToggleChatButton.Visibility = ActualWidth >= 980 ? Visibility.Visible : Visibility.Collapsed;
            UpdateQualityHeader();
            QueueRefreshOverlayPlacements();
            QueueAppStateSave();
        };
        LocationChanged += (_, _) =>
        {
            RefreshOverlayPlacements();
            QueueAppStateSave();
        };
        Deactivated += (_, _) =>
        {
            CloseStatusToast();
            ChannelAlert.IsOpen = false;
            if (!_syncDialogOpen) ExitSyncMode();
            SetRemoveModeActive(false);
            SetSwapModeActive(false);
            if (_layoutCardMode == LayoutCardMode.Switch)
            {
                HideSwitchLayoutCards();
            }
        };

        // 상태 메시지가 갱신될 때마다 좌측 토스트를 잠깐 띄운다.
        StatusToast.Opened += (_, _) => RefreshStatusToastPlacement(opened: true);
        StatusToastSurface.SizeChanged += (_, _) => RefreshStatusToastPlacement();
        DependencyPropertyDescriptor
            .FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(StatusTextBlock, (_, _) => ShowStatusToast());
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        HandleShortcutKeyEvent(e, pressed: true, e.IsRepeat);
    }

    private void MainWindow_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        HandleShortcutKeyEvent(e, pressed: false, e.IsRepeat);
    }

    private void HandleShortcutKeyEvent(KeyEventArgs e, bool pressed, bool isRepeat)
    {
        var resolvedKey = e.Key == Key.System ? e.SystemKey : e.Key;
        var chatNavigation = (Chat.IsKeyboardFocusWithin || e.OriginalSource is Visual target && Chat.IsAncestorOf(target)) &&
            resolvedKey is Key.Tab or Key.LeftShift or Key.RightShift or Key.Left or Key.Right or
                Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.Space;
        if (chatNavigation || IsEditingText(e.OriginalSource))
        {
            // Focus may have moved to an editor while the user was holding a shortcut.
            if (!pressed && ShortcutKeyResolver.TryResolveVirtualKey(e, out var releasedKey))
                ReleaseHeldShortcut(releasedKey);
            return;
        }
        if (pressed && resolvedKey == Key.Escape && _isSyncEditMode)
        {
            ExitSyncMode();
            e.Handled = true;
            return;
        }

        if (pressed && !isRepeat && resolvedKey == Key.Escape &&
            _layoutCardMode == LayoutCardMode.Switch && _layoutCardPresenter.IsOpen)
        {
            HideSwitchLayoutCards();
            StatusTextBlock.Text = "레이아웃 선택을 취소했습니다.";
            e.Handled = true;
            return;
        }

        if (pressed && !isRepeat && resolvedKey == Key.Escape && _focusedView && CanToggleFocus)
        {
            ToggleFocus();
            e.Handled = true;
            return;
        }

        if (resolvedKey == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && _undo is not null && !_isSyncEditMode)
        {
            if (Keyboard.FocusedElement is Microsoft.Web.WebView2.Wpf.WebView2 browser)
            {
                // Slots forward Ctrl+Z themselves. Leave native editing enabled in Explorer.
                if (pressed && !isRepeat && browser == _explorerPanel?.Browser)
                    _ = TryUndoFromExplorerAsync(browser);
                return;
            }
            if (pressed && !isRepeat) UndoLayout_Click(this, e);
            e.Handled = true;
            return;
        }

        // WPF WebView2 forwards CoreWebView2Controller.AcceleratorKeyPressed through PreviewKeyDown.
        // Handling it here also prevents the player from seeking with VK_LEFT / VK_RIGHT.
        if (_isSyncEditMode && resolvedKey is Key.Left or Key.Right && !SyncMinimumSafetySlider.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            if (pressed)
            {
                _selectedSlot?.AdjustSyncDelay(resolvedKey, Keyboard.Modifiers);
            }

            return;
        }

        if (!ShortcutKeyResolver.TryResolveVirtualKey(e, out var virtualKey))
        {
            return;
        }

        var action = _shortcutSettings.GetAction(virtualKey);
        if (action is null)
        {
            if (resolvedKey == Key.F9 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (pressed && !isRepeat) ToggleChat_Click(this, e);
                return;
            }
            if (resolvedKey is Key.F7 or Key.F8 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (pressed && !isRepeat)
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closed || !IsEnabled || IsEditingText()) return;
                        if (resolvedKey == Key.F8) MoveStream(_selectedSlot);
                        else if (_explorerPanel is { } panel && panel.Browser.IsKeyboardFocusWithin)
                            ShowStreamBatch(panel.CurrentUrl, _selectedSlot);
                        else ShowStreamBatch();
                    }));
                return;
            }
            if (_isSyncEditMode && resolvedKey == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                if (pressed && !isRepeat) SyncManage_Click(this, e);
            }
            return;
        }

        // Tab(포커스 이동)·Alt(메뉴 활성화)에 매핑된 단축키는 기본 동작을 막기 위해 이벤트를 소비한다.
        if (action is ShortcutAction.MuteAll or ShortcutAction.SyncMode or ShortcutAction.FocusView or ShortcutAction.Highlight ||
            virtualKey is ShortcutKeyResolver.VkTab or ShortcutKeyResolver.VkMenu)
        {
            e.Handled = true;
        }

        ActivateAction(action.Value, pressed, isRepeat);
    }

    // 화면 조작 동작을 활성/비활성한다(창 키 이벤트·WebView2 메시지 공용).
    private void ActivateAction(ShortcutAction action, bool pressed, bool isRepeat)
    {
        if (SuppressSyncModifier(_isSyncEditMode, action, _shortcutSettings.GetKey(action).VirtualKey))
        {
            return;
        }

        switch (action)
        {
            case ShortcutAction.Highlight:
                if (pressed && !isRepeat) MarkRecordingHighlight();
                break;
            case ShortcutAction.Remove:
                // 카드 선택 후 싱크 해제를 기다리는 동안 반복 입력이나 늦은 WebView 메시지로
                // 이전 레이아웃의 제거 버튼이 다시 열리지 않게 한다. 키 해제는 항상 처리한다.
                if (pressed && (isRepeat || _layoutTransitionCoordinator.IsRunning))
                {
                    return;
                }

                SetRemoveModeActive(pressed);
                break;
            case ShortcutAction.Swap:
                SetSwapModeActive(pressed);
                break;
            case ShortcutAction.Switch:
                // 직접 선택기는 홀드가 아니라 한 번 눌러 열고, 선택·ESC·재입력으로 닫는다.
                if (pressed && !isRepeat)
                {
                    ToggleDirectLayoutPicker();
                }

                break;
            case ShortcutAction.ToggleExplorer:
                // 홀드가 아니라 누를 때마다 토글한다(자동 반복은 무시).
                if (pressed && !isRepeat)
                {
                    SetExplorerPanelVisible(!_isExplorerPanelVisible);
                    StatusTextBlock.Text = _isExplorerPanelVisible
                        ? "탐색 패널을 표시했습니다."
                        : "탐색 패널을 숨겼습니다.";
                }

                break;
            case ShortcutAction.FocusView:
                if (pressed && !isRepeat && CanToggleFocus) ToggleFocus();
                break;
            case ShortcutAction.SyncMode:
                if (pressed && !isRepeat)
                {
                    ToggleSyncMode();
                }

                break;
            case ShortcutAction.MuteAll:
                // 단발성 동작: 누를 때 한 번만 실행한다(자동 반복은 무시).
                if (pressed && !isRepeat)
                {
                    MuteAllSlots();
                }

                break;
        }
    }

    private static bool SuppressSyncModifier(bool editing, ShortcutAction action, int virtualKey) =>
        editing && action is ShortcutAction.Remove or ShortcutAction.Swap &&
        virtualKey is ShortcutKeyResolver.VkControl or ShortcutKeyResolver.VkShift;

    private bool IsEditingText(object? source = null)
    {
        // Native chat accelerators can arrive before the browser reports DOM focus.
        if (Chat.Pages.IsKeyboardFocusWithin || source is Visual visual && Chat.Pages.IsAncestorOf(visual)) return true;
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox { IsEditable: true } ||
            source is TextBoxBase or PasswordBox or ComboBox { IsEditable: true }) return true;
        var browser = source as Microsoft.Web.WebView2.Wpf.WebView2 ??
            Keyboard.FocusedElement as Microsoft.Web.WebView2.Wpf.WebView2;
        return browser != null && (browser == _explorerPanel?.Browser ? _explorerPanel.EditingText :
            _slots.Any(slot => slot.Browser == browser && slot.EditingText));
    }

    private void ReleaseHeldShortcut(int virtualKey)
    {
        var action = _shortcutSettings.GetAction(virtualKey);
        if (action == ShortcutAction.Remove && _removing) SetRemoveModeActive(false);
        if (action == ShortcutAction.Swap && _swapModeKeyboardPollTimer.IsEnabled) SetSwapModeActive(false);
    }

    private void OnSlotKeyStateChanged(int virtualKey, bool pressed)
    {
        if (!pressed)
        {
            ReleaseHeldShortcut(virtualKey);
            return;
        }
        if (IsEditingText()) return;
        if (virtualKey == ShortcutSettings.VkEscape && _isSyncEditMode)
        {
            ExitSyncMode();
            return;
        }

        if (virtualKey == ShortcutSettings.VkEscape && _focusedView && CanToggleFocus)
        {
            ToggleFocus();
            return;
        }

        // WebView2 JS는 키 상태 전이마다 한 번씩만 보고하므로 자동 반복(isRepeat) 개념이 없다.
        var action = _shortcutSettings.GetAction(virtualKey);
        if (action is not null)
        {
            ActivateAction(action.Value, pressed, isRepeat: false);
        }
    }

    // 현재 단축키 매핑을 슬롯 오버레이 안내 문구(제거 버튼 툴팁·교체 오버레이 문구)에 반영한다.
    private void ApplyShortcutLabelsToSlots()
    {
        var removeLabel = _shortcutSettings.RemoveKey.Name;
        var swapLabel = _shortcutSettings.SwapKey.Name;

        foreach (var slot in _slots)
        {
            slot.SetRemoveKeyLabel(removeLabel);
            slot.SetSwapKeyLabel(swapLabel);
        }
    }

    private void CreateExplorerPanel()
    {
        var explorerPanel = new ExplorerPanel(_profileService, _streamNavigationService);
        _explorerPanel = explorerPanel;
        _explorerPanel.HostDragStarted += ShowLayoutCards;
        _explorerPanel.HostDragCompleted += HideLayoutCards;
        _explorerPanel.ChannelsRequested += ShowChannels;
        _explorerPanel.OpenRequested += url =>
            ShowStreamBatch(url, url.Trim().IndexOfAny(['\r', '\n']) < 0 ? _selectedSlot : null);
        ExplorerHost.Content = _explorerPanel;
    }


    private void CreateSlots()
    {
        for (var slotId = 1; slotId <= 16; slotId++)
        {
            var configuration = new SlotConfiguration(slotId, _profileService.GetGroupForSlot(slotId));
            var slotView = new StreamSlotView(
                configuration,
                _profileService,
                _streamNavigationService);
            slotView.SlotSelected += SelectSlot;
            slotView.PlaybackStateChanged += _ => QueueAppStateSave();
            slotView.PlaybackStateChanged += _ => _mixer?.Refresh();
            slotView.PlaybackStateChanged += _ => RefreshChat();
            slotView.ChatSourceChanged += () =>
            {
                Chat.InvalidateSource(slotView);
                RefreshChat();
            };
            slotView.RetryRequested += RetryRestore;
            slotView.LocationReplaced += slot =>
            {
                _restore.Forget(slot.SlotId);
                QueueAppStateSave();
            };
            slotView.Quality.Changed += RefreshQualityResults;
            slotView.VolumeChanged += _ => QueueAppStateSave();
            slotView.VolumeChanged += _ => _mixer?.Refresh();
            slotView.StreamUrlDropRequested += SlotView_StreamUrlDropRequested;
            slotView.SlotSwapRequested += SlotView_SlotSwapRequested;
            slotView.OpenHereRequested += slot => ShowStreamBatch("", slot);
            slotView.MoveRequested += MoveStream;
            slotView.DroppedOutsideApp += SlotView_DroppedOutsideApp;
            slotView.RemoveSlotRequested += SlotView_RemoveSlotRequested;
            slotView.SoopPlaybackLimitDetected += SlotView_SoopPlaybackLimitDetected;
            slotView.RecoveryStatusChanged += SlotView_RecoveryStatusChanged;
            slotView.KeyStateChanged += OnSlotKeyStateChanged;
            slotView.UndoLayoutRequested += () =>
            {
                if (!IsEditingText()) UndoLayout_Click(this, new RoutedEventArgs());
            };
            slotView.SwapDragCompleted += ReconcileSwapModeWithKeyboardState;
            _slots.Add(slotView);
        }
    }

    private void LoadLayouts(string? selectedLayoutId = null)
    {
        SetUndo(null);
        var currentLayoutId = selectedLayoutId ?? _selectedLayout?.Id;

        // 빌트인 템플릿은 더 이상 사용하지 않는다. 앱은 사용자 지정 레이아웃만 사용한다.
        _builtInLayouts = [];
        _customLayouts = _layoutPresetService.LoadCustomLayouts().ToList();
        _layouts = _customLayouts;

        _selectedLayout = ResolveInitialLayout(currentLayoutId);

        RefreshLayoutSelector();
        if (_selectedLayout is not null)
        {
            ApplyLayout(_selectedLayout);
        }
        else
        {
            ShowEmptyLayoutState();
        }

        UpdateLayoutPickerButton();
    }

    private LayoutPreset? ResolveInitialLayout(string? layoutId)
    {
        if (_layouts.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(layoutId) &&
            RuntimeLayout.ForRestore(_layouts, layoutId).FirstOrDefault(layout =>
                layout.Id.Equals(layoutId, StringComparison.OrdinalIgnoreCase)) is { } match)
        {
            return match;
        }

        return _layouts[0];
    }

    private void ShowEmptyLayoutState()
    {
        _focusedView = false;
        _selectedLayout = null;
        RefreshChat();
        RefreshFocus();
        SlotsGrid.Children.Clear();
        SlotsGrid.RowDefinitions.Clear();
        SlotsGrid.ColumnDefinitions.Clear();

        var choices = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var header = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 20) };
        header.Children.Add(new TextBlock
        {
            Text = "화면 구성을 선택하세요",
            FontSize = (double)FindResource("Font.Size.Title"),
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Brush.Text.Primary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        });
        header.Children.Add(new TextBlock
        {
            Text = "바로 시작할 화면 분할을 고르거나 레이아웃을 직접 구성할 수 있습니다.",
            FontSize = (double)FindResource("Font.Size.Caption"),
            Foreground = (Brush)FindResource("Brush.Text.Muted"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        choices.Children.Add(header);

        var cards = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var cardButtonStyle = (Style)FindResource("Button.Secondary");
        var cellFill = (Brush)FindResource("Brush.Surface.ControlHover");
        var cellBorder = (Brush)FindResource("Brush.Border.Control");
        var labelBrush = (Brush)FindResource("Brush.Text.Primary");
        var subBrush = (Brush)FindResource("Brush.Text.Muted");
        foreach (var (name, desc, count) in new[]
        {
            ("1화면", "단독 시청", 1),
            ("2분할", "좌우 나란히", 2),
            ("2×2", "4개 멀티뷰", 4),
            ("직접 만들기", "사용자 배치", 0)
        })
        {
            var template = new DataTemplate();
            var rootFactory = new FrameworkElementFactory(typeof(StackPanel));
            rootFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);

            var previewFactory = new FrameworkElementFactory(typeof(Grid));
            previewFactory.SetValue(FrameworkElement.WidthProperty, 92d);
            previewFactory.SetValue(FrameworkElement.HeightProperty, 54d);
            previewFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 10));

            if (count == 1)
            {
                var cell = new FrameworkElementFactory(typeof(Border));
                cell.SetValue(Border.BackgroundProperty, cellFill);
                cell.SetValue(Border.BorderBrushProperty, cellBorder);
                cell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
                cell.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
                previewFactory.AppendChild(cell);
            }
            else if (count == 2)
            {
                var stack = new FrameworkElementFactory(typeof(UniformGrid));
                stack.SetValue(UniformGrid.ColumnsProperty, 2);
                for (var i = 0; i < 2; i++)
                {
                    var cell = new FrameworkElementFactory(typeof(Border));
                    cell.SetValue(Border.BackgroundProperty, cellFill);
                    cell.SetValue(Border.BorderBrushProperty, cellBorder);
                    cell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
                    cell.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
                    cell.SetValue(FrameworkElement.MarginProperty, i == 0 ? new Thickness(0, 0, 2, 0) : new Thickness(2, 0, 0, 0));
                    stack.AppendChild(cell);
                }
                previewFactory.AppendChild(stack);
            }
            else if (count == 4)
            {
                var grid = new FrameworkElementFactory(typeof(UniformGrid));
                grid.SetValue(UniformGrid.RowsProperty, 2);
                grid.SetValue(UniformGrid.ColumnsProperty, 2);
                for (var i = 0; i < 4; i++)
                {
                    var cell = new FrameworkElementFactory(typeof(Border));
                    cell.SetValue(Border.BackgroundProperty, cellFill);
                    cell.SetValue(Border.BorderBrushProperty, cellBorder);
                    cell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
                    cell.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
                    cell.SetValue(FrameworkElement.MarginProperty, new Thickness(1.5));
                    grid.AppendChild(cell);
                }
                previewFactory.AppendChild(grid);
            }
            else
            {
                var cell = new FrameworkElementFactory(typeof(Border));
                cell.SetValue(Border.BackgroundProperty, (Brush)FindResource("Brush.Surface.Transparent"));
                cell.SetValue(Border.BorderBrushProperty, cellBorder);
                cell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
                cell.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
                var plus = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
                plus.SetValue(System.Windows.Shapes.Path.DataProperty, (Geometry)FindResource("Icon.Plus"));
                plus.SetValue(FrameworkElement.WidthProperty, 16d);
                plus.SetValue(FrameworkElement.HeightProperty, 16d);
                plus.SetValue(System.Windows.Shapes.Shape.StretchProperty, Stretch.Uniform);
                plus.SetValue(System.Windows.Shapes.Shape.StrokeProperty, subBrush);
                plus.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.5);
                plus.SetValue(System.Windows.Shapes.Shape.StrokeStartLineCapProperty, PenLineCap.Round);
                plus.SetValue(System.Windows.Shapes.Shape.StrokeEndLineCapProperty, PenLineCap.Round);
                cell.AppendChild(plus);
                previewFactory.AppendChild(cell);
            }

            var titleFactory = new FrameworkElementFactory(typeof(TextBlock));
            titleFactory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding());
            titleFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            titleFactory.SetValue(TextBlock.ForegroundProperty, labelBrush);
            titleFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);

            var descFactory = new FrameworkElementFactory(typeof(TextBlock));
            descFactory.SetValue(TextBlock.TextProperty, desc);
            descFactory.SetValue(TextBlock.FontSizeProperty, (double)FindResource("Font.Size.Micro"));
            descFactory.SetValue(TextBlock.ForegroundProperty, subBrush);
            descFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            descFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 3, 0, 0));

            rootFactory.AppendChild(previewFactory);
            rootFactory.AppendChild(titleFactory);
            rootFactory.AppendChild(descFactory);
            template.VisualTree = rootFactory;

            var button = new Button
            {
                Content = name,
                ContentTemplate = template,
                Style = cardButtonStyle,
                Width = 132,
                Height = 132,
                Padding = new Thickness(12, 14, 12, 12),
                Margin = new Thickness(6)
            };
            if (count == 0) button.Click += EditLayoutsButton_Click;
            else button.Click += (_, _) => StartLayout(count);
            cards.Children.Add(button);
        }
        choices.Children.Add(cards);
        SlotsGrid.Children.Add(choices);

        // 보이는 슬롯이 하나도 없으므로 모든 슬롯의 재생을 중지한다.
        StopPlaybackForHiddenSlots([]);

        StatusTextBlock.Text = "빠른 시작에서 원하는 화면 수를 선택하세요.";
        UpdateLayoutPickerButton();
        QueueAppStateSave();
    }

    private void RefreshLayoutSelector()
    {
    }

    private void LoadWorkspacePresets()
    {
        var savedWorkspaces = _presetStorageService.LoadWorkspaces();
        _workspaces = _layouts.Count == 0
            ? savedWorkspaces.ToList()
            : savedWorkspaces
                .Select(workspace => _workspaceRestoreService.Prepare(workspace, RuntimeLayout.ForRestore(_layouts, workspace.LayoutId)).Workspace)
                .ToList();
        RefreshWorkspaceComboBox();
    }

    private void ApplyLayout(LayoutPreset layout, bool stopHiddenPlayback = true)
    {
        _focusedView = false;
        _selectedLayout = layout;
        RefreshChat();
        SlotsGrid.Children.Clear();
        SlotsGrid.RowDefinitions.Clear();
        SlotsGrid.ColumnDefinitions.Clear();

        var slotsById = _slots.ToDictionary(slot => slot.SlotId);
        var content = LayoutGridRenderer.Build(layout, slotsById);
        SlotsGrid.Children.Add(content);
        RefreshFocus();
        RefreshListening();
        ScheduleQuality();

        // 새 레이아웃에서 사라진 슬롯은 화면에서 빠지므로 재생을 즉시 중지한다.
        if (stopHiddenPlayback)
        {
            StopPlaybackForHiddenSlots(layout.Slots.Select(slot => slot.SlotId).ToHashSet());
        }

        StatusTextBlock.Text = $"'{layout.Name}' 레이아웃을 적용했습니다. {layout.GridColumns}×{layout.GridRows} 격자 · 화면 {layout.EffectiveSlotCount}개";
        UpdateLayoutPickerButton();
        QueueAppStateSave();
    }

    // 보이지 않게 된 슬롯(레이아웃에 포함되지 않은 슬롯)의 재생을 about:blank로 중지한다.
    private void StopPlaybackForHiddenSlots(IReadOnlyCollection<int> visibleSlotIds)
    {
        foreach (var slot in _slots)
        {
            if (!visibleSlotIds.Contains(slot.SlotId) &&
                !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            {
                _ = ClearSlotSafelyAsync(slot);
            }
        }
    }

    private static async Task ClearSlotSafelyAsync(StreamSlotView slot)
    {
        try
        {
            await slot.ClearAsync();
        }
        catch
        {
            // 슬롯 정리 실패는 사용자 흐름을 막지 않는다.
        }
    }

    private async Task ApplySelectedLayoutAsync(LayoutPreset layout, bool clearHiddenSlots)
    {
        _selectedLayout = layout;
        RefreshLayoutSelector();
        // 숨은 슬롯을 기다려 정리할 때는 ApplyLayout의 fire-and-forget 정리를 중복 실행하지 않는다.
        ApplyLayout(layout, stopHiddenPlayback: !clearHiddenSlots);
        EnsureSelectedSlotVisible(layout);

        if (clearHiddenSlots)
        {
            await ClearHiddenNonBlankSlotsAsync(layout);
        }
    }

    private void EditLayoutsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_layoutTransitionCoordinator.IsRunning || _restore is { Finished: false }) return;
        var currentLayout = _selectedLayout;
        var dialog = new LayoutEditorDialog(
            _layoutPresetService,
            _customLayouts,
            currentLayout)
        {
            Owner = this
        };

        dialog.ShowDialog();

        if (!dialog.HasCustomLayoutChanges)
        {
            return;
        }

        // "저장 후 적용"으로 닫혔으면 해당 레이아웃을 바로 적용하고, 그 외에는 목록만 갱신한다.
        LoadLayouts(dialog.AppliedLayoutId ?? currentLayout?.Id);
        StatusTextBlock.Text = dialog.AppliedLayoutId is not null
            ? "사용자 지정 레이아웃을 적용했습니다."
            : "사용자 지정 레이아웃 목록을 갱신했습니다.";
    }

    private void ShortcutSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutSettingsDialog(_shortcutSettings)
        {
            Owner = this
        };

        // 키를 캡처할 때마다 즉시 적용·저장한다(다이얼로그는 변경만 통지).
        dialog.ShortcutsChanged += ApplyShortcutSettings;
        dialog.ShowDialog();
    }

    private async void BrowserDataButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBrowserDataClearInProgress)
        {
            return;
        }

        var groupOptions = CreateBrowserDataGroupOptions(_profileService);
        var initialGroupId = _selectedSlot?.ProfileGroupId ??
            GetVisibleSlotViews().FirstOrDefault()?.ProfileGroupId ??
            _profileService.ExplorerGroup.Id;
        var dialog = new BrowserDataResetDialog(groupOptions, initialGroupId)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var selectedGroup = dialog.SelectedGroup;
        var options = dialog.Options;
        _isBrowserDataClearInProgress = true;
        BrowserDataMenuItem.IsEnabled = false;
        CacheCleanupMenuItem.IsEnabled = false;
        var dataCleared = false;
        try
        {
            StatusTextBlock.Text = $"{selectedGroup.DisplayName} 브라우저 데이터를 초기화하는 중입니다...";
            var environment = await _profileService.GetEnvironmentAsync(selectedGroup.Group);
            await _webViewBrowsingDataService.ClearAsync(environment, options);
            dataCleared = true;

            var (reloadedCount, reloadFailureCount) = await ReloadBrowserGroupAfterDataClearAsync(selectedGroup.Group);
            var reloadSummary = reloadFailureCount == 0
                ? $"관련 화면 {reloadedCount}개를 다시 불러왔습니다."
                : $"화면 {reloadedCount}개를 다시 불러왔고 {reloadFailureCount}개는 새로고침에 실패했습니다.";
            StatusTextBlock.Text = $"{selectedGroup.DisplayName} 브라우저 데이터 초기화 완료. {reloadSummary}";
            UpdateDiagnostics();

            var loginNotice = options.ClearSiteData
                ? "쿠키 및 사이트 데이터가 삭제되어 이 그룹의 로그인은 풀릴 수 있습니다."
                : "사이트 로그인 정보는 삭제하지 않았습니다.";
            DarkMessageDialog.Show(
                this,
                $"{selectedGroup.DisplayName}의 선택한 브라우저 데이터를 초기화했습니다.\n\n" +
                $"{loginNotice}\n{reloadSummary}\n\n" +
                "레이아웃, 프리셋, 단축키 설정은 변경하지 않았습니다.",
                "브라우저 데이터 초기화 완료",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var action = dataCleared
                ? "브라우저 데이터는 초기화했지만 관련 화면을 다시 불러오지 못했습니다."
                : "브라우저 데이터를 초기화하지 못했습니다.";
            StatusTextBlock.Text = $"{selectedGroup.DisplayName}: {action} {ex.Message}";
            Trace.WriteLine(
                $"[{DateTimeOffset.Now:O}] Browser data clear failed: Group={selectedGroup.Group.Id}, " +
                $"DataCleared={dataCleared}, Error={ex}");
            DarkMessageDialog.Show(
                this,
                $"{action}\n\n{ex.Message}",
                "브라우저 데이터 초기화 오류",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            CacheCleanupMenuItem.IsEnabled = true;
            BrowserDataMenuItem.IsEnabled = true;
            _isBrowserDataClearInProgress = false;
        }
    }

    private async void CacheCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBrowserDataClearInProgress)
        {
            return;
        }

        _isBrowserDataClearInProgress = true;
        BrowserDataMenuItem.IsEnabled = false;
        CacheCleanupMenuItem.IsEnabled = false;
        try
        {
            var groupOptions = CreateBrowserDataGroupOptions(_profileService);
            StatusTextBlock.Text = "브라우저 캐시 용량을 확인하는 중입니다...";
            var usageBefore = await MeasureBrowserCacheUsageAsync(groupOptions);
            var totalBefore = usageBefore.Sum(usage => usage.Bytes);
            var groupsToClean = usageBefore.Where(usage => usage.Bytes > 0).ToArray();
            if (groupsToClean.Length == 0)
            {
                StatusTextBlock.Text = "정리할 브라우저 캐시가 없습니다.";
                DarkMessageDialog.Show(
                    this,
                    "정리할 브라우저 캐시가 없습니다.",
                    "캐시 정리",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var breakdown = string.Join(
                "\n",
                groupsToClean.Select(usage =>
                    $"  {usage.Option.DisplayName}: {BrowserCacheUsageService.FormatSize(usage.Bytes)}"));
            var confirm = DarkMessageDialog.Show(
                this,
                $"브라우저 캐시 {BrowserCacheUsageService.FormatSize(totalBefore)}를 정리할까요?\n\n" +
                $"{breakdown}\n\n" +
                "로그인 정보와 레이아웃, 프리셋, 단축키 설정은 그대로 유지됩니다.",
                "캐시 정리",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
            {
                StatusTextBlock.Text = "캐시 정리를 취소했습니다.";
                return;
            }

            var cacheOnly = new BrowserDataClearOptions(ClearSiteData: false, ClearCache: true);
            var failures = new List<string>();
            foreach (var usage in groupsToClean)
            {
                StatusTextBlock.Text = $"{usage.Option.DisplayName} 캐시를 정리하는 중입니다...";
                try
                {
                    var environment = await _profileService.GetEnvironmentAsync(usage.Option.Group);
                    await _webViewBrowsingDataService.ClearAsync(environment, cacheOnly);
                }
                catch (Exception ex)
                {
                    // 한 그룹이 실패해도 나머지 그룹은 계속 정리한다.
                    failures.Add($"{usage.Option.DisplayName}: {ex.Message}");
                    Trace.WriteLine(
                        $"[{DateTimeOffset.Now:O}] Browser cache cleanup failed: Group={usage.Option.Group.Id}, Error={ex}");
                }
            }

            var usageAfter = await MeasureBrowserCacheUsageAsync(groupOptions);
            var totalAfter = usageAfter.Sum(usage => usage.Bytes);
            var freed = Math.Max(0, totalBefore - totalAfter);
            var summary =
                $"브라우저 캐시 {BrowserCacheUsageService.FormatSize(freed)}를 정리했습니다. " +
                $"(남은 캐시 {BrowserCacheUsageService.FormatSize(totalAfter)})";
            StatusTextBlock.Text = summary;
            UpdateDiagnostics();

            if (failures.Count == 0)
            {
                DarkMessageDialog.Show(
                    this,
                    $"{summary}\n\n재생 중인 화면이 사용하는 캐시는 바로 다시 채워질 수 있습니다.",
                    "캐시 정리 완료",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                DarkMessageDialog.Show(
                    this,
                    $"{summary}\n\n일부 그룹은 정리하지 못했습니다.\n{string.Join("\n", failures)}",
                    "캐시 정리 오류",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"캐시를 정리하지 못했습니다. {ex.Message}";
            Trace.WriteLine($"[{DateTimeOffset.Now:O}] Browser cache cleanup failed: Error={ex}");
            DarkMessageDialog.Show(
                this,
                $"캐시를 정리하지 못했습니다.\n\n{ex.Message}",
                "캐시 정리 오류",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            CacheCleanupMenuItem.IsEnabled = true;
            BrowserDataMenuItem.IsEnabled = true;
            _isBrowserDataClearInProgress = false;
        }
    }

    private Task<(BrowserDataGroupOption Option, long Bytes)[]> MeasureBrowserCacheUsageAsync(
        IReadOnlyList<BrowserDataGroupOption> groupOptions)
    {
        // 캐시 파일이 수천 개라 UI 스레드를 막지 않도록 백그라운드에서 센다.
        return Task.Run(() => groupOptions
            .Select(option => (Option: option, Bytes: _browserCacheUsageService.GetCacheSizeBytes(option.Group)))
            .ToArray());
    }

    internal static IReadOnlyList<BrowserDataGroupOption> CreateBrowserDataGroupOptions(WebViewProfileService profiles)
    {
        var options = new List<BrowserDataGroupOption>
        {
            new(profiles.ExplorerGroup, "탐색 패널")
        };
        var slotsByGroup = Enumerable.Range(1, SlotProfileGroupMapping.MaxSlotCount)
            .GroupBy(profiles.GetGroupForSlot);
        foreach (var slots in slotsByGroup)
        {
            options.Add(new BrowserDataGroupOption(
                slots.Key,
                $"그룹 {slots.Key.Id} ({slots.First()}~{slots.Last()}번 화면)"));
        }

        return options;
    }

    private async Task<(int ReloadedCount, int FailureCount)> ReloadBrowserGroupAfterDataClearAsync(ProfileGroup group)
    {
        if (group.Id.Equals(_profileService.ExplorerGroup.Id, StringComparison.OrdinalIgnoreCase))
        {
            if (_explorerPanel is null || !_explorerPanel.IsBrowserInitialized)
            {
                return (0, 0);
            }

            await _explorerPanel.ReloadAsync();
            return (1, 0);
        }

        var reloadedCount = 0;
        var failureCount = 0;
        foreach (var slot in _slots
                     .Where(slot => slot.ProfileGroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase))
                     .Where(slot => slot.IsBrowserInitialized)
                     .Where(slot => !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(slot => slot.SlotId))
        {
            try
            {
                await slot.ReloadAsync();
                reloadedCount++;
            }
            catch (Exception ex)
            {
                failureCount++;
                Trace.WriteLine(
                    $"[{DateTimeOffset.Now:O}] Browser data clear reload failed: " +
                    $"Group={group.Id}, Slot={slot.SlotId}, Error={ex}");
            }
        }

        return (reloadedCount, failureCount);
    }

    private void HighlightMenu_Click(object sender, RoutedEventArgs e) => MarkRecordingHighlight();

    private void MarkRecordingHighlight() =>
        StatusTextBlock.Text = _recordingWindow?.MarkHighlight() ?? "현재 녹화 중인 파일이 없습니다.";

    private void RecordingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_restartPending || _closed) return;
        if (_recordingWindow is not null)
        {
            if (_recordingWindow.WindowState == WindowState.Minimized)
            {
                _recordingWindow.WindowState = WindowState.Normal;
            }

            _recordingWindow.Activate();
            return;
        }

        var suggestedUrl = _selectedSlot is not null &&
            SoopRecordingService.IsSupportedSoopUrl(_selectedSlot.CurrentUrl)
            ? _selectedSlot.CurrentUrl
            : null;
        var window = new RecordingWindow(suggestedUrl)
        {
            Owner = this,
            ExplorerStream = new ExplorerLiveStream(_profileService, new WindowInteropHelper(this).Handle).ResolveAsync
        };
        _recordingWindow = window;
        window.SetHighlightKey(_shortcutSettings.HighlightKey);
        window.SummaryChanged += (summary, lowSpace) =>
        {
            RecordingButton.Content = $"● 녹화 {summary.Active}" +
                (summary.Problems > 0 ? $" · 주의 {summary.Problems}" : "") +
                (lowSpace ? " · 공간 부족" : "");
            RecordingButton.ToolTip = summary.Text + (lowSpace ? " · 저장 공간 부족" : "");
        };
        window.Closed += (_, _) =>
        {
            _recordingWindow = null;
            RecordingButton.Content = "● 녹화";
            RecordingButton.ToolTip = "SOOP 방송 주소로 녹화";
        };
        window.Show();
    }

    private void ApplyShortcutSettings(ShortcutSettings settings)
    {
        _shortcutSettings = settings;
        HighlightMenu.InputGestureText = settings.HighlightKey.Name;
        _recordingWindow?.SetHighlightKey(settings.HighlightKey);
        UpdateStreamMenuGestures();
        RefreshFocus();
        UpdateSyncManageTooltip();
        ApplyShortcutLabelsToSlots();
        RefreshSyncUi();
        UpdateExplorerToggleTooltip();
        UpdateMuteAllTooltip();

        // 진행 중이던 모드 오버레이는 새 매핑과 어긋날 수 있으니 모두 닫는다.
        SetRemoveModeActive(false);
        SetSwapModeActive(false);

        QueueAppStateSave();

        StatusTextBlock.Text = "단축키 설정을 적용했습니다. " +
            $"제거 {_shortcutSettings.RemoveKey.Name} · " +
            $"교체 {_shortcutSettings.SwapKey.Name} · " +
            $"전환 {_shortcutSettings.SwitchKey.Name} · " +
            $"탐색 {_shortcutSettings.ToggleExplorerKey.Name} · " +
            $"전체 볼륨 0% {_shortcutSettings.MuteAllKey.Name} · 싱크 {_shortcutSettings.SyncModeKey.Name} · 집중 보기 {_shortcutSettings.FocusKey.Name} · 하이라이트 {_shortcutSettings.HighlightKey.Name}.";
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_loadedAppState?.LastSession is not null)
            {
                _activeWorkspace = _workspaces.FirstOrDefault(workspace => workspace.Id == _loadedAppState.LastWorkspaceId);
                RefreshWorkspaceComboBox();
                if (!await ApplyWorkspaceAsync(_loadedAppState.LastSession, setActiveWorkspace: false)) return;
                SelectSlotFromState(_loadedAppState.SelectedSlotId);
                StatusTextBlock.Text = $"마지막 세션을 복원했습니다. 프리셋 저장 위치 · {_presetStorageService.DataFolder}";
                return;
            }

            var lastWorkspace = _workspaces.FirstOrDefault(workspace => workspace.Id == _loadedAppState?.LastWorkspaceId);
            if (lastWorkspace is not null)
            {
                if (!await ApplyWorkspaceAsync(lastWorkspace, setActiveWorkspace: true)) return;
                SelectSlotFromState(_loadedAppState?.SelectedSlotId);
            }
        }
        finally
        {
            _isAppStateAutoSaveReady = true;
            QueueAppStateSave();
            if (!_closed) _ = StartAutomaticUpdateCheckAsync();
        }
    }

    private void ShowUpdateRestartNotice(object? sender, EventArgs e)
    {
        if (_closed || Application.Current is not App app ||
            app.UpdateNotice?.TakeMessage(AppContext.BaseDirectory) is not { } message) return;

        _isUpdateOperationInProgress = true;
        try
        {
            DarkMessageDialog.Show(this, message, "업데이트 완료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            _isUpdateOperationInProgress = false;
        }
    }

    private static UpdateService? TryCreateUpdateService(AutoUpdateState state)
    {
        try
        {
            var checker = new VelopackUpdateChecker("https://github.com/Dev-Mons/stream-orchestra");
            return new UpdateService(checker, state);
        }
        catch
        {
            return null;
        }
    }

    private DispatcherTimer CreateUpdateCheckTimer()
    {
        // 1분마다 깨어나 확인할 때가 됐는지만 본다. 실제 간격(30분)은 UpdateService가
        // 마지막 확인 시각으로 판단하므로 절전 해제나 수동 확인 뒤에도 간격이 어긋나지 않는다.
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(1)
        };
        timer.Tick += (_, _) => _ = RunAutomaticUpdateCheckAsync();
        return timer;
    }

    private async Task StartAutomaticUpdateCheckAsync()
    {
        if (_updateService is null)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _updateCancellationTokenSource.Token);
        }
        catch (OperationCanceledException)
        {
            // 시작 직후 창이 닫힌 경우.
            return;
        }

        await RunAutomaticUpdateCheckAsync();
        if (!_updateCancellationTokenSource.IsCancellationRequested)
        {
            _updateCheckTimer.Start();
        }
    }

    private async Task RunAutomaticUpdateCheckAsync()
    {
        // 수동 확인이나 안내 창이 열려 있는 동안에는 이번 차례를 건너뛴다.
        if (_updateService is null || _isUpdateOperationInProgress)
        {
            return;
        }

        _isUpdateOperationInProgress = true;
        try
        {
            var result = await _updateService.RunAutomaticCheckAsync(_updateCancellationTokenSource.Token);
            switch (result.Outcome)
            {
                case UpdateCheckOutcome.NotInstalled:
                    // 개발 빌드는 확인할 수 없으니 더 깨어날 필요가 없다.
                    _updateCheckTimer.Stop();
                    break;
                case UpdateCheckOutcome.Failed:
                    // 자동 검사 실패는 창을 띄우지 않고 원인만 기록한다.
                    TraceUpdateFailure("Automatic update check", result.Error);
                    break;
                case UpdateCheckOutcome.NoUpdate:
                case UpdateCheckOutcome.Skipped:
                    QueueAppStateSave();
                    break;
                case UpdateCheckOutcome.Available when result.Update is not null:
                    QueueAppStateSave();
                    if (_updateService.HasPromptBeenShown(result.Update.Version))
                    {
                        // 같은 버전 안내 창은 실행 중 한 번만 띄우고, 이후에는 상태줄로만 알린다.
                        StatusTextBlock.Text =
                            $"새 버전 {result.Update.Version}이(가) 있습니다. 설정 > 업데이트 확인에서 설치할 수 있습니다.";
                    }
                    else
                    {
                        await PromptForUpdateAsync(result.Update);
                    }

                    break;
            }
        }
        catch (OperationCanceledException) when (_updateCancellationTokenSource.IsCancellationRequested)
        {
            // 창이 닫히는 동안 진행 중인 검사는 조용히 취소한다.
        }
        catch (Exception ex)
        {
            // 자동 업데이트 실패는 사용자 흐름을 방해하지 않음
            TraceUpdateFailure("Automatic update check", ex);
        }
        finally
        {
            _isUpdateOperationInProgress = false;
        }
    }

    private async Task PromptForUpdateAsync(AvailableUpdate update)
    {
        if (_updateService is null)
        {
            return;
        }

        // 수동 확인으로 띄운 경우도 포함해, 이 버전은 이후 자동 확인에서 창을 다시 띄우지 않는다.
        _updateService.MarkPromptShown(update.Version);
        var releaseNotes = ReleaseNotesFormatter.ToPlainText(update.ReleaseNotes);
        var message =
            $"새 버전 {update.Version}이(가) 사용 가능합니다.\n\n" +
            (releaseNotes is null ? "" : $"변경 내역:\n{releaseNotes}\n\n") +
            "지금 업데이트하시겠습니까?\n" +
            "• 예: 다운로드 후 자동 재시작\n" +
            "• 아니오: 나중에 알림\n" +
            "• 취소: 이 버전 건너뛰기";

        var choice = DarkMessageDialog.Show(
            this,
            message,
            "StreamOrchestra 업데이트",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Information);

        if (choice == MessageBoxResult.Cancel)
        {
            _updateService.SkipVersion(update.Version);
            QueueAppStateSave();
            StatusTextBlock.Text = $"버전 {update.Version} 건너뜀.";
            return;
        }

        if (choice != MessageBoxResult.Yes)
        {
            StatusTextBlock.Text = $"업데이트 {update.Version}은(는) 나중에 설치합니다.";
            return;
        }

        try
        {
            StatusTextBlock.Text = $"업데이트 {update.Version} 다운로드 중...";
            var acquired = false;
            var restarting = false;
            try
            {
                restarting = await _updateService.DownloadAndApplyGuardedAsync(async () =>
                {
                    if (_closed || _restartPending || _closeAfterCleanup || !CanSaveSession) return false;
                    var window = _recordingWindow;
                    if (window is not null && !await window.PrepareExitAsync(this)) return false;
                    acquired = _restartPending = true;
                    if (!CanSaveSession) return false;
                    _saves.Flush(force: true);
                    return true;
                }, _updateCancellationTokenSource.Token);
                if (!restarting) StatusTextBlock.Text = "업데이트 적용을 보류했습니다.";
            }
            finally
            {
                if (acquired && !restarting)
                {
                    _restartPending = false;
                    _recordingWindow?.ReleaseExit();
                }
            }
        }
        catch (OperationCanceledException) when (_updateCancellationTokenSource.IsCancellationRequested)
        {
            // 창이 닫히는 동안 진행 중인 다운로드는 조용히 취소한다.
        }
        catch (Exception ex)
        {
            TraceUpdateFailure("Update download", ex);
            StatusTextBlock.Text = $"업데이트 다운로드에 실패했습니다: {DescribeUpdateError(ex)}";
        }
    }

    private static void TraceUpdateFailure(string operation, Exception? error)
    {
        Trace.WriteLine($"[{DateTimeOffset.Now:O}] {operation} failed: Error={error}");
    }

    private static string DescribeUpdateError(Exception? error)
    {
        // 상태줄은 한 줄이므로 예외 메시지의 첫 줄만 보여준다.
        var message = error?.Message.Split('\n', 2)[0].Trim();
        return string.IsNullOrEmpty(message) ? "알 수 없는 오류" : message;
    }

    private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateService is null)
        {
            StatusTextBlock.Text = "업데이트 검사 기능을 사용할 수 없습니다.";
            return;
        }

        if (_isUpdateOperationInProgress)
        {
            StatusTextBlock.Text = "업데이트 확인 또는 다운로드가 이미 진행 중입니다.";
            return;
        }

        _isUpdateOperationInProgress = true;
        StatusTextBlock.Text = "업데이트 확인 중...";
        try
        {
            var result = await _updateService.RunManualCheckAsync(_updateCancellationTokenSource.Token);
            QueueAppStateSave();
            switch (result.Outcome)
            {
                case UpdateCheckOutcome.Available when result.Update is not null:
                    await PromptForUpdateAsync(result.Update);
                    break;
                case UpdateCheckOutcome.Skipped when result.Update is not null:
                    await PromptForUpdateAsync(result.Update);
                    break;
                case UpdateCheckOutcome.NoUpdate:
                    StatusTextBlock.Text = "이미 최신 버전입니다.";
                    break;
                case UpdateCheckOutcome.NotInstalled:
                    StatusTextBlock.Text = "개발 빌드로 실행 중이라 업데이트를 확인할 수 없습니다. 배포된 포터블 버전에서 확인해 주세요.";
                    break;
                case UpdateCheckOutcome.Failed:
                    TraceUpdateFailure("Manual update check", result.Error);
                    StatusTextBlock.Text = $"업데이트 확인에 실패했습니다: {DescribeUpdateError(result.Error)}";
                    break;
                case UpdateCheckOutcome.Disabled:
                    StatusTextBlock.Text = "자동 업데이트가 비활성화되어 있습니다.";
                    break;
            }
        }
        catch (Exception ex)
        {
            TraceUpdateFailure("Manual update check", ex);
            StatusTextBlock.Text = $"업데이트 확인 중 오류가 발생했습니다: {DescribeUpdateError(ex)}";
        }
        finally
        {
            _isUpdateOperationInProgress = false;
        }
    }

    private void ToggleExplorerButton_Click(object sender, RoutedEventArgs e)
    {
        SetExplorerPanelVisible(!_isExplorerPanelVisible);
        StatusTextBlock.Text = _isExplorerPanelVisible ? "탐색 패널을 표시했습니다." : "탐색 패널을 숨겼습니다.";
    }

    private void LayoutPickerButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleDirectLayoutPicker();
    }

    private void UpdateLayoutPickerButton()
    {
        if (_selectedLayout is not { } layout)
        {
            LayoutPickerButton.Content = "레이아웃 선택";
            LayoutPickerButton.ToolTip = "빠른 시작에서 화면 구성을 선택하세요.";
            LayoutPickerButton.IsEnabled = false;
            return;
        }

        LayoutPickerButton.Content = $"{layout.Slots.Count}화면 · {layout.Name}";
        LayoutPickerButton.ToolTip = "원하는 화면 수와 레이아웃을 바로 선택";
        LayoutPickerButton.IsEnabled = !_layoutTransitionCoordinator.IsRunning;
    }

    private async void SlotView_StreamUrlDropRequested(StreamSlotView targetSlot, string url, string? streamName)
    {
        await LoadDroppedStreamIntoSlotAsync(targetSlot, url, streamName);
    }

    private void SlotView_SlotSwapRequested(StreamSlotView targetSlot, int sourceSlotId)
    {
        if (_slots.FirstOrDefault(slot => slot.SlotId == sourceSlotId) is not { } sourceSlot ||
            ReferenceEquals(sourceSlot, targetSlot))
        {
            return;
        }

        _ = SwapSlotStreamsAsync(sourceSlot, targetSlot);
    }

    // 슬롯을 앱 창 밖에 놓으면 그 방송을 크롬(없으면 기본 브라우저)으로 연다.
    // 크롬이면 새 창을 놓은 곳의 모니터로 옮겨 최대화한다.
    private void SlotView_DroppedOutsideApp(StreamSlotView slot)
    {
        var dropMonitor = ChromeWindowPlacementWatcher.CaptureMonitorUnderCursor();
        var browsers = new ExternalBrowserDiscoveryService(_presetStorageService.DataFolder).Discover();
        var plan = _slotExternalBrowserService.CreatePlan(slot.CreateRuntimeState(), browsers);
        if (!plan.CanOpen)
        {
            StatusTextBlock.Text = plan.StatusMessage;
            return;
        }

        // 이전 드롭의 감시가 남아 있으면 이번 창과 섞이지 않게 먼저 끝낸다.
        _chromeWindowPlacementWatcher?.Dispose();
        _chromeWindowPlacementWatcher = plan.UsesChrome
            ? ChromeWindowPlacementWatcher.Start(plan.StartInfo!.FileName, dropMonitor, ChromeWindowPlacementWatcher.DefaultTimeout)
            : null;

        try
        {
            Process.Start(plan.StartInfo!)?.Dispose();
            StatusTextBlock.Text = plan.StatusMessage;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _chromeWindowPlacementWatcher?.Dispose();
            Trace.WriteLine($"[ExternalBrowser] Slot {slot.SlotId} open failed: {ex}");
            StatusTextBlock.Text = $"{slot.SlotId}번 화면에서 브라우저를 열지 못했습니다. {ex.Message}";
        }
    }

    // 슬롯 제거 버튼 클릭 → 삭제 예정 상태를 토글하고, 남은 슬롯 수에 맞는 레이아웃 카드를 갱신한다.
    private void SlotView_RemoveSlotRequested(StreamSlotView slot)
    {
        ToggleRemoveScreen(slot);
    }

    private void SlotView_SoopPlaybackLimitDetected(StreamSlotView slot)
    {
        _ = RecoverSoopProfileGroupAsync(slot);
    }

    private void SlotView_RecoveryStatusChanged(StreamSlotView slot, string message)
    {
        StatusTextBlock.Text = message;
        UpdateDiagnostics();
    }

    private void ToggleRemoveScreen(StreamSlotView slot)
    {
        if (_layoutTransitionCoordinator.IsRunning || _selectedLayout is not { } layout)
        {
            return;
        }

        var visibleSlotIds = layout.Slots
            .Select(visibleSlot => visibleSlot.SlotId)
            .OrderBy(slotId => slotId)
            .ToArray();
        if (!visibleSlotIds.Contains(slot.SlotId))
        {
            return;
        }

        if (!_slotRemovalSelectionService.ToggleSlot(slot.SlotId, visibleSlotIds.Length))
        {
            StatusTextBlock.Text = "마지막 한 화면은 제거할 수 없습니다.";
            return;
        }

        UpdateRemoveSlotButtons(isActive: true, visibleSlotIds.ToHashSet());
        UpdateRemovalLayoutCards(visibleSlotIds);
    }

    // 제거 모드(Ctrl 홀드): 보이는 모든 슬롯 위에 제거 버튼을 표시한다.
    // 마지막 한 화면이면 버튼을 띄우지 않고 안내만 한다.
    private void SetRemoveModeActive(bool isActive)
    {
        if (isActive)
        {
            ExitSyncMode();
        }

        if (!isActive)
        {
            ClearRemoveSelection(hideCards: true);
            return;
        }

        var visibleSlotIds = _selectedLayout is { } layout
            ? layout.Slots.Select(s => s.SlotId).ToHashSet()
            : [];

        if (visibleSlotIds.Count <= 1)
        {
            StatusTextBlock.Text = "마지막 한 화면은 제거할 수 없습니다.";
            ClearRemoveSelection(hideCards: true);
            return;
        }

        _removing = true;
        UpdateRemoveSlotButtons(isActive: true, visibleSlotIds);
    }

    private void UpdateRemoveSlotButtons(bool isActive, HashSet<int> visibleSlotIds)
    {
        foreach (var slot in _slots)
        {
            slot.SetRemoveModeActive(
                isActive && visibleSlotIds.Contains(slot.SlotId),
                _slotRemovalSelectionService.IsSelected(slot.SlotId));
        }
    }

    private void ClearRemoveSelection(bool hideCards)
    {
        _removing = false;
        _slotRemovalSelectionService.Clear();

        foreach (var slot in _slots)
        {
            slot.SetRemoveModeActive(false);
        }

        if (hideCards && _layoutCardMode == LayoutCardMode.Remove)
        {
            _layoutCardPresenter.Hide();
            _layoutCardMode = LayoutCardMode.Add;
        }
    }

    private void UpdateRemovalLayoutCards(IReadOnlyCollection<int> visibleSlotIds)
    {
        var removalSlotIds = _slotRemovalSelectionService.GetSelectedSlotIds();
        if (removalSlotIds.Count == 0)
        {
            if (_layoutCardMode == LayoutCardMode.Remove)
            {
                _layoutCardPresenter.Hide();
                _layoutCardMode = LayoutCardMode.Add;
            }

            StatusTextBlock.Text = "제거할 화면을 선택하세요.";
            return;
        }

        var targetSlotCount = _slotRemovalSelectionService.GetTargetSlotCount(visibleSlotIds.Count);
        var candidates = _layoutTemplateCandidateService.GetTemplatesForSlotCountOrTemporary(_layouts, targetSlotCount);
        var removalLabel = string.Join(", ", removalSlotIds.Select(slotId => $"{slotId}번"));

        _layoutCardMode = LayoutCardMode.Remove;
        _layoutCardPresenter.Show(candidates, SlotsGrid, LayoutCardMode.Remove);
        StatusTextBlock.Text = candidates.Count > 0
            ? $"{removalLabel} 화면 제거 예정 · {targetSlotCount}화면 레이아웃 카드를 선택하세요."
            : $"{removalLabel} 화면 제거 예정 · {targetSlotCount}화면 레이아웃이 없습니다.";
    }

    // 교체 모드(왼쪽 Shift 홀드): 보이는 모든 슬롯 위에 드래그용 오버레이를 표시한다.
    private void SetSwapModeActive(bool isActive)
    {
        if (isActive)
        {
            ExitSyncMode();
        }

        // 레이아웃 카드 오버레이가 떠 있는 동안에는 교체 모드를 켜지 않는다.
        if (isActive && _layoutCardPresenter.IsOpen)
        {
            return;
        }

        var visibleSlotIds = _selectedLayout is { } layout
            ? layout.Slots.Select(s => s.SlotId).ToHashSet()
            : [];

        foreach (var slot in _slots)
        {
            slot.SetSwapModeActive(isActive && visibleSlotIds.Contains(slot.SlotId));
        }

        if (isActive && visibleSlotIds.Count > 0)
        {
            _swapModeKeyboardPollTimer.Start();
        }
        else
        {
            _swapModeKeyboardPollTimer.Stop();
        }
    }

    private void ReconcileSwapModeWithKeyboardState()
    {
        // 교체 모드에 매핑된 키가 물리적으로 떼졌으면 오버레이를 닫는다(드래그 중 KeyUp이 들어오지 않는 경우 대비).
        if (!IsKeyPhysicallyDown(_shortcutSettings.SwapKey.VirtualKey))
        {
            SetSwapModeActive(false);
        }
    }

    private DispatcherTimer CreateSwapModeKeyboardPollTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        timer.Tick += (_, _) => ReconcileSwapModeWithKeyboardState();
        return timer;
    }

    private static bool IsKeyPhysicallyDown(int virtualKey)
    {
        return virtualKey != 0 && (GetAsyncKeyState(virtualKey) & KeyPressedMask) != 0;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    // 선택된 템플릿으로 전환하면서, 제거 대상을 뺀 생존 채널을 새 템플릿 슬롯에 순서대로 다시 채운다(compaction).
    private async Task ApplyRemovalAsync(IReadOnlyCollection<int> removalSlotIds, LayoutPreset template)
    {
        if (_selectedLayout is not { } currentLayout)
        {
            return;
        }

        var visibleSlotIds = currentLayout.Slots
            .Select(visibleSlot => visibleSlot.SlotId)
            .OrderBy(slotId => slotId)
            .ToArray();
        if (visibleSlotIds.Length <= 1 || removalSlotIds.Count >= visibleSlotIds.Length)
        {
            StatusTextBlock.Text = "마지막 한 화면은 제거할 수 없습니다.";
            return;
        }

        var survivors = visibleSlotIds
            .Where(slotId => !removalSlotIds.Contains(slotId))
            .ToArray();
        RememberLayout(currentLayout);

        // RemoveSlotRequested only toggles a pending selection. Commit it after the layout is chosen.
        await RemoveSyncMembersAsync(removalSlotIds);
        await RefillTemplateSlotsAsync(template, survivors);

        StatusTextBlock.Text = $"화면 {removalSlotIds.Count}개를 제거하고 '{template.Name}' 레이아웃으로 전환했습니다.";
        UpdateDiagnostics();
    }

    // 직접 선택한 임의 크기의 레이아웃으로 전환한다. 축소 시 선택 방송을 우선 보존한다.
    private async Task ApplyDirectLayoutAsync(LayoutPreset template)
    {
        if (_selectedLayout is not { } currentLayout)
        {
            return;
        }

        if (currentLayout.Id.Equals(template.Id, StringComparison.OrdinalIgnoreCase))
        {
            StatusTextBlock.Text = $"이미 '{template.Name}' 레이아웃입니다.";
            return;
        }

        var currentSlots = currentLayout.Slots
            .Select(layoutSlot => _slots.First(candidate => candidate.SlotId == layoutSlot.SlotId))
            .Select(slot => slot.CreateRuntimeState())
            .ToArray();
        var plan = _layoutTransitionPlanner.CreatePlan(
            currentLayout,
            template,
            currentSlots,
            _selectedSlot?.SlotId);

        if (template.Slots.Count < currentLayout.Slots.Count)
        {
            RememberLayout(currentLayout);
            await RemoveSyncMembersAsync(plan.ClosedSourceSlotIds);
        }
        else SetUndo(null);
        await ApplyLayoutTransitionPlanAsync(plan);

        StatusTextBlock.Text = plan.ClosedStreamCount > 0
            ? $"'{template.Name}' 레이아웃으로 바로 전환했습니다. 방송 {plan.ClosedStreamCount}개를 종료했습니다."
            : $"'{template.Name}' 레이아웃으로 바로 전환했습니다. 방송 {plan.RetainedStreamCount}개를 유지했습니다.";
        UpdateDiagnostics();
    }

    private async Task ApplyLayoutTransitionPlanAsync(LayoutTransitionPlan plan)
    {
        var sources = plan.Assignments.ToDictionary(a => a.TargetSlotId, a => a.SourceSlotId);
        var used = sources.Values.OfType<int>().ToHashSet();
        var available = new Queue<int>(plan.TargetLayout.Slots.Select(s => s.SlotId).Concat(Enumerable.Range(1, 16)).Except(used));
        var ids = plan.TargetLayout.Slots.Select(s => sources[s.SlotId] ?? available.Dequeue()).ToArray();
        var bound = RuntimeLayout.Bind(plan.TargetLayout, ids);
        await ApplySelectedLayoutAsync(bound, clearHiddenSlots: true);
        SelectSlotFromState(plan.PreferredSourceSlotId ?? _selectedSlot?.SlotId);
    }

    private Task RefillTemplateSlotsAsync(LayoutPreset template, IReadOnlyList<int> survivors) =>
        ApplySelectedLayoutAsync(RuntimeLayout.Bind(template, survivors), clearHiddenSlots: true);

    private void ShowLayoutCards()
    {
        ClearRemoveSelection(hideCards: false);
        _layoutCardMode = LayoutCardMode.Add;
        var currentVisibleSlotCount = _selectedLayout?.Slots.Count ?? GetVisibleSlotViews().Count();
        var candidates = _layoutTemplateCandidateService.GetTemplatesForSlotCountOrTemporary(_layouts, currentVisibleSlotCount + 1);
        _layoutCardPresenter.Show(candidates, SlotsGrid, LayoutCardMode.Add);

        StatusTextBlock.Text = candidates.Count > 0
            ? $"{currentVisibleSlotCount + 1}화면 레이아웃 카드 {candidates.Count}개를 표시했습니다."
            : $"{currentVisibleSlotCount + 1}화면 레이아웃이 없습니다.";
    }

    // 전체 레이아웃을 화면 수별로 묶어 표시한다. 버튼과 전환 단축키가 이 경로를 함께 사용한다.
    private void ShowSwitchLayoutCards()
    {
        // 이미 카드가 떠 있으면(예: 제거 카드) 덮어쓰지 않는다.
        if (_layoutCardPresenter.IsOpen)
        {
            return;
        }

        ClearRemoveSelection(hideCards: false);
        SetRemoveModeActive(false);
        SetSwapModeActive(false);

        if (_layouts.Count == 0)
        {
            StatusTextBlock.Text = "선택할 레이아웃이 없습니다. 설정 → 레이아웃에서 먼저 생성하세요.";
            return;
        }

        var candidates = _layoutTemplateCandidateService.GetAllTemplates(_layouts);
        var playingCount = GetVisibleNonBlankSlots().Length;
        var preferredStreamName = _selectedSlot is not null &&
                                  !_selectedSlot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase)
            ? _selectedSlot.CurrentStreamName
            : null;
        _layoutCardMode = LayoutCardMode.Switch;
        _layoutCardPresenter.Show(
            candidates,
            SlotsGrid,
            LayoutCardMode.Switch,
            _selectedLayout?.Id,
            playingCount,
            preferredStreamName);

        StatusTextBlock.Text = $"전체 레이아웃 {candidates.Count}개를 표시했습니다. 원하는 레이아웃을 바로 선택하세요.";
    }

    private void ToggleDirectLayoutPicker()
    {
        ExitSyncMode();
        if (_layoutTransitionCoordinator.IsRunning || _restore is { Finished: false })
        {
            StatusTextBlock.Text = "레이아웃 전환이 진행 중입니다.";
            return;
        }

        if (_layoutCardPresenter.IsOpen)
        {
            if (_layoutCardMode == LayoutCardMode.Switch)
            {
                HideSwitchLayoutCards();
                return;
            }

            // 추가/제거 후보가 떠 있어도 명시적인 직접 선택 요청이 우선한다.
            _layoutCardPresenter.Hide();
            ClearRemoveSelection(hideCards: false);
            _layoutCardMode = LayoutCardMode.Add;
        }

        ShowSwitchLayoutCards();
    }

    private void HideSwitchLayoutCards()
    {
        _layoutCardPresenter.Hide();
        _layoutCardMode = LayoutCardMode.Add;
    }

    private void HideLayoutCards()
    {
        // 제거/전환 카드는 카드를 눌러야만 닫힌다. 드래그 종료(추가 모드)에서만 자동으로 닫는다.
        if (_layoutCardMode is LayoutCardMode.Remove or LayoutCardMode.Switch)
        {
            return;
        }

        _layoutCardPresenter.Hide();
    }

    private async void LayoutCardPresenter_CardChosen(LayoutPreset? template, IDataObject? data)
    {
        var mode = _layoutCardMode;
        var removalSlotIds = _slotRemovalSelectionService.GetSelectedSlotIds();

        _layoutCardPresenter.Hide();
        if (mode == LayoutCardMode.Remove)
        {
            ClearRemoveSelection(hideCards: false);
        }

        _layoutCardMode = LayoutCardMode.Add;

        // "아무것도 안 함"(취소) 카드.
        if (template is null)
        {
            StatusTextBlock.Text = "레이아웃을 변경하지 않았습니다.";
            return;
        }

        if (mode == LayoutCardMode.Remove)
        {
            if (removalSlotIds.Count > 0)
            {
                await RunLayoutTransitionAsync(() => ApplyRemovalAsync(removalSlotIds, template));
            }

            return;
        }

        if (mode == LayoutCardMode.Switch)
        {
            await RunLayoutTransitionAsync(() => ApplyDirectLayoutAsync(template));
            return;
        }

        string? url = null;
        string? streamName = null;
        if (data is not null)
        {
            StreamDropDataReader.TryGetDroppedStream(data, _streamNavigationService, out url, out streamName);
        }

        await RunLayoutTransitionAsync(() => ApplyTemplateFromCardAsync(template, url, streamName));
    }

    private async Task RunLayoutTransitionAsync(Func<Task> transition)
    {
        if (_layoutTransitionCoordinator.IsRunning || _restore is { Finished: false })
        {
            StatusTextBlock.Text = "레이아웃 전환이 이미 진행 중입니다.";
            return;
        }

        try
        {
            var started = await _layoutTransitionCoordinator.TryRunAsync(async () =>
            {
                UpdateLayoutPickerButton();
                await transition();
            });
            if (!started)
            {
                StatusTextBlock.Text = "레이아웃 전환이 이미 진행 중입니다.";
            }
        }
        catch (Exception exception)
        {
            StatusTextBlock.Text = $"레이아웃 전환에 실패했습니다: {exception.Message}";
        }
        finally
        {
            UpdateLayoutPickerButton();
        }
    }

    private async Task ApplyTemplateFromCardAsync(LayoutPreset template, string? url, string? streamName)
    {
        var previousSlotIds = _selectedLayout?.Slots.Select(slot => slot.SlotId).ToHashSet() ?? [];
        SetUndo(null);
        if (!previousSlotIds.IsSubsetOf(template.Slots.Select(s => s.SlotId)))
        {
            var extra = Enumerable.Range(1, 16).First(i => !previousSlotIds.Contains(i));
            template = RuntimeLayout.Bind(template, [.. previousSlotIds.Order(), extra]);
        }
        var targetSlotId = url is null ? null : ResolveDropTargetSlotId(template, previousSlotIds);

        await ApplySelectedLayoutAsync(template, clearHiddenSlots: true);

        if (url is not null && targetSlotId is int slotId &&
            _slots.FirstOrDefault(slot => slot.SlotId == slotId) is { } targetSlot)
        {
            await LoadDroppedStreamIntoSlotAsync(targetSlot, url, streamName);
            StatusTextBlock.Text =
                $"'{template.Name}' 레이아웃으로 전환하고 " +
                $"{slotId}번 화면에 방송을 배치했습니다. ({(string.IsNullOrWhiteSpace(streamName) ? url : streamName)})";
            return;
        }

        StatusTextBlock.Text = $"'{template.Name}' 레이아웃으로 전환했습니다.";
    }

    private int? ResolveDropTargetSlotId(LayoutPreset template, HashSet<int> previousSlotIds)
    {
        var templateSlotIds = template.Slots
            .Select(slot => slot.SlotId)
            .OrderBy(slotId => slotId)
            .ToArray();
        if (templateSlotIds.Length == 0)
        {
            return null;
        }

        // 1순위: 이전 레이아웃에 없던 새 슬롯(그로우 케이스에서 새로 추가된 화면)
        var newSlotId = templateSlotIds.FirstOrDefault(slotId => !previousSlotIds.Contains(slotId));
        if (newSlotId > 0)
        {
            return newSlotId;
        }

        // 2순위: 현재 비어 있는 슬롯
        var blankSlotId = templateSlotIds.FirstOrDefault(slotId =>
            _slots.FirstOrDefault(slot => slot.SlotId == slotId) is { } slot &&
            slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase));
        if (blankSlotId > 0)
        {
            return blankSlotId;
        }

        // 3순위: 마지막 슬롯
        return templateSlotIds[^1];
    }

    private void SlotsGrid_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = IsSupportedDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void SlotsGrid_Drop(object sender, DragEventArgs e)
    {
        var position = e.GetPosition(SlotsGrid);
        if (!TryGetDropTargetSlot(position, out var targetSlot) || targetSlot is null)
        {
            StatusTextBlock.Text = "방송을 재생할 화면 위에 놓으세요.";
            e.Handled = true;
            return;
        }

        if (TryGetDroppedSlotId(e.Data, out var sourceSlotId) &&
            _slots.FirstOrDefault(slot => slot.SlotId == sourceSlotId) is { } sourceSlot &&
            !ReferenceEquals(sourceSlot, targetSlot))
        {
            await SwapSlotStreamsAsync(sourceSlot, targetSlot);
            e.Handled = true;
            return;
        }

        if (StreamDropDataReader.TryGetDroppedStream(e.Data, _streamNavigationService, out var url, out var streamName))
        {
            await LoadDroppedStreamIntoSlotAsync(targetSlot, url, streamName);
            e.Handled = true;
        }
    }

    private bool TryGetDropTargetSlot(Point position, out StreamSlotView? targetSlot)
    {
        targetSlot = null;
        var visibleSlots = GetVisibleSlotViews().ToArray();

        foreach (var slot in visibleSlots.Reverse())
        {
            var topLeft = slot.TranslatePoint(new Point(0, 0), SlotsGrid);
            var bounds = new Rect(topLeft, slot.RenderSize);
            if (bounds.Contains(position))
            {
                targetSlot = slot;
                return true;
            }
        }

        if (visibleSlots.Length == 1)
        {
            targetSlot = visibleSlots[0];
            return true;
        }

        return false;
    }

    private IEnumerable<StreamSlotView> GetVisibleSlotViews()
    {
        if (_selectedLayout is null)
        {
            yield break;
        }

        var slotsById = _slots.ToDictionary(slot => slot.SlotId);
        foreach (var slotId in _selectedLayout.Slots.Select(slot => slot.SlotId))
        {
            if (slotsById.TryGetValue(slotId, out var slot))
            {
                yield return slot;
            }
        }
    }

    private bool IsSupportedDrop(IDataObject data)
    {
        return TryGetDroppedSlotId(data, out _) ||
               StreamDropDataReader.TryGetDroppedStream(data, _streamNavigationService, out _, out _);
    }

    private static bool TryGetDroppedSlotId(IDataObject data, out int slotId)
    {
        slotId = 0;
        if (!data.GetDataPresent(StreamDragDataFormats.SlotId))
        {
            return false;
        }

        var value = data.GetData(StreamDragDataFormats.SlotId)?.ToString();
        return int.TryParse(value, out slotId) &&
               slotId is >= 1 and <= PlaybackTestPlanService.MaxSlotCount;
    }

    private async Task SwapSlotStreamsAsync(StreamSlotView sourceSlot, StreamSlotView targetSlot)
    {
        var result = _slotSwapService.SwapStreams(sourceSlot.CreateRuntimeState(), targetSlot.CreateRuntimeState());
        await NavigateSlotAsync(sourceSlot, result.SourceSlot.StreamUrl, result.SourceSlot.StreamName);
        await NavigateSlotAsync(targetSlot, result.TargetSlot.StreamUrl, result.TargetSlot.StreamName);
        SelectSlot(targetSlot);
        StatusTextBlock.Text = result.SourceSlot.StreamUrl == "about:blank"
            ? $"{sourceSlot.SlotId}번 방송을 {targetSlot.SlotId}번 화면으로 옮겼습니다."
            : $"{sourceSlot.SlotId}번과 {targetSlot.SlotId}번 방송의 위치를 서로 바꿨습니다.";
    }

    private async Task LoadDroppedStreamIntoSlotAsync(StreamSlotView targetSlot, string url, string? streamName)
    {
        SelectSlot(targetSlot);
        await NavigateSlotAsync(targetSlot, url, streamName, applyMuteNew: true);

        StatusTextBlock.Text = string.IsNullOrWhiteSpace(streamName)
            ? $"{targetSlot.SlotId}번 화면에 방송을 열었습니다. ({url})"
            : $"{targetSlot.SlotId}번 화면에 방송을 열었습니다. ({streamName} · {url})";
    }




    private IReadOnlyList<LayoutPreset> ShareLayouts()
    {
        // Older workspace files can refer to a shipped layout by ID. Never add it to the live picker here.
        try
        {
            return _layouts.Concat(_layoutPresetService.LoadBuiltInLayouts())
                .DistinctBy(l => l.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or InvalidOperationException)
        {
            return _layouts;
        }
    }

    private void SharePreset_Click(object sender, RoutedEventArgs e)
    {
        var layouts = ShareLayouts();
        var sources = new List<PreparedWorkspace>();
        if (_selectedLayout != null)
            sources.Add(new(CaptureWorkspace("current", "현재 화면"), _selectedLayout));
        foreach (var workspace in _workspaces)
        {
            var layout = RuntimeLayout.ForRestore(layouts, workspace.LayoutId)
                .FirstOrDefault(l => l.Id == workspace.LayoutId);
            if (layout != null) sources.Add(new(workspace, layout));
        }
        if (sources.Count == 0)
        {
            StatusTextBlock.Text = "공유할 화면 배치를 먼저 선택하세요.";
            return;
        }
        new PresetShareDialog(_workspaces, layouts, sources) { Owner = this }.ShowDialog();
    }

    private async void ImportPreset_Click(object sender, RoutedEventArgs e)
    {
        if (!CanArrangeStreams()) return;
        var dialog = new PresetShareDialog(_workspaces, ShareLayouts()) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Confirmed is not { } request || _closed) return;

        await RunLayoutTransitionAsync(async () =>
        {
            var saved = PresetImportService.SaveConfirmed(request, _presetStorageService, _layoutPresetService);
            if (!_customLayouts.Any(l => l.Id == saved.Layout.Id))
                _customLayouts.Add(saved.Layout);
            _layouts = _customLayouts;
            UpsertWorkspace(saved.Workspace);
            if (_activeWorkspace?.Id == saved.Workspace.Id) _activeWorkspace = null;
            RefreshWorkspaceComboBox();
            WorkspaceComboBox.SelectedItem = saved.Workspace;
            if (dialog.ApplyNow.IsChecked == true)
            {
                if (!await ApplyWorkspaceAsync(saved.Workspace, setActiveWorkspace: true)) return;
                StatusTextBlock.Text = $"'{saved.Workspace.Name}' 프리셋을 저장하고 적용했습니다.";
            }
            else StatusTextBlock.Text = $"'{saved.Workspace.Name}' 프리셋을 저장했습니다.";
        });
    }

    private async void LoadWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_layoutTransitionCoordinator.IsRunning) return;
        if (WorkspaceComboBox.SelectedItem is not WorkspacePreset workspace)
        {
            StatusTextBlock.Text = "불러올 프리셋을 선택하세요.";
            return;
        }

        if (!await ApplyWorkspaceAsync(workspace, setActiveWorkspace: true)) return;
        StatusTextBlock.Text = $"'{workspace.Name}' 프리셋을 불러왔습니다.";
    }

    private void SaveCurrentWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeWorkspace is null)
        {
            SaveWorkspaceAs();
            return;
        }

        var updatedWorkspace = CaptureWorkspace(_activeWorkspace.Id, _activeWorkspace.Name);
        UpsertWorkspace(updatedWorkspace);
        _activeWorkspace = updatedWorkspace;
        _presetStorageService.SaveWorkspaces(_workspaces);
        RefreshWorkspaceComboBox();
        QueueAppStateSave();
        StatusTextBlock.Text = $"'{updatedWorkspace.Name}' 프리셋을 저장했습니다.";
    }

    private void SaveWorkspaceAsButton_Click(object sender, RoutedEventArgs e)
    {
        SaveWorkspaceAs();
    }

    private void MuteAllButton_Click(object sender, RoutedEventArgs e)
    {
        MuteAllSlots();
    }

    private async void RefreshPlayingScreensButton_Click(object sender, RoutedEventArgs e)
    {
        await ReloadPlayingScreensAsync();
    }

    // 단발성 동작: 모든 슬롯 볼륨을 0%로 내린다(복원 없음). 버튼과 단축키가 함께 호출한다.
    private void MuteAllSlots()
    {
        foreach (var slot in _slots)
        {
            slot.SetVolumePercentSilently(0);
        }

        if (_playback.GlobalMute)
        {
            SetPlayback(_playback with { GlobalMute = false });
        }

        ShowCenterVolumeIndicator("볼륨 0%");
        StatusTextBlock.Text = "전체 볼륨을 0%로 변경했습니다.";
    }

    private async Task ReloadPlayingScreensAsync()
    {
        var targetSlots = GetVisibleNonBlankSlots();
        if (targetSlots.Length == 0)
        {
            StatusTextBlock.Text = "강제 복구할 재생 중인 화면이 없습니다.";
            return;
        }

        var recoveredCount = 0;
        var failures = new List<string>();
        StatusTextBlock.Text = $"재생 중인 화면 {targetSlots.Length}개를 강제 복구합니다.";

        var soopGroups = targetSlots
            .Where(slot => IsSoopUrl(slot.CurrentUrl))
            .GroupBy(slot => slot.ProfileGroupId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var group in soopGroups)
        {
            var groupSlots = group.ToArray();
            if (await RecoverSoopProfileGroupAsync(groupSlots[0], bypassCooldown: true, recoveryReason: "수동 강제 복구"))
            {
                recoveredCount += groupSlots.Length;
            }
            else
            {
                failures.Add($"그룹 {group.Key}");
            }
        }

        foreach (var slot in targetSlots.Where(slot => !IsSoopUrl(slot.CurrentUrl)))
        {
            try
            {
                await slot.ReloadAsync();
                recoveredCount++;
            }
            catch (Exception ex)
            {
                failures.Add($"{slot.SlotId}번 화면 · {ex.Message}");
            }
        }

        StatusTextBlock.Text = failures.Count == 0
            ? $"재생 중인 화면 {recoveredCount}개 강제 복구를 완료했습니다."
            : $"재생 화면 강제 복구 일부 실패: {recoveredCount}/{targetSlots.Length}. {string.Join("; ", failures)}";
        UpdateDiagnostics();
    }

    // 앱 정중앙에 큰 볼륨 표시를 잠깐(1초) 띄웠다 사라지게 한다(Popup 페이드는 PopupAnimation이 처리).
    private void ShowCenterVolumeIndicator(string text)
    {
        CenterVolumeText.Text = text;

        _centerVolumeTimer ??= CreateCenterVolumeTimer();
        CenterVolumePopup.IsOpen = true;
        _centerVolumeTimer.Stop();
        _centerVolumeTimer.Start();
    }

    private DispatcherTimer CreateCenterVolumeTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            CenterVolumePopup.IsOpen = false;
        };
        return timer;
    }

    // 상태 메시지를 좌측 하단 토스트로 페이드인 후 2초 뒤 페이드아웃한다.
    private void ShowStatusToast()
    {
        if (_closed || !IsActive || WindowState == WindowState.Minimized || string.IsNullOrWhiteSpace(StatusTextBlock.Text))
        {
            CloseStatusToast();
            return;
        }

        _statusToastTimer ??= CreateStatusToastTimer();
        _statusToastTimer.Stop();

        StatusToast.IsOpen = true;
        StatusToastSurface.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));

        _statusToastTimer.Start();
    }

    private DispatcherTimer CreateStatusToastTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            HideStatusToast();
        };
        return timer;
    }

    private void HideStatusToast()
    {
        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
        fadeOut.Completed += (_, _) =>
        {
            // 페이드아웃 중 새 메시지로 다시 떠 있으면(타이머 작동 중) 숨기지 않는다.
            if (!(_statusToastTimer?.IsEnabled ?? false))
            {
                CloseStatusToast();
            }
        };
        StatusToastSurface.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private void CloseStatusToast()
    {
        _statusToastTimer?.Stop();
        StatusToast.IsOpen = false;
        StatusToastSurface.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private void RefreshStatusToastPlacement(bool opened = false)
    {
        if (!StatusToast.IsOpen || !MainContentGrid.IsVisible) return;
        var inset = StatusToast.HorizontalOffset;
        StatusToastSurface.MaxWidth = Math.Clamp(MainContentGrid.ActualWidth - 2 * inset, 0, 460);
        StatusToast.VerticalOffset = Math.Max(0, MainContentGrid.ActualHeight - StatusToastSurface.ActualHeight - inset);
        if (PresentationSource.FromVisual(StatusToastSurface) is not HwndSource source || source.Handle == IntPtr.Zero)
            return;

        if (opened)
        {
            // WPF hit testing alone doesn't pass mouse input through the layered HWND.
            const int extendedStyle = -20, wsExTransparent = 0x20;
            SetWindowLong(source.Handle, extendedStyle, GetWindowLong(source.Handle, extendedStyle) | wsExTransparent);
        }

        var point = MainContentGrid.PointToScreen(new Point(inset, StatusToast.VerticalOffset));
        const uint noSize = 0x0001, noActivate = 0x0010;
        var hwndNotTopmost = new IntPtr(-2);
        SetWindowPos(source.Handle, hwndNotTopmost, (int)Math.Round(point.X), (int)Math.Round(point.Y),
            0, 0, noSize | noActivate);
    }

    private void SelectSlot(StreamSlotView slot)
    {
        if (ReferenceEquals(_selectedSlot, slot))
        {
            return;
        }

        if (_selectedSlot is not null)
        {
            _selectedSlot.SetSelected(false);
        }

        _selectedSlot = slot;
        RefreshChat();
        _selectedSlot.SetSelected(true);
        RefreshListening();
        ScheduleQuality();
        if (_focusedView) RefreshFocus();
        StatusTextBlock.Text = $"{slot.SlotId}번 화면(그룹 {slot.ProfileGroupId})을 선택했습니다.";
        QueueAppStateSave();
    }

    private void SaveWorkspaceAs()
    {
        var dialog = new SavePresetDialog
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var workspaceId = PresetStorageService.CreateWorkspaceId(dialog.PresetName, _workspaces);
        var workspace = CaptureWorkspace(workspaceId, dialog.PresetName);

        UpsertWorkspace(workspace);
        _activeWorkspace = workspace;
        _presetStorageService.SaveWorkspaces(_workspaces);
        RefreshWorkspaceComboBox();
        QueueAppStateSave();
        StatusTextBlock.Text = $"'{workspace.Name}' 프리셋을 저장했습니다.";
    }

    private WorkspacePreset CaptureWorkspace(string id, string name)
    {
        var selectedLayout = _selectedLayout;
        var layoutId = selectedLayout?.Id
            ?? _layouts.FirstOrDefault()?.Id
            ?? string.Empty;

        var workspace = new WorkspacePreset
        {
            Id = id,
            Name = name,
            LayoutId = layoutId,
            Slots = _slots
                .OrderBy(slot => slot.SlotId)
                .Select(slot => WorkspaceRestoreRun.Capture(_restore, slot.SlotId, slot.CurrentUrl,
                    slot.CurrentStreamName, slot.ConfiguredVolume, slot.ProfileGroupId, slot.IsMuted, slot.Channel))
                .ToArray(),
            Sync = CaptureSyncPreset()
        };

        if (selectedLayout is not null)
        {
            return _workspaceSlotVisibilityService.BlankHiddenSlots(workspace, selectedLayout);
        }

        return workspace;
    }

    private AppState CaptureAppState()
    {
        var bounds = WindowState == WindowState.Maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);

        return new AppState
        {
            Playback = _playback,
            LastWorkspaceId = _activeWorkspace?.Id,
            SelectedSlotId = _selectedSlot?.SlotId,
            LastSession = CaptureWorkspace("last_session", "Last Session"),
            IsExplorerPanelVisible = _isExplorerPanelVisible,
            AudibleQualityKey = GetQualityKey(AudibleQualityComboBox),
            Shortcuts = _shortcutSettings,
            Window = new AppWindowState
            {
                X = bounds.X,
                Y = bounds.Y,
                Width = bounds.Width,
                Height = bounds.Height,
                IsMaximized = WindowState == WindowState.Maximized
            },
            AutoUpdate = _updateService?.CurrentState ?? _loadedAppState?.AutoUpdate ?? new AutoUpdateState()
        };
    }

    private bool CanSaveSession => SessionPolicy.CanSave(_closed, _isAppStateAutoSaveReady, _restore);

    private void FlushAppStateSave() => _saves.Flush();

    private void QueueAppStateSave()
    {
        if (CanSaveSession) _saves.Queue();
    }

    private async Task<bool> ApplyWorkspaceAsync(WorkspacePreset workspace, bool setActiveWorkspace)
    {
        if (_closed) return false;
        SetUndo(null);
        _saves.Suspend();
        _restore.Dispose();
        var run = _restore = new WorkspaceRestoreRun(WorkspaceRestoreRun.MaxConcurrentRestores, _restoreGroups);
        foreach (var slot in _slots) slot.HideRestoreFailure();
        await ApplySyncPresetAsync(workspace.Sync, run.Token);
        if (run.Token.IsCancellationRequested) return false;

        if (_layouts.Count == 0)
        {
            ShowEmptyLayoutState();
            run.KeepUnopened(workspace.Slots);
        }
        else
        {
            var prepared = _workspaceRestoreService.Prepare(workspace, RuntimeLayout.ForRestore(_layouts, workspace.LayoutId));
            workspace = prepared.Workspace;
            foreach (var slot in _slots) slot.HoldOutput();
            ApplyLayout(prepared.Layout, stopHiddenPlayback: false);
            RefreshLayoutSelector();
            EnsureSelectedSlotVisible(prepared.Layout);
            foreach (var target in workspace.Slots)
            {
                var slot = _slots.First(s => s.SlotId == target.SlotId);
                RestoreChannel(slot, target);
            }
            if (!_isAppStateAutoSaveReady) SelectSlotFromState(_loadedAppState?.SelectedSlotId);
            RefreshListening();
            await run.RestoreAsync(workspace.Slots, NavigateRestoreAsync, ShowRestoreError);
        }

        if (run.Token.IsCancellationRequested) return false;
        if (setActiveWorkspace)
        {
            _activeWorkspace = workspace;
            RefreshWorkspaceComboBox();
        }
        QueueAppStateSave();
        return true;
    }

    private Task NavigateRestoreAsync(WorkspaceSlot target, CancellationToken token)
    {
        var slot = _slots.First(s => s.SlotId == target.SlotId);
        slot.HideRestoreFailure();
        return NavigateSlotAsync(slot, target.StreamUrl, target.StreamName, token);
    }

    private void ShowRestoreError(int id, Exception error)
    {
        Trace.WriteLine($"Slot {id} restore failed: {error.Message}");
        _slots.First(s => s.SlotId == id).ShowRestoreFailure(_restore.Pending(id)?.StreamName);
    }

    private async void RetryRestore(StreamSlotView slot)
    {
        if (_closed) return;
        var run = _restore;
        await run.TryAsync(slot.SlotId, NavigateRestoreAsync, ShowRestoreError);
        if (!run.Token.IsCancellationRequested) QueueAppStateSave();
    }

    private void UpsertWorkspace(WorkspacePreset workspace)
    {
        var existingIndex = _workspaces.FindIndex(candidate => candidate.Id == workspace.Id);
        if (existingIndex >= 0)
        {
            _workspaces[existingIndex] = workspace;
            return;
        }

        _workspaces.Add(workspace);
    }

    private void RefreshWorkspaceComboBox()
    {
        WorkspaceComboBox.ItemsSource = null;
        WorkspaceComboBox.ItemsSource = _workspaces.OrderBy(workspace => workspace.Name).ToArray();

        if (_activeWorkspace is not null)
        {
            WorkspaceComboBox.SelectedItem = WorkspaceComboBox.Items
                .OfType<WorkspacePreset>()
                .FirstOrDefault(workspace => workspace.Id == _activeWorkspace.Id);
        }
        else
        {
            WorkspaceComboBox.SelectedIndex = _workspaces.Count > 0 ? 0 : -1;
        }
    }



    private void SelectSlotFromState(int? selectedSlotId)
    {
        var targetSlotId = selectedSlotId;
        if (_selectedLayout is LayoutPreset layout)
        {
            targetSlotId = _slotSelectionService.ResolveVisibleSlotId(layout, selectedSlotId);
        }

        if (targetSlotId is null)
        {
            return;
        }

        var slot = _slots.FirstOrDefault(candidate => candidate.SlotId == targetSlotId.Value);
        if (slot is not null)
        {
            SelectSlot(slot);
        }
    }

    private void EnsureSelectedSlotVisible(LayoutPreset layout)
    {
        if (_selectedSlot is null || _slotSelectionService.IsSlotVisible(layout, _selectedSlot.SlotId))
        {
            return;
        }

        SelectSlotFromState(_selectedSlot.SlotId);
    }


    private void RestoreWindowPlacement(AppWindowState? windowState)
    {
        _restoreMaximizedAfterBoundsApplied = false;

        var restorePlan = _appWindowPlacementService.CreateRestorePlan(
            windowState,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (restorePlan is null)
        {
            return;
        }

        Left = restorePlan.Bounds.X;
        Top = restorePlan.Bounds.Y;
        Width = restorePlan.Bounds.Width;
        Height = restorePlan.Bounds.Height;
        WindowState = WindowState.Normal;
        _restoreMaximizedAfterBoundsApplied = restorePlan.RestoreMaximizedAfterBoundsApplied;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (!_restoreMaximizedAfterBoundsApplied)
        {
            return;
        }

        _restoreMaximizedAfterBoundsApplied = false;
        WindowState = WindowState.Maximized;
    }

    private void ApplyViewState(AppState? appState)
    {
        SetExplorerPanelVisible(appState?.IsExplorerPanelVisible ?? true);

        if (appState is null)
        {
            return;
        }

        SetQualityComboBoxSelection(
            AudibleQualityComboBox,
            NormalizeQualityKey(appState.AudibleQualityKey) ?? "original");
    }

    private void SetExplorerPanelVisible(bool isVisible)
    {
        if (Chat.Visibility == Visibility.Visible)
        {
            HideChat();
            isVisible = true;
        }
        _isExplorerPanelVisible = isVisible;
        UpdateSidebar();
        QueueAppStateSave();
    }

    private void UpdateSidebar()
    {
        var isVisible = _isExplorerPanelVisible || Chat.Visibility == Visibility.Visible;

        if (!isVisible && ExplorerColumn.Width.Value > 0)
        {
            _lastExplorerColumnWidth = ExplorerColumn.Width;
        }

        ExplorerBorder.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        ExplorerGridSplitter.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        if (!isVisible || ExplorerColumn.Width.Value == 0)
            ExplorerColumn.Width = isVisible ? _lastExplorerColumnWidth : new GridLength(0);
        ExplorerSplitterColumn.Width = isVisible ? new GridLength(6) : new GridLength(0);
        UpdateExplorerToggleTooltip();
        QueueRefreshOverlayPlacements();
    }

    private void QueueRefreshOverlayPlacements()
    {
        Dispatcher.BeginInvoke(
            (Action)RefreshOverlayPlacements,
            DispatcherPriority.Render);
    }

    private void RefreshOverlayPlacements()
    {
        _layoutCardPresenter.RefreshPlacement();
        RefreshStatusToastPlacement();
        if (ChannelAlert.IsOpen && ChannelAlert.PlacementTarget is { IsVisible: true } target &&
            ChannelAlert.Child is { } child && PresentationSource.FromVisual(child) is HwndSource source &&
            source.Handle != IntPtr.Zero)
        {
            // Match the slot overlays: move the popup HWND in screen pixels without taking focus.
            var point = target.PointToScreen(new Point(ChannelAlert.HorizontalOffset, ChannelAlert.VerticalOffset));
            const uint noSize = 0x0001, noZOrder = 0x0004, noActivate = 0x0010;
            SetWindowPos(source.Handle, IntPtr.Zero, (int)Math.Round(point.X), (int)Math.Round(point.Y),
                0, 0, noSize | noZOrder | noActivate);
        }
        foreach (var slot in _slots)
        {
            slot.RefreshOverlayPlacement();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    // 사이드바 토글 버튼 툴팁에 현재 상태와 단축키를 함께 표시한다.
    private void UpdateExplorerToggleTooltip()
    {
        var useF9 = _shortcutSettings.GetAction(KeyInterop.VirtualKeyFromKey(Key.F9)) == null;
        ChatMenu.InputGestureText = useF9 ? "F9" : "";
        ToggleChatButton.ToolTip = useF9 ? "채팅 패널 (F9)" : "채팅 패널";
        var keyLabel = _shortcutSettings.ToggleExplorerKey.Name;
        var isVisible = _isExplorerPanelVisible && Chat.Visibility != Visibility.Visible;
        ToggleExplorerIcon.Source = isVisible ? SidebarCloseIcon : SidebarOpenIcon;
        ToggleExplorerButton.ToolTip = isVisible
            ? $"탐색 숨김 ({keyLabel})"
            : $"탐색 표시 ({keyLabel})";
    }

    // 전체 볼륨 0% 버튼 툴팁에 현재 단축키를 함께 표시한다.
    private void UpdateMuteAllTooltip()
    {
        MuteAllButton.Content = "전체 볼륨 0%";
        MuteAllButton.ToolTip = $"모든 화면의 볼륨을 0%로 변경 ({_shortcutSettings.MuteAllKey.Name})";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) MainWindow_Closing(this, e);
        else if (_closeAfterCleanup)
        {
            _closeAfterCleanup = false;
            _recordingWindow?.ReleaseExit();
        }
    }

    private async Task CloseAfterRecordingsAsync(RecordingWindow window)
    {
        if (!await window.PrepareExitAsync(this)) return;
        await System.Windows.Threading.Dispatcher.Yield();
        _closeAfterCleanup = true;
        Close();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        var action = SessionPolicy.Closing(_closeAfterCleanup || _restartPending,
            _recordingWindow?.ExitPending == true, _recordingWindow?.HasActiveRecordings == true);
        if (action != CloseAction.Allow)
        {
            e.Cancel = true;
            if (action == CloseAction.Confirm) _ = CloseAfterRecordingsAsync(_recordingWindow!);
            return;
        }
        _updateCancellationTokenSource.Cancel();
        _updateCheckTimer.Stop();
        if (CanSaveSession) FlushAppStateSave();
        _closed = true;
        CloseStatusToast();
        Chat.Reset();
        StopChannelMonitoring();
        _qualityDelay?.Cancel();
        _restore.Dispose();
    }

    private async void ApplyQualityPolicyButton_Click(object sender, RoutedEventArgs e)
    {
        var targetSlots = GetVisibleNonBlankSlots();
        if (targetSlots.Length == 0)
        {
            StatusTextBlock.Text = "화질을 적용할 방송이 없습니다.";
            return;
        }

        await ApplyQualityPolicyToSlotsAsync(targetSlots);
    }

    private async void AudibleQualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || AudibleQualityComboBox is null)
        {
            return;
        }

        RefreshQualityMenuChecks();
        QueueAppStateSave();
        await ApplyQualityPolicyToSlotsAsync(GetVisibleNonBlankSlots());
    }

    private async void QualityMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string qualityKey } menuItem)
        {
            return;
        }

        SetPlayback(_playback with { Preset = QualityPreset.Uniform });
        var previousItem = AudibleQualityComboBox.SelectedItem;
        SetQualityComboBoxSelection(AudibleQualityComboBox, qualityKey, menuItem.Header?.ToString());
        RefreshQualityMenuChecks();

        if (ReferenceEquals(previousItem, AudibleQualityComboBox.SelectedItem))
        {
            await ApplyQualityPolicyToSlotsAsync(GetVisibleNonBlankSlots());
        }
    }

    private async Task NavigateSlotAsync(StreamSlotView slot, string url, string? streamName = null,
        CancellationToken token = default, bool applyMuteNew = false)
    {
        if (!token.CanBeCanceled)
        {
            _restore.Forget(slot.SlotId);
            slot.HideRestoreFailure();
        }
        var normalizedUrl = _streamNavigationService.NormalizeUrl(url);
        if (normalizedUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            await slot.ClearAsync(token);
            return;
        }

        if (ShouldReleaseSlotBeforeNavigation(slot, normalizedUrl))
        {
            await slot.StopPlaybackForReplacementAsync(token);
            await _restoreGroups.BeginReleaseAsync(slot.ProfileGroupId, SoopSlotReplacementReleaseDelay, token);
        }

        if (applyMuteNew && _playback.MuteNew) slot.SetMuted(true);
        slot.PreferQuality(QualityFor(slot));

        await slot.NavigateAsync(normalizedUrl, streamName, token);
    }

    private static bool ShouldReleaseSlotBeforeNavigation(StreamSlotView slot, string normalizedUrl)
    {
        return slot.HasNavigated && !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase) &&
               !normalizedUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase) &&
               (IsSoopUrl(slot.CurrentUrl) || IsSoopUrl(normalizedUrl));
    }

    private async Task<bool> RecoverSoopProfileGroupAsync(
        StreamSlotView triggeringSlot,
        bool bypassCooldown = false,
        string recoveryReason = "방송 개수 경고")
    {
        if (_closed) return false;
        var groupId = triggeringSlot.ProfileGroupId;
        if (!_recoveringSoopLimitGroups.Add(groupId))
        {
            StatusTextBlock.Text = $"SOOP 그룹 {groupId} 복구가 이미 진행 중입니다.";
            return false;
        }

        var groupGate = _restoreGroups.For(groupId);
        var acquired = false;
        var run = _restore;
        try
        {
            // Wait outside the group lock so queued restores can finish first.
            await run.Completion;
            await groupGate.WaitAsync(run.Token);
            acquired = true;
            await _restoreGroups.WaitForReleaseAsync(groupId, run.Token);
            run.Token.ThrowIfCancellationRequested();
            Trace.WriteLine(
                $"[{DateTimeOffset.Now:O}] SOOP recovery requested: Group={groupId}, " +
                $"Reason={recoveryReason}, TriggerSlot={triggeringSlot.SlotId}, Url={triggeringSlot.CurrentUrl}");
            var now = DateTimeOffset.UtcNow;
            if (!bypassCooldown &&
                _lastSoopLimitRecoveryByGroup.TryGetValue(groupId, out var lastRecoveryAt) &&
                now - lastRecoveryAt < SoopGroupRecoveryCooldown)
            {
                StatusTextBlock.Text = $"SOOP 동시 시청 수 경고를 감지했습니다. 그룹 {groupId} 복구를 잠시 기다리는 중입니다.";
                return false;
            }

            _lastSoopLimitRecoveryByGroup[groupId] = now;

            var visibleSlotIds = _selectedLayout is { } layout
                ? layout.Slots.Select(slot => slot.SlotId).ToHashSet()
                : _slots.Select(slot => slot.SlotId).ToHashSet();
            var groupSlots = _slots
                .Where(slot => slot.ProfileGroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(slot => slot.SlotId)
                .ToArray();
            var slotsToRestore = groupSlots
                .Where(slot => visibleSlotIds.Contains(slot.SlotId))
                .Where(slot => IsSoopUrl(slot.CurrentUrl))
                .Select(slot => (Slot: slot, Url: slot.CurrentUrl, Name: slot.CurrentStreamName))
                .ToArray();
            var slotsToClear = groupSlots
                .Where(slot => !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                .Where(slot => IsSoopUrl(slot.CurrentUrl))
                .ToArray();

            if (slotsToClear.Length == 0)
            {
                return true;
            }

            StatusTextBlock.Text =
                $"SOOP {recoveryReason} · 그룹 {groupId}의 화면 {slotsToRestore.Length}개를 다시 동기화합니다.";

            foreach (var slot in slotsToClear)
            {
                await slot.StopPlaybackForReplacementAsync(run.Token);
            }

            await _restoreGroups.BeginReleaseAsync(groupId, SoopGroupRecoveryReleaseDelay, run.Token);

            foreach (var (slot, url, streamName) in slotsToRestore)
            {
                run.Token.ThrowIfCancellationRequested();
                await NavigateSlotAsync(slot, url, streamName, run.Token);
                await slot.WaitForPlaybackReadyAsync(run.Token);
                await Task.Delay(SoopGroupRecoveryStepDelay, run.Token);
            }

            StatusTextBlock.Text =
                $"SOOP 그룹 {groupId} 재동기화 완료: {slotsToRestore.Length}개 화면을 다시 로드했습니다.";
            Trace.WriteLine(
                $"[{DateTimeOffset.Now:O}] SOOP recovery completed: Group={groupId}, Restored={slotsToRestore.Length}");
            UpdateDiagnostics();
            return true;
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"SOOP 그룹 {groupId} 재동기화 실패: {ex.Message}";
            Trace.WriteLine(
                $"[{DateTimeOffset.Now:O}] SOOP recovery failed: Group={groupId}, Error={ex}");
            return false;
        }
        finally
        {
            if (acquired) groupGate.Release();
            _recoveringSoopLimitGroups.Remove(groupId);
        }
    }

    private static bool IsSoopUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "sooplive.co.kr" ||
               host.EndsWith(".sooplive.co.kr", StringComparison.OrdinalIgnoreCase) ||
               host == "sooplive.com" ||
               host.EndsWith(".sooplive.com", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ClearSlotsAsync(IEnumerable<StreamSlotView> slots, string statusPrefix)
    {
        var slotList = slots.ToArray();
        if (slotList.Length == 0)
        {
            return;
        }

        StatusTextBlock.Text = $"{statusPrefix} {slotList.Length}개를 비우는 중입니다.";

        foreach (var slot in slotList)
        {
            await slot.ClearAsync();
        }

        StatusTextBlock.Text = $"화면 {slotList.Length}개를 비웠습니다.";
        UpdateDiagnostics();
    }

    private async Task ClearHiddenNonBlankSlotsAsync(LayoutPreset layout)
    {
        var visibleSlotIds = layout.Slots
            .Select(slot => slot.SlotId)
            .ToHashSet();
        var hiddenNonBlankSlots = _slots
            .Where(slot =>
                !visibleSlotIds.Contains(slot.SlotId) &&
                !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        await ClearSlotsAsync(hiddenNonBlankSlots, "숨겨진 화면");
    }

    private Task ApplyQualityPolicyToSlotsAsync(IReadOnlyList<StreamSlotView> targetSlots)
    {
        return Task.WhenAll(targetSlots.Select(slot => slot.ApplyQualityAsync(QualityFor(slot))));
    }

    private void UpdateQualityHeader()
    {
        QualityResultsMenu.Header = ActualWidth < 1100 ? "화질 결과" : QualityResultsMenu.ToolTip ?? "화질 결과";
    }

    private void RefreshQualityResults()
    {
        if (_closed || QualityResultsMenu is null) return;
        _mixer?.Refresh();
        var slots = _slots.Where(s => s.Quality.Current != null).ToArray();
        var confirmed = slots.Count(s => s.Quality.Current!.IsSuccess);
        var problems = slots.Where(s => s.Quality.Current!.CanRetry)
            .Select(s => (s.Quality, Result: s.Quality.Current!)).ToArray();
        QualityResultsMenu.Visibility = slots.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var policy = _playback.Preset switch
        {
            QualityPreset.Highest => "최고",
            QualityPreset.Balanced => "균형",
            QualityPreset.PowerSaving => "절전",
            QualityPreset.LowLoad => "16화면 저부하",
            _ => "일괄"
        };
        QualityResultsMenu.ToolTip = $"{policy} 화질 {confirmed}/{slots.Length}" +
            (problems.Length > 0 ? $" · 주의 {problems.Length}" : "");
        UpdateQualityHeader();
        QualityResultsMenu.Items.Clear();
        var itemStyle = (Style)FindResource("MenuItem.Submenu");
        if (problems.Length > 0)
        {
            var retry = new MenuItem { Header = "미완료 칸 모두 재시도", Style = itemStyle };
            retry.Click += async (_, _) => await Task.WhenAll(
                problems.Select(p => p.Quality.RetryAsync(p.Result)));
            QualityResultsMenu.Items.Add(retry);
            QualityResultsMenu.Items.Add(new Separator { Style = (Style)FindResource("Separator.Menu") });
        }
        foreach (var slot in slots)
        {
            var result = slot.Quality.Current!;
            var row = new MenuItem
            {
                Header = $"{slot.SlotId}번{(slot.Channel.QualityPin != null ? " 고정" : "")} · {result.Message}" + (result.CanRetry ? " · 재시도" : ""),
                Style = itemStyle,
                IsEnabled = result.CanRetry
            };
            row.Click += async (_, _) => await slot.Quality.RetryAsync(result);
            QualityResultsMenu.Items.Add(row);
        }
    }

    private StreamSlotView[] GetVisibleNonBlankSlots()
    {
        HashSet<int>? visibleSlotIds = _selectedLayout is { } layout
            ? layout.Slots.Select(slot => slot.SlotId).ToHashSet()
            : null;

        return _slots
            .Where(slot => visibleSlotIds is null || visibleSlotIds.Contains(slot.SlotId))
            .Where(slot => !slot.CurrentUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static string? NormalizeQualityKey(string? qualityKey)
    {
        return qualityKey?.Trim().ToLowerInvariant() switch
        {
            "original" => "original",
            "q1440" => "q1440",
            "hd4k" => "hd4k",
            "hd" => "hd",
            "sd" => "sd",
            _ => null
        };
    }

    private static void SetQualityComboBoxSelection(ComboBox comboBox, string qualityKey, string? qualityLabel = null)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(qualityKey) ? "original" : qualityKey.Trim().ToLowerInvariant();
        var candidates = comboBox.Items
            .OfType<ComboBoxItem>()
            .Where(item => item.Tag is string tag && tag.Equals(normalizedKey, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var selectedItem = string.IsNullOrWhiteSpace(qualityLabel)
            ? candidates.FirstOrDefault()
            : candidates.FirstOrDefault(item =>
                item.Content?.ToString()?.Equals(qualityLabel, StringComparison.OrdinalIgnoreCase) == true)
              ?? candidates.FirstOrDefault();

        if (selectedItem is not null)
        {
            comboBox.SelectedItem = selectedItem;
        }
    }

    private void RefreshQualityMenuChecks()
    {
        var selectedQualityKey = GetQualityKey(AudibleQualityComboBox);
        var selectedQualityLabel = GetQualityLabel(AudibleQualityComboBox);

        foreach (var item in QualityMenuItem.Items.OfType<MenuItem>())
        {
            item.IsChecked =
                _playback.Preset == QualityPreset.Uniform &&
                item.Tag is string qualityKey &&
                qualityKey.Equals(selectedQualityKey, StringComparison.OrdinalIgnoreCase) &&
                item.Header?.ToString()?.Equals(selectedQualityLabel, StringComparison.OrdinalIgnoreCase) == true;
        }
    }

    private static string GetQualityKey(ComboBox comboBox)
    {
        return comboBox.SelectedItem is ComboBoxItem { Tag: string qualityKey }
            ? qualityKey
            : "original";
    }

    private static string GetQualityLabel(ComboBox comboBox)
    {
        return comboBox.SelectedItem is ComboBoxItem { Content: object content }
            ? content.ToString() ?? GetQualityKey(comboBox)
            : GetQualityKey(comboBox);
    }

    private DispatcherTimer CreateDiagnosticsTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };

        timer.Tick += (_, _) => UpdateDiagnostics();

        return timer;
    }

    private void ToggleDiagnosticsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticsTextBlock.Visibility = ToggleDiagnosticsMenuItem.IsChecked
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateDiagnostics()
    {
        var snapshot = _diagnosticsService.Capture();
        var cpuText = snapshot.WebViewCpuPercent is null
            ? "CPU 측정 중…"
            : $"CPU {snapshot.WebViewCpuPercent.Value:F1}%";

        DiagnosticsTextBlock.Text =
            $"WebView2 프로세스 {snapshot.WebViewProcessCount}개 | {cpuText} | 작업 집합 {snapshot.WebViewWorkingSetMegabytes:F0} MB | 전용 메모리 {snapshot.WebViewPrivateMemoryMegabytes:F0} MB";
    }

    // ===== 커스텀 타이틀바(WindowChrome) 창 제어 =====

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 테두리 없는 창 최대화 시 작업 표시줄 가림/가장자리 잘림 보정을 위해 메시지를 가로챈다.
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WindowMessageHook);
        }

        UpdateMaximizeRestoreGlyph();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) CloseStatusToast();
        QueueAppStateSave();
        UpdateMaximizeRestoreGlyph();
        QueueRefreshOverlayPlacements();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeRestoreGlyph()
    {
        var maximized = WindowState == WindowState.Maximized;
        // Segoe MDL2 Assets: E922=최대화, E923=이전 크기로 복원
        MaximizeRestoreButton.Content = maximized ? "" : "";
        MaximizeRestoreButton.ToolTip = maximized ? "이전 크기로 복원" : "최대화";
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmGetMinMaxInfo = 0x0024;
        if (msg != wmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        const uint monitorDefaultToNearest = 0x00000002;
        var monitor = MonitorFromWindow(hwnd, monitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return IntPtr.Zero;
        }

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var work = monitorInfo.rcWork;
        var bounds = monitorInfo.rcMonitor;

        // 최대화 위치/크기를 모니터의 작업 영역(작업 표시줄 제외)에 정확히 맞춘다.
        minMaxInfo.ptMaxPosition.X = work.Left - bounds.Left;
        minMaxInfo.ptMaxPosition.Y = work.Top - bounds.Top;
        minMaxInfo.ptMaxSize.X = work.Right - work.Left;
        minMaxInfo.ptMaxSize.Y = work.Bottom - work.Top;

        // handled=true로 OS 기본 처리를 막으므로, 주 모니터 크기로 미리 채워진
        // ptMaxTrackSize가 ptMaxSize를 깎지 않도록 현재 모니터 작업 영역에 맞춘다.
        // (이 값이 없으면 주 모니터보다 큰 보조 모니터에서 최대화가 작게 잘린다.)
        minMaxInfo.ptMaxTrackSize.X = work.Right - work.Left;
        minMaxInfo.ptMaxTrackSize.Y = work.Bottom - work.Top;

        // 메시지를 직접 처리하므로 MinWidth/MinHeight 제약을 픽셀 단위로 보존한다.
        var dpi = VisualTreeHelper.GetDpi(this);
        minMaxInfo.ptMinTrackSize.X = (int)(MinWidth * dpi.DpiScaleX);
        minMaxInfo.ptMinTrackSize.Y = (int)(MinHeight * dpi.DpiScaleY);

        Marshal.StructureToPtr(minMaxInfo, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint ptReserved;
        public NativePoint ptMaxSize;
        public NativePoint ptMaxPosition;
        public NativePoint ptMinTrackSize;
        public NativePoint ptMaxTrackSize;
    }

}
