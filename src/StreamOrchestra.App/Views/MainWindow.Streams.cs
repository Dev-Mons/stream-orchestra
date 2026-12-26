using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _channelTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly CancellationTokenSource _channelLifetime = new();
    private readonly Queue<ChannelNotice> _notices = new();
    private ChannelLibrary? _library;
    private ChannelMonitor? _monitor;
    private ChannelLibraryDialog? _channelDialog;

    internal Func<string, CancellationToken, Task<string?>> LookupChannel { get; init; } = SoopChannel.LookupAsync;
    internal TimeProvider ChannelClock { get; init; } = TimeProvider.System;

    private void StartChannelMonitoring()
    {
        if (_closed || _monitor != null) return;
        try
        {
            _library = new ChannelLibrary(new FavoriteStorageService(_presetStorageService.DataFolder));
            _monitor = new ChannelMonitor(_library, LookupChannel, ChannelClock);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"채널 목록을 읽지 못했습니다. {ex.Message}";
            return;
        }
        _monitor.Started += notice =>
        {
            _notices.Enqueue(notice);
            ShowNextChannelAlert();
        };
        _channelTimer.Tick += async (_, _) => await RefreshChannelsAsync();
        _channelTimer.Start();
        _ = RefreshChannelsAsync();
    }

    private void StopChannelMonitoring()
    {
        _channelTimer.Stop();
        _channelLifetime.Cancel();
        ChannelAlert.IsOpen = false;
        _notices.Clear();
    }

    internal async Task RefreshChannelsAsync()
    {
        if (_closed || _monitor == null) return;
        try
        {
            _channelDialog?.UpdateStatus();
            await _monitor.RefreshAsync(_channelDialog != null, _channelLifetime.Token);
            ShowNextChannelAlert();
        }
        catch (OperationCanceledException) when (_closed) { }
    }

    private void Channels_Click(object sender, RoutedEventArgs e) => ShowChannels("");

    private void ShowChannels(string address)
    {
        if (_closed || _channelDialog != null) return;
        StartChannelMonitoring();
        if (_library == null || _monitor == null) return;
        var dialog = new ChannelLibraryDialog(_library, _monitor,
            () => GetVisibleSlotViews().Select(s => s.CurrentUrl), () => _ = RefreshChannelsAsync(), address) { Owner = this };
        _channelDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { _channelDialog = null; }
        if (dialog.Addresses.Length != 0)
            ShowStreamBatch(string.Join(Environment.NewLine, dialog.Addresses), liveBatch: dialog.LiveSelection);
        ShowNextChannelAlert();
    }

    private void ShowNextChannelAlert()
    {
        if (_closed || _library == null || _monitor == null) return;
        while (_notices.TryPeek(out var next))
        {
            var id = SoopChannel.Id(next.Url);
            if (id != null && _monitor.Check(id).LastLiveUrl == next.Url &&
                _library.Favorites.Any(f => _library.AlertsEnabled(f) && SoopChannel.Id(f.Url) == id))
            {
                ChannelAlertText.Text = $"{next.Channel.Name} 방송 시작 · 지금 열기";
                ChannelAlert.IsOpen = IsActive && _channelDialog == null && WindowState != WindowState.Minimized;
                return;
            }
            _notices.Dequeue();
        }
        ChannelAlertText.Text = "";
        ChannelAlert.IsOpen = false;
    }

    private void DismissChannelAlert_Click(object sender, RoutedEventArgs e)
    {
        _notices.TryDequeue(out _);
        ShowNextChannelAlert();
    }

    private async void OpenChannelAlert_Click(object sender, RoutedEventArgs e)
    {
        if (!CanArrangeStreams() || !_notices.TryDequeue(out var notice)) return;
        ChannelAlert.IsOpen = false;
        try
        {
            var visible = GetVisibleSlotViews().ToArray();
            var id = SoopChannel.Id(notice.Url);
            if (visible.FirstOrDefault(s => SoopChannel.Id(s.CurrentUrl) == id) is { } existing)
            {
                SelectSlot(existing);
                return;
            }
            var service = new StreamBatchService();
            var plan = service.Plan(service.Parse(notice.Url), _selectedLayout,
                visible.Select(s => s.CreateRuntimeState()).ToArray(), _layouts);
            if (plan.RequiresConfirmation) ShowStreamBatch(notice.Url);
            else if ((await ExecuteBatchAsync(plan, false, _channelLifetime.Token)).Count != 0 && !_closed)
                ShowStreamBatch(notice.Url, _slots.First(s => s.SlotId == plan.Targets.Single().SlotId));
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) StatusTextBlock.Text = $"방송 열기 실패 · {ex.Message}"; }
        finally { ShowNextChannelAlert(); }
    }

    private void UpdateStreamMenuGestures()
    {
        OpenBatchMenu.InputGestureText = Gesture(Key.F7);
        MoveStreamMenu.InputGestureText = Gesture(Key.F8);

        string Gesture(Key key) => _shortcutSettings.GetAction(KeyInterop.VirtualKeyFromKey(key)) == null
            ? key.ToString() : "";
    }

    private void OpenBatch_Click(object sender, RoutedEventArgs e) => ShowStreamBatch();
    private void MoveStream_Click(object sender, RoutedEventArgs e) => MoveStream(_selectedSlot);

    private bool CanArrangeStreams()
    {
        if (_closed || !IsEnabled) return false;
        if (_layoutTransitionCoordinator.IsRunning || !_restore.Finished || _layoutCardPresenter.IsOpen)
        {
            StatusTextBlock.Text = "진행 중인 레이아웃 작업을 마친 뒤 다시 시도하세요.";
            return false;
        }
        return true;
    }

    private void ShowStreamBatch(string initialUrl = "", StreamSlotView? target = null, ChannelBatch? liveBatch = null)
    {
        if (!CanArrangeStreams()) return;
        var visible = GetVisibleSlotViews().Select(s => s.CreateRuntimeState()).ToArray();
        if (liveBatch != null) visible = liveBatch.OrderSlots(visible);
        if (target != null && visible.All(s => s.SlotId != target.SlotId)) return;
        new StreamBatchDialog(_selectedLayout, visible, _layouts, target?.SlotId ?? _selectedSlot?.SlotId,
            initialUrl, target != null, ExecuteBatchAsync) { Owner = this }.ShowDialog();
    }

    internal async Task<IReadOnlyList<BatchFailure>> ExecuteBatchAsync(BatchPlan plan, bool confirmed,
        CancellationToken token)
    {
        IReadOnlyList<BatchFailure> failures = [];
        try
        {
            if (!await _layoutTransitionCoordinator.TryRunAsync(RunAsync))
                throw new InvalidOperationException("다른 레이아웃 작업이 진행 중입니다.");
            return failures;
        }
        finally { UpdateLayoutPickerButton(); }

        async Task RunAsync()
        {
            foreach (var row in plan.Targets)
            {
                if (plan.Layout == null && row.Replacing == null) continue;
                if (Slot(row.SlotId!.Value).CurrentUrl != (row.Replacing?.StreamUrl ?? "about:blank"))
                    throw new InvalidOperationException("화면이 변경되었습니다. 창을 다시 열어 배치를 확인하세요.");
            }

            failures = await StreamBatchService.ExecuteAsync(plan, confirmed, async layout =>
            {
                if (ReferenceEquals(layout, _selectedLayout)) return;
                SetUndo(null);
                await ApplySelectedLayoutAsync(layout, clearHiddenSlots: true);
            }, async (target, attempt) =>
            {
                var slot = Slot(target.SlotId);
                _restore.Forget(slot.SlotId);
                slot.HideRestoreFailure();
                await NavigateSlotAsync(slot, target.StreamUrl, token: attempt, applyMuteNew: true);
            }, _restoreGroups, token);

            // A stopped batch can leave an unattempted replacement still playing.
            failures = failures.Select(f =>
            {
                var slot = Slot(f.SlotId);
                return slot.HasNavigated && slot.CurrentUrl != "about:blank"
                    ? f with { Replacing = slot.CreateRuntimeState() } : f;
            }).ToArray();

            var opened = plan.Targets.Select(r => r.SlotId!.Value).Except(failures.Select(f => f.SlotId)).ToArray();
            if (opened.Length > 0) SelectSlot(Slot(opened[0]));
            StatusTextBlock.Text = $"방송 {opened.Length}개 열림 · 실패 또는 중지 {failures.Count}개";
            QueueAppStateSave();
        }

        StreamSlotView Slot(int id) => _slots.First(s => s.SlotId == id);
    }

    private async void MoveStream(StreamSlotView? source)
    {
        if (!CanArrangeStreams()) return;
        var visible = GetVisibleSlotViews().ToArray();
        if (visible.Length < 2 || visible.All(s => s.CurrentUrl == "about:blank"))
        {
            StatusTextBlock.Text = "이동하려면 방송이 열려 있고 화면이 두 칸 이상이어야 합니다.";
            return;
        }
        var dialog = new MoveStreamDialog(visible.Select(s => s.CreateRuntimeState()).ToArray(), source?.SlotId)
            { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var from = visible.First(s => s.SlotId == dialog.SourceSlot.SlotId);
        var to = visible.First(s => s.SlotId == dialog.TargetSlot.SlotId);
        if (from.CurrentUrl != dialog.SourceSlot.StreamUrl || to.CurrentUrl != dialog.TargetSlot.StreamUrl)
        {
            StatusTextBlock.Text = "방송이 변경되어 이동을 취소했습니다.";
            return;
        }
        await RunLayoutTransitionAsync(() => SwapSlotStreamsAsync(from, to));
    }
}
