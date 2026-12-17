using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private const uint SyncPopupSetWindowPosNoSize = 0x0001;
    private const uint SyncPopupSetWindowPosNoMove = 0x0002;
    private const uint SyncPopupSetWindowPosNoActivate = 0x0010;
    private static readonly IntPtr SyncPopupHwndTopmost = new(-1);

    private StreamSyncCoordinator? _syncCoordinator;
    private bool _isRefreshingSyncUi;

    private void InitializeSyncFeature()
    {
        _syncCoordinator = new StreamSyncCoordinator(_slots);
        _syncCoordinator.StateChanged += OnSyncStateChanged;
        _syncCoordinator.LoadPreset(new SyncGroupPreset());

        foreach (var slot in _slots)
        {
            slot.PlaybackStateChanged += SyncSlot_PlaybackStateChanged;
            slot.IsVisibleChanged += (_, _) =>
            {
                if (SyncPopup.IsOpen)
                {
                    RefreshSyncUi();
                }
            };
            slot.SyncMembershipRequested += ChangeSyncMembership;
            slot.SyncDelayRequested += ChangeManualDelay;
        }

        SyncPopup.Closed += (_, _) =>
        {
            foreach (var slot in _slots)
            {
                slot.UpdateSyncControls(null);
            }
        };
        Deactivated += (_, _) => SyncPopup.IsOpen = false;

        Closing += (_, _) =>
        {
            if (_syncCoordinator.IsEnabled)
            {
                _ = _syncCoordinator.StopAsync();
            }
        };
        RefreshSyncUi();
    }

    private void SyncSlot_PlaybackStateChanged(StreamSlotView slot)
    {
        if (_syncCoordinator?.ReconcileMemberStreamIdentity(slot.SlotId) == true)
        {
            QueueAppStateSave();
        }

        if (SyncPopup.IsOpen)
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

    private void SyncCloseButton_Click(object sender, RoutedEventArgs e) => SyncPopup.IsOpen = false;

    private void SyncGrip_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        SyncPopup.HorizontalOffset += e.HorizontalChange;
        SyncPopup.VerticalOffset += e.VerticalChange;
    }

    private void ToggleSyncMode()
    {
        if (SyncPopup.IsOpen)
        {
            SyncPopup.IsOpen = false;
            return;
        }

        SetRemoveModeActive(false);
        SetSwapModeActive(false);
        if (_layoutCardMode == LayoutCardMode.Switch)
        {
            HideSwitchLayoutCards();
        }

        SyncPopup.HorizontalOffset = -260;
        SyncPopup.VerticalOffset = 6;
        SyncPopup.IsOpen = true;
        RefreshSyncUi();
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

    private async Task ApplySyncPresetAsync(SyncGroupPreset? preset)
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        await _syncCoordinator.StopAsync();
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
            SyncStatusDot.Fill = CreateSyncStateBrush(state.RuntimeState);
            SyncStartStopButton.Content = state.IsEnabled ? "정지" : "시작";
            SyncStartStopButton.IsEnabled = state.IsEnabled || state.Members.Count >= 2;
            SyncGroupStateText.Text = FormatRuntimeState(state.RuntimeState);
            SyncReadyText.Text = $"준비 {state.ReadyMemberCount}/{state.Members.Count} · 최대 16개";
            SyncEffectiveDelayText.Text = $"유효 딜레이 {FormatSeconds(state.EffectiveSafetyDelayMs)}";
            SyncMinimumSafetySlider.Value = state.MinimumSafetyDelayMs;
            SyncMinimumSafetyText.Text = FormatSeconds(state.MinimumSafetyDelayMs);
            SyncNoticeText.Text = state.Notice;
            SyncButton.ToolTip = $"싱크 편집 모드 ({_shortcutSettings.SyncModeKey.Name}) · {FormatRuntimeState(state.RuntimeState)}";

            if (SyncPopup.IsOpen)
            {
                var hiddenCount = GetHiddenSyncMemberIds(state).Length;
                SyncHiddenMembersPanel.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                SyncHiddenMembersText.Text = $"화면 밖 / 비SOOP {hiddenCount}개";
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

        QueueSyncControlPopupToFront();
    }

    private void QueueSyncControlPopupToFront()
    {
        if (!SyncPopup.IsOpen)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            (Action)(() =>
            {
                if (!SyncPopup.IsOpen ||
                    SyncPopup.Child is not { } child ||
                    PresentationSource.FromVisual(child) is not HwndSource source ||
                    source.Handle == IntPtr.Zero)
                {
                    return;
                }

                SetSyncControlPopupWindowPos(
                    source.Handle,
                    SyncPopupHwndTopmost,
                    0,
                    0,
                    0,
                    0,
                    SyncPopupSetWindowPosNoMove |
                    SyncPopupSetWindowPosNoSize |
                    SyncPopupSetWindowPosNoActivate);
            }),
            DispatcherPriority.ApplicationIdle);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool SetSyncControlPopupWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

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

        var removed = await Task.WhenAll(slotIds.Select(_syncCoordinator.RemoveMemberAsync));
        if (removed.Any(changed => changed))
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
