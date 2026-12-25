using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows.Input;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private readonly Button _syncManageButton = new()
    {
        Content = "일괄 관리 · 상세",
        ToolTip = "방송별 싱크 상세 및 기준 방송 선택 (F6)"
    };
    private bool _isSyncEditMode;
    private bool _syncDialogOpen;
    private bool _suppressSyncDelayPopupOpen;
    private StreamSyncCoordinator? _syncCoordinator;
    private bool _isRefreshingSyncUi;

    private void InitializeSyncFeature()
    {
        _syncCoordinator = new StreamSyncCoordinator(_slots);
        _syncCoordinator.StateChanged += OnSyncStateChanged;
        _syncCoordinator.ReferenceReleased += () =>
        {
            StatusTextBlock.Text = _syncCoordinator.ReferenceNotice;
            QueueAppStateSave();
        };
        WindowChrome.SetIsHitTestVisibleInChrome(_syncManageButton, true);
        _syncManageButton.Click += SyncManage_Click;
        SyncToolbarPanel.Children.Insert(SyncToolbarPanel.Children.IndexOf(SyncStartStopButton), _syncManageButton);
        UpdateSyncManageTooltip();
        _syncCoordinator.LoadPreset(new SyncGroupPreset());

        foreach (var slot in _slots)
        {
            slot.PlaybackStateChanged += SyncSlot_PlaybackStateChanged;
            slot.IsVisibleChanged += (_, _) =>
            {
                if (_isSyncEditMode)
                {
                    RefreshSyncUi();
                }
            };
            slot.SyncMembershipRequested += ChangeSyncMembership;
            slot.SyncDelayRequested += ChangeManualDelay;
        }

        Closed += (_, _) =>
        {
            if (_syncCoordinator.IsEnabled)
            {
                _ = _syncCoordinator.StopAsync();
            }
        };
        RefreshSyncUi();
    }

    private void UpdateSyncManageTooltip() =>
        _syncManageButton.ToolTip = "방송별 싱크 상세 및 기준 방송 선택" +
            (_shortcutSettings.GetAction(KeyInterop.VirtualKeyFromKey(Key.F6)) is null ? " (F6)" : "");

    private async void SyncManage_Click(object sender, RoutedEventArgs e)
    {
        if (!_isSyncEditMode || _syncDialogOpen || _syncCoordinator is null) return;

        SyncBatchSlot[] ReadSlots() => _slots.Select(slot => new SyncBatchSlot(
            slot.SlotId, slot.SyncDisplayName, SyncPresetNormalizationService.CreateStreamKey(slot.CurrentUrl),
            slot.IsVisible, slot.CanShowSyncControls)).ToArray();

        var dialog = new SyncBatchDialog(ReadSlots, _syncCoordinator) { Owner = this };
        _syncDialogOpen = true;
        try
        {
            if (dialog.ShowDialog() != true) return;
        }
        finally
        {
            _syncDialogOpen = false;
        }

        if (await _syncCoordinator.ApplyMembershipAsync(dialog.EditableIds, dialog.SelectedIds,
                dialog.ReferenceId, updateReference: true))
        {
            QueueAppStateSave();
        }

        RefreshSyncUi();
    }

    private void SyncSlot_PlaybackStateChanged(StreamSlotView slot)
    {
        if (_restore?.Pending(slot.SlotId) is null &&
            _syncCoordinator?.ReconcileMemberStreamIdentity(slot.SlotId) == true)
        {
            QueueAppStateSave();
        }

        if (_isSyncEditMode)
        {
            RefreshSyncUi();
        }
    }

    private void OnSyncStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke((Action)OnSyncStateChanged);
            return;
        }

        RefreshSyncUi();
    }

    private void SyncButton_Click(object sender, RoutedEventArgs e) => ToggleSyncMode();

    private void SyncCloseButton_Click(object sender, RoutedEventArgs e) => ExitSyncMode();

    private void SyncDelayPopup_Closed(object? sender, EventArgs e)
    {
        _suppressSyncDelayPopupOpen = SyncDelaySettingsButton.IsMouseOver;
    }

    private void SyncDelaySettingsButton_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _suppressSyncDelayPopupOpen = false;
    }

    private void SyncDelaySettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressSyncDelayPopupOpen || SyncDelayPopup.IsOpen)
        {
            _suppressSyncDelayPopupOpen = false;
            SyncDelayPopup.IsOpen = false;
            return;
        }

        SyncDelayPopup.IsOpen = true;
    }

    private void ExitSyncMode()
    {
        if (!_isSyncEditMode)
        {
            return;
        }

        _isSyncEditMode = false;
        _suppressSyncDelayPopupOpen = false;
        SyncDelayPopup.IsOpen = false;
        SyncToolbarPanel.Visibility = Visibility.Collapsed;
        NormalToolbarPanel.Visibility = Visibility.Visible;
        foreach (var slot in _slots)
        {
            slot.UpdateSyncControls(null);
        }
    }

    private void ToggleSyncMode()
    {
        if (_isSyncEditMode)
        {
            ExitSyncMode();
            return;
        }

        SetRemoveModeActive(false);
        SetSwapModeActive(false);
        if (_layoutCardMode == LayoutCardMode.Switch)
        {
            HideSwitchLayoutCards();
        }

        _isSyncEditMode = true;
        NormalToolbarPanel.Visibility = Visibility.Collapsed;
        SyncToolbarPanel.Visibility = Visibility.Visible;
        RefreshSyncUi();
        _syncManageButton.Focus();
    }

    private async void SyncStartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        if (_syncCoordinator.IsEnabled)
        {
            await _syncCoordinator.StopAsync();
            StatusTextBlock.Text = "SOOP 재생 동기화를 정지했습니다.";
        }
        else if (!await _syncCoordinator.StartAsync())
        {
            StatusTextBlock.Text = "동기화할 방송을 2개 이상 추가해 주세요.";
        }
        else
        {
            StatusTextBlock.Text = "SOOP 재생 동기화를 시작했습니다.";
        }

        RefreshSyncUi();
    }

    private void SyncAudioAlignmentCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _syncCoordinator?.SetAudioAlignmentEnabled(SyncAudioAlignmentCheckBox.IsChecked == true);
        QueueAppStateSave();
        RefreshSyncUi();
    }

    private void SyncMinimumSafetySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isRefreshingSyncUi || SyncMinimumSafetyText is null)
        {
            return;
        }

        var milliseconds = (int)Math.Round(e.NewValue / 100) * 100;
        SyncMinimumSafetyText.Text = FormatSeconds(milliseconds);
        if (_syncCoordinator?.SetMinimumSafetyDelay(milliseconds) == true)
        {
            QueueAppStateSave();
        }
    }

    private SyncGroupPreset CaptureSyncPreset()
    {
        return _syncCoordinator?.CapturePreset() ?? new SyncGroupPreset();
    }

    private async Task ApplySyncPresetAsync(SyncGroupPreset? preset, CancellationToken token)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        await _syncCoordinator.StopAsync();
        if (token.IsCancellationRequested) return;
        _syncCoordinator.LoadPreset(preset);
        RefreshSyncUi();
    }

    private void RefreshSyncUi()
    {
        if (_syncCoordinator is null || SyncStatusDot is null)
        {
            return;
        }

        var state = _syncCoordinator.CreateViewState();
        _isRefreshingSyncUi = true;
        try
        {
            SyncAudioAlignmentCheckBox.IsChecked = _syncCoordinator.IsAudioAlignmentEnabled;
            SyncStatusDot.Fill = CreateSyncStateBrush(state.RuntimeState);
            SyncStartStopButton.Content = state.IsEnabled ? "정지" : "시작";
            SyncStartStopButton.IsEnabled = state.IsEnabled || state.Members.Count >= 2;
            SyncGroupStateText.Text = FormatRuntimeState(state.RuntimeState);
            SyncReadyText.Text = $"준비 {state.ReadyMemberCount}/{state.Members.Count}";
            SyncEffectiveDelayText.Text = $"유효 딜레이 {FormatSeconds(state.EffectiveSafetyDelayMs)}";
            SyncMinimumSafetySlider.Value = state.MinimumSafetyDelayMs;
            SyncMinimumSafetyText.Text = FormatSeconds(state.MinimumSafetyDelayMs);
            SyncDelaySettingsButton.Content = $"딜레이 {SyncMinimumSafetyText.Text}";
            SyncGroupStateText.ToolTip = $"{state.Notice} {_syncCoordinator.ReferenceNotice}".TrimEnd();
            SyncButton.ToolTip = $"싱크 편집 모드 ({_shortcutSettings.SyncModeKey.Name}) · {FormatRuntimeState(state.RuntimeState)}";

            if (_isSyncEditMode)
            {
                var hiddenCount = GetHiddenSyncMemberIds(state).Length;
                SyncHiddenMembersPanel.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                SyncHiddenMembersPanel.Content = $"숨김·비대상 {hiddenCount}개 제거";
                foreach (var slot in _slots)
                {
                    slot.UpdateSyncControls(state);
                }
            }
        }
        finally
        {
            _isRefreshingSyncUi = false;
        }
    }

    private int[] GetHiddenSyncMemberIds(SyncGroupViewState state) =>
        state.GetHiddenMemberIds(_slots.Where(slot => slot.CanShowSyncControls).Select(slot => slot.SlotId));

    private async void SyncRemoveHiddenMembers_Click(object sender, RoutedEventArgs e)
    {
        if (_syncCoordinator is not null)
        {
            await RemoveSyncMembersAsync(GetHiddenSyncMemberIds(_syncCoordinator.CreateViewState()));
        }
    }

    private async Task RemoveSyncMembersAsync(IEnumerable<int> slotIds)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        if (await _syncCoordinator.ApplyMembershipAsync(slotIds, []))
        {
            QueueAppStateSave();
        }
    }

    private async void ChangeSyncMembership(StreamSlotView slot, bool add)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        var changed = add
            ? _syncCoordinator.AddMember(slot.SlotId)
            : await _syncCoordinator.RemoveMemberAsync(slot.SlotId);
        if (changed)
        {
            QueueAppStateSave();
        }
    }

    private void ChangeManualDelay(int slotId, int manualDelayMs)
    {
        if (_syncCoordinator?.SetManualDelay(slotId, manualDelayMs) == true)
        {
            QueueAppStateSave();
        }
    }

    private static Brush CreateSyncStateBrush(SyncRuntimeState state)
    {
        return state switch
        {
            SyncRuntimeState.Running => new SolidColorBrush(Color.FromRgb(55, 190, 120)),
            SyncRuntimeState.Recovering => new SolidColorBrush(Color.FromRgb(225, 80, 80)),
            SyncRuntimeState.Preparing or SyncRuntimeState.Waiting or SyncRuntimeState.Degraded =>
                new SolidColorBrush(Color.FromRgb(234, 179, 72)),
            _ => new SolidColorBrush(Color.FromRgb(105, 117, 134))
        };
    }

    private static string FormatRuntimeState(SyncRuntimeState state)
    {
        return state switch
        {
            SyncRuntimeState.Stopped => "정지",
            SyncRuntimeState.Preparing => "시간축 준비 중",
            SyncRuntimeState.Running => "정상 동기화 중",
            SyncRuntimeState.Recovering => "버퍼 복구 중",
            SyncRuntimeState.Waiting => "방송 신호 대기",
            SyncRuntimeState.Degraded => "추정 동기화 중",
            _ => state.ToString()
        };
    }

    private static string FormatSeconds(int milliseconds) => $"{milliseconds / 1000d:0.0}초";
}
