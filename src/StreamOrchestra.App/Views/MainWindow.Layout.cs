using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private bool _focusedView;
    private bool _removing;
    private LayoutUndo? _undo;

    private bool CanToggleFocus => !_isSyncEditMode && !_removing && !_swapModeKeyboardPollTimer.IsEnabled &&
        !_layoutCardPresenter.IsOpen && !_layoutTransitionCoordinator.IsRunning &&
        Keyboard.FocusedElement is not TextBoxBase && _selectedLayout?.Slots.Count > 1;

    private void FocusView_Click(object sender, RoutedEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase) Keyboard.ClearFocus();
        if (CanToggleFocus) ToggleFocus();
    }

    private void ToggleFocus()
    {
        SelectSlotFromState(_selectedSlot?.SlotId ?? _selectedLayout?.Slots.FirstOrDefault()?.SlotId);
        _focusedView = !_focusedView;
        RefreshFocus();
    }

    private void RefreshFocus()
    {
        FocusViewButton.IsEnabled = _selectedLayout?.Slots.Count > 1;
        FocusViewButton.Content = _focusedView ? "복귀" : "집중 보기";
        FocusViewButton.ToolTip = $"집중 보기 ({_shortcutSettings.FocusKey.Name}) · Esc로 복귀";
        foreach (var slot in _slots) slot.SetFocusedView(_focusedView);
        if (SlotsGrid.Children.Count == 1 && SlotsGrid.Children[0] is FrameworkElement surface)
        {
            LayoutGridRenderer.SetFocus(surface, _focusedView ? _selectedSlot?.SlotId : null);
            QueueRefreshOverlayPlacements();
        }
    }

    private void StartLayout(int count)
    {
        try
        {
            var layout = RuntimeLayout.Start(_layoutPresetService, count);
            LoadLayouts(layout.Id);
            SelectSlotFromState(layout.Slots[0].SlotId);
            FlushAppStateSave();
        }
        catch (Exception e) { StatusTextBlock.Text = $"레이아웃 저장 실패: {e.Message}"; }
    }

    private sealed record LayoutUndo(LayoutPreset Layout, int? Selection, WorkspacePreset Workspace);

    private void RememberLayout(LayoutPreset layout) =>
        SetUndo(new LayoutUndo(layout, _selectedSlot?.SlotId, CaptureWorkspace("undo", "실행 취소")));

    private void SetUndo(LayoutUndo? undo)
    {
        _undo = undo;
        UndoLayoutButton.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task TryUndoFromExplorerAsync(Microsoft.Web.WebView2.Wpf.WebView2 browser)
    {
        var snapshot = _undo;
        // Leave the synchronous WebView2 accelerator callback before querying the DOM.
        await System.Windows.Threading.Dispatcher.Yield();
        if (browser.CoreWebView2 is not { } core) return;
        try
        {
            var canUndo = await core.ExecuteScriptAsync("""
                (() => {
                  let el = document.activeElement;
                  while (el?.shadowRoot?.activeElement) el = el.shadowRoot.activeElement;
                  return !!el && document.designMode !== 'on' && !el.isContentEditable &&
                    !el.closest('input, textarea, select, iframe, frame, [role="textbox"]');
                })()
                """);
            if (canUndo == "true" && !_closed && ReferenceEquals(snapshot, _undo) &&
                Keyboard.FocusedElement == browser && browser.CoreWebView2 == core)
                UndoLayout_Click(this, new RoutedEventArgs());
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The explorer closed or navigated before the focus check finished.
        }
    }

    private async void UndoLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_undo is not { } snapshot || _isSyncEditMode || _layoutCardPresenter.IsOpen ||
            _layoutTransitionCoordinator.IsRunning) return;
        SetRemoveModeActive(false);
        SetSwapModeActive(false);
        await RunLayoutTransitionAsync(() => UndoLayoutAsync(snapshot));
    }

    private async Task UndoLayoutAsync(LayoutUndo snapshot)
    {
        SetUndo(null);
        _saves.Suspend();
        var pending = _restore;
        pending.Dispose();
        var run = _restore = new WorkspaceRestoreRun(WorkspaceRestoreRun.MaxConcurrentRestores, _restoreGroups);
        await ApplySelectedLayoutAsync(snapshot.Layout, clearHiddenSlots: true);
        if (_closed) return;
        if (snapshot.Selection is null)
        {
            _selectedSlot?.SetSelected(false);
            _selectedSlot = null;
        }
        else SelectSlotFromState(snapshot.Selection);
        var reopen = new List<WorkspaceSlot>();
        foreach (var target in snapshot.Workspace.Slots.Where(t => snapshot.Layout.Slots.Any(s => s.SlotId == t.SlotId)))
        {
            var slot = _slots.First(s => s.SlotId == target.SlotId);
            slot.HideRestoreFailure();
            RestoreChannel(slot, target);
            if (slot.CurrentUrl == target.StreamUrl && pending.Pending(target.SlotId) is null)
                slot.RestoreDisplayName(target.StreamName);
            else reopen.Add(target);
        }
        RefreshListening();
        ScheduleQuality();
        await ApplySyncPresetAsync(snapshot.Workspace.Sync, run.Token);
        await run.RestoreAsync(reopen, NavigateRestoreAsync, ShowRestoreError);
        if (_closed) return;
        QueueAppStateSave();
        StatusTextBlock.Text = "원래 배치를 복원했습니다. 과거 시점이 아니라 현재 생방송으로 돌아갑니다.";
    }
}
