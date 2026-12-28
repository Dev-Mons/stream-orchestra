using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[CollectionDefinition("Multiview desktop", DisableParallelization = true)]
public sealed class DesktopCollection : ICollectionFixture<DesktopDispatcher> { }

// MainWindow instances share WPF resources. Keep their dispatcher alive for the collection.
public sealed class DesktopDispatcher : IDisposable
{
    private readonly System.Windows.Threading.Dispatcher dispatcher;
    private readonly Thread thread;

    public DesktopDispatcher()
    {
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>();
        thread = new Thread(() =>
        {
            ready.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher);
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public Task Run(Func<Task> action) =>
        dispatcher.InvokeAsync(action).Task.Unwrap().WaitAsync(TimeSpan.FromMinutes(2));

    public void Dispose()
    {
        dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
        thread.Join(TimeSpan.FromSeconds(5));
    }
}

[Collection("Multiview desktop")]
public sealed class MultiviewLayoutTests(DesktopDispatcher desktop)
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void QuickStartOnlyPersistsChosenLayout(int count)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new LayoutPresetService(dir.FullName);
            Assert.Empty(storage.LoadCustomLayouts());
            var selected = RuntimeLayout.Start(storage, count);
            Assert.Equal(count, Assert.Single(new LayoutPresetService(dir.FullName).LoadCustomLayouts()).Slots.Count);
            var another = RuntimeLayout.Start(storage, count);
            Assert.NotEqual(selected.Id, another.Id);
            Assert.Equal(2, storage.LoadCustomLayouts().Count);
            storage.SaveCustomLayouts([]);
            Assert.Empty(RuntimeLayout.ForRestore(new LayoutPresetService(dir.FullName).LoadCustomLayouts(), "grid:3"));
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void TemporaryChoiceIsNonMutatingAndRestoresPhysicalSlots(int current)
    {
        var service = new LayoutTemplateCandidateService();
        var saved = new[] { RuntimeLayout.Grid(current, "custom", "saved") };
        var proposal = Assert.Single(service.GetTemplatesForSlotCountOrTemporary(saved, 3));
        Assert.Equal(current, Assert.Single(saved).Slots.Count);
        Assert.Same(saved[0], Assert.Single(service.GetTemplatesForSlotCountOrTemporary(saved, current)));
        var bound = RuntimeLayout.Bind(proposal, [4, 1, 7]);
        var restored = RuntimeLayout.ForRestore(saved, bound.Id).Single(l => l.Id == bound.Id);
        Assert.Equal(new[] { 4, 1, 7 }, restored.Slots.Select(s => s.SlotId));
        Assert.Equal(1, restored.Slots.Sum(s => s.Width * s.Height), 6);
        Assert.Empty(service.GetTemplatesForSlotCountOrTemporary(saved, 17));
    }

    [Fact]
    public void FocusCanBeReassignedWithoutTakingExistingBindings()
    {
        var legacy = new ShortcutSettings { RemoveKey = ShortcutKey.Create('F', "F") };
        Assert.True(legacy.IsValidPermutation());
        Assert.Equal(ShortcutAction.Remove, legacy.GetAction('F'));
        var mapped = legacy.With(ShortcutAction.FocusView, ShortcutKey.Create('Q', "Q"));
        Assert.Equal(ShortcutAction.FocusView, mapped.GetAction('Q'));
        Assert.False(mapped.With(ShortcutAction.Swap, mapped.FocusKey).IsValidPermutation());
    }

    [Fact]
    public Task ReleaseWaitSurvivesPresetSwitch() => RestoreExperimentTests.OnDispatcher(async () =>
    {
        var groups = new RestoreGroupLocks();
        var old = new WorkspaceRestoreRun(2, groups);
        var waiting = groups.BeginReleaseAsync("A", TimeSpan.FromMilliseconds(150), old.Token);
        old.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        using var next = new WorkspaceRestoreRun(2, groups);
        var order = new List<int>();
        await next.RestoreAsync([new WorkspaceSlot { SlotId = 1 }, new WorkspaceSlot { SlotId = 4 }],
            (s, _) => { order.Add(s.SlotId); return Task.CompletedTask; }, (_, e) => throw e);
        Assert.Equal(new[] { 4, 1 }, order);
    });

    [Fact]
    public Task CancelWhileWaitingForProfileAndCapacity() => RestoreExperimentTests.OnDispatcher(async () =>
    {
        var gates = new RestoreGroupLocks();
        var old = new WorkspaceRestoreRun(2, gates);
        var started = new List<int>();
        var pending = new TaskCompletionSource();
        var restoring = old.RestoreAsync(Enumerable.Range(1, 16).Select(i => new WorkspaceSlot { SlotId = i }),
            (slot, _) => { started.Add(slot.SlotId); return pending.Task; }, (_, e) => throw e);
        Assert.Equal(new[] { 1, 4 }, started);
        old.Dispose();
        await restoring;
        pending.SetResult();
        Assert.Empty(old.Results);
        Assert.Equal(2, started.Count);
        Assert.False(old.Finished);
        using var next = new WorkspaceRestoreRun(4, gates);
        await next.RestoreAsync([new WorkspaceSlot { SlotId = 1 }], (_, _) => Task.CompletedTask, (_, e) => throw e);
        Assert.True(next.Finished);
        Assert.Null(next.Results[1]);
    });

    [Fact]
    public async Task CancelInitializationReleasesNavigationAndUninitializedQualityIsDeferred()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var profiles = new WebViewProfileService(dir.FullName);
                var slot = new StreamSlotView(new SlotConfiguration(1, profiles.GetGroupForSlot(1)), profiles, new StreamNavigationService());
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var gate = (SemaphoreSlim)typeof(StreamSlotView).GetField("_initializationGate", flags)!.GetValue(slot)!;
                await gate.WaitAsync();
                try
                {
                    using var cancellation = new CancellationTokenSource();
                    const string url = "https://play.sooplive.co.kr/example/123";
                    var loading = slot.NavigateAsync(url, "test", cancellation.Token);
                    Assert.False(loading.IsCompleted);
                    cancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading.WaitAsync(TimeSpan.FromSeconds(2)));
                    Assert.False((bool)typeof(MainWindow).GetMethod("ShouldReleaseSlotBeforeNavigation",
                        BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [slot, url])!);
                    await slot.ClearAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.Equal("about:blank", slot.CurrentUrl);
                    await slot.ApplyQualityAsync("original");
                    Assert.Equal(new StreamQualityApplyResult(QualityState.Deferred, "플레이어 준비 중"), slot.Quality.Current);
                }
                finally
                {
                    gate.Release();
                    slot.Browser.Dispose();
                }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [Fact]
    public void LegacyFocusKeyIsOnlyUsedUntilAppStateContainsBinding()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new PresetStorageService(dir.FullName);
            File.WriteAllText(storage.AppStateFilePath, """{"shortcuts":{}}""");
            var path = Path.Combine(dir.FullName, "focus-key.json");
            File.WriteAllText(path, """{"VirtualKey":81,"Name":"Q"}""");
            Assert.Equal("Q", storage.LoadAppState()!.Shortcuts.FocusKey.Name);
            storage.SaveAppState(new AppState { Shortcuts = new ShortcutSettings { FocusKey = ShortcutKey.Create('W', "W") } });
            Assert.Equal("W", storage.LoadAppState()!.Shortcuts.FocusKey.Name);
            Assert.Contains("Q", File.ReadAllText(path));
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [Fact]
    public async Task MainWindowToolbarAndModalSyncEditorFitAndKeepEditing()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                try
                {
                    window.ExplorerHost.Content = null;
                    TestWindowHost.ShowHidden(window);
                    window.UndoLayoutButton.Visibility = window.QualityResultsMenu.Visibility = Visibility.Visible;
                    window.QualityResultsMenu.ToolTip = "16화면 저부하 화질 12/16 · 주의 4";
                    window.DiagnosticsTextBlock.Text = new string('X', 250);
                    window.MuteAllButton.Content = "전체 볼륨 0%";
                    window.RecordingButton.Content = "● 녹화 10 · 주의 1";
                    foreach (var width in new[] { 1100, 920 })
                    {
                        window.Width = width;
                        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        window.UpdateLayout();
                        var menu = window.NormalToolbarPanel.Children.OfType<Menu>().Single();
                        var items = menu.Items.Cast<MenuItem>().ToArray();
                        Assert.Equal(3, items.Length);
                        Assert.All(items, item =>
                        {
                            Assert.True(item.ActualWidth > 30);
                            Assert.Equal(items[0].TranslatePoint(new Point(), window).Y, item.TranslatePoint(new Point(), window).Y);
                            Assert.True(item.TranslatePoint(new Point(item.ActualWidth, 0), window).X <=
                                window.RecordingButton.TranslatePoint(new Point(), window).X);
                        });
                    }

                    typeof(MainWindow).GetMethod("StartLayout", flags)!.Invoke(window, [1]);
                    window.UpdateLayout();
                    var slot = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().Single();
                    await WaitUntil(() => slot.IsBrowserInitialized);
                    typeof(StreamSlotView).GetMethod("UpdateCurrentLocation", flags)!.Invoke(slot,
                        ["https://play.sooplive.co.kr/example/123", new string('가', 250)]);
                    window.SyncButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(slot.SyncStatusPopup.IsOpen);
                    window.UpdateLayout();
                    var disabled = (Border)window.SyncStartStopButton.Template.FindName("Bd", window.SyncStartStopButton);
                    Assert.Equal("#FF151518", disabled.Background.ToString());
                    var inspect = window.Dispatcher.InvokeAsync(() =>
                    {
                        var dialog = window.OwnedWindows.OfType<SyncBatchDialog>().Single();
                        try
                        {
                            // Exercise the same event on desktops without foreground activation.
                            typeof(Window).GetMethod("OnDeactivated", flags)!.Invoke(window, [EventArgs.Empty]);
                            foreach (var width in new[] { 680, 660, 480 })
                            {
                                dialog.Width = width;
                                dialog.Height = 540;
                                dialog.UpdateLayout();
                                var grid = (Grid)dialog.Content;
                                var bottom = grid.Children.OfType<DockPanel>().Single();
                                foreach (var button in bottom.Children.OfType<Button>().Append(dialog.ClearVisible).Append(dialog.SelectVisibleButton))
                                {
                                    var end = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), grid);
                                    Assert.InRange(end.X, 1, grid.ActualWidth + 1);
                                    Assert.InRange(end.Y, 1, grid.ActualHeight + 1);
                                }
                                var row = (StackPanel)((Border)dialog.Rows.Children[0]).Child;
                                var header = (DockPanel)row.Children[0];
                                var status = header.Children.OfType<TextBlock>().Single();
                                Assert.Equal("SOOP", status.Text);
                                Assert.True(status.ActualWidth > 25);
                                Assert.True(status.TranslatePoint(new Point(), header).X > 0);
                            }
                        }
                        finally { dialog.Close(); }
                    }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    window.SyncToolbarPanel.Children.OfType<Button>().Single(b => Equals(b.Content, "일괄 관리 · 상세"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await inspect.Task;
                    Assert.True(window.SyncToolbarPanel.IsVisible);
                    Assert.True(slot.SyncStatusPopup.IsOpen);
                    Assert.False(window.NormalToolbarPanel.IsVisible);
                    var custom = new ShortcutSettings { SyncModeKey = ShortcutKey.Create(0x75, "F6") };
                    typeof(MainWindow).GetMethod("ApplyShortcutSettings", flags)!.Invoke(window, [custom]);
                    window.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(window)!, 0, System.Windows.Input.Key.F6)
                        { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                    Assert.True(window.NormalToolbarPanel.IsVisible);
                    window.SyncButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    typeof(Window).GetMethod("OnDeactivated", flags)!.Invoke(window, [EventArgs.Empty]);
                    Assert.True(window.NormalToolbarPanel.IsVisible);
                }
                finally { DesktopCleanup.Close(window); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [Fact]
    public async Task QuickStartRestartFocusAndUndo()
    {
        var dir = Directory.CreateTempSubdirectory();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var lifetime = new CancellationTokenSource();
        var failFirst = false;
        var server = Task.Run(async () =>
        {
            try
            {
                while (true) _ = RestoreExperimentTests.Respond(await listener.AcceptTcpClientAsync(lifetime.Token), Volatile.Read(ref failFirst));
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var storage = new PresetStorageService(dir.FullName);
            await desktop.Run(async () =>
            {
                MainWindow Open()
                {
                    var w = new MainWindow(new WebViewProfileService(dir.FullName), storage);
                    ((ContentControl)w.FindName("ExplorerHost")).Content = null;
                    TestWindowHost.ShowHidden(w);
                    return w;
                }
                var window = Open();
                try
                {
                    object? Call(string name, params object?[] args) =>
                        typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
                    bool CanSave() => (bool)typeof(MainWindow).GetProperty("CanSaveSession",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
                    Grid Grid() => (Grid)window.FindName("SlotsGrid");
                    StreamSlotView[] Slots() => ((Canvas)Grid().Children[0]).Children.OfType<StreamSlotView>().ToArray();
                    void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WorkspacePreset Capture() => (WorkspacePreset)Call("CaptureWorkspace", "test", "test")!;
                    var buttons = ((WrapPanel)((StackPanel)Grid().Children[0]).Children[1]).Children.OfType<Button>().ToArray();
                    Assert.Equal(new[] { "1화면", "2분할", "2×2", "직접 만들기" }, buttons.Select(b => b.Content));
                    buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var slots = Slots();
                    Assert.Equal(4, slots.Length);
                    foreach (var slot in slots)
                    {
                        await slot.NavigateAsync($"http://{listener.LocalEndpoint}/{slot.SlotId}", $"channel {slot.SlotId}");
                        slot.SetVolumePercentSilently(slot.SlotId * 12);
                    }
                    Call("SelectSlot", slots[3]);
                    Call("ApplyShortcutSettings", new ShortcutSettings().With(ShortcutAction.FocusView, ShortcutKey.Create('Q', "Q")));
                    DesktopCleanup.Close(window);
                    await Task.Delay(800);
                    Assert.Equal(4, storage.LoadAppState()!.LastSession!.Slots.Count(s => s.StreamUrl != "about:blank"));
                    window = Open();
                    slots = Slots();
                    Assert.Equal(4, slots.Length);
                    await WaitUntil(CanSave);
                    var starts = new int[4];
                    foreach (var slot in slots)
                        ((WebView2)slot.FindName("Browser")).CoreWebView2.NavigationStarting += (_, _) => starts[slot.SlotId - 1]++;
                    var sync = new SyncGroupPreset { MinimumSafetyDelayMs = 4200, Members =
                        [new SyncMemberPreset { SlotId = 1, ManualDelayMs = 500 }, new SyncMemberPreset { SlotId = 4, ManualDelayMs = -300 }] };
                    await (Task)Call("ApplySyncPresetAsync", sync, CancellationToken.None)!;
                    var before = Capture();
                    Call("OnSlotKeyStateChanged", (int)'Q', true);
                    Assert.True(slots[3].Width > slots[0].Width);
                    await ((WebView2)slots[1].FindName("Browser")).CoreWebView2.ExecuteScriptAsync(
                        "document.dispatchEvent(new PointerEvent('pointerdown',{button:0}))");
                    await WaitUntil(() => slots[1].Width > slots[3].Width);
                    Assert.True(slots[1].Width > slots[3].Width);
                    Call("OnSlotKeyStateChanged", 27, true);
                    Assert.Equal(slots[1].Width, slots[3].Width);
                    Call("SetRemoveModeActive", true);
                    Call("OnSlotKeyStateChanged", (int)'Q', true);
                    Assert.Equal(slots[1].Width, slots[3].Width);
                    Call("SetRemoveModeActive", false);
                    Call("ToggleSyncMode");
                    Call("OnSlotKeyStateChanged", (int)'Q', true);
                    Assert.Equal(slots[1].Width, slots[3].Width);
                    Call("ExitSyncMode");
                    Call("SetSwapModeActive", true);
                    Call("OnSlotKeyStateChanged", (int)'Q', true);
                    Assert.Equal(slots[1].Width, slots[3].Width);
                    Call("SetSwapModeActive", false);
                    Click("FocusViewButton");
                    Assert.True(slots[1].Width > slots[3].Width);
                    Click("FocusViewButton");
                    await Task.Delay(150);
                    Assert.All(starts, n => Assert.Equal(0, n));
                    Call("SelectSlot", slots[3]);
                    Call("LayoutCardPresenter_CardChosen", null, null);
                    Assert.Equal(slots, Slots());
                    await (Task)Call("ApplyRemovalAsync", new[] { 1, 3 }, RuntimeLayout.Grid(2))!;
                    Assert.Equal(new[] { slots[1], slots[3] }, Slots());
                    slots[1].SetVolumePercentSilently(99);
                    Click("UndoLayoutButton");
                    await WaitUntil(CanSave);
                    Assert.Equal(slots, Slots());
                    Assert.Equal(new[] { 2, 0, 2, 0 }, starts);
                    var after = Capture();
                    Assert.Equal(before.LayoutId, after.LayoutId);
                    Call("FlushAppStateSave");
                    Assert.Equal(4, storage.LoadAppState()!.SelectedSlotId);
                    Assert.Equal(before.Slots.Select(State), after.Slots.Select(State));
                    Assert.Equal(before.Sync.MinimumSafetyDelayMs, after.Sync.MinimumSafetyDelayMs);
                    Assert.Equal(before.Sync.Members.Select(m => (m.SlotId, m.ManualDelayMs)),
                        after.Sync.Members.Select(m => (m.SlotId, m.ManualDelayMs)));
                    await (Task)Call("ApplyDirectLayoutAsync", RuntimeLayout.Grid(2))!;
                    Assert.Contains(slots[3], Slots());
                    var player = ((WebView2)slots[3].FindName("Browser")).CoreWebView2;
                    await player.ExecuteScriptAsync("""
                        const field = document.body.appendChild(document.createElement('input'));
                        field.focus();
                        field.dispatchEvent(new KeyboardEvent('keydown',{code:'KeyZ',ctrlKey:true,bubbles:true}));
                        """);
                    await Task.Delay(150);
                    Assert.Equal(2, Slots().Length);
                    await player.ExecuteScriptAsync("""
                        document.querySelector('input').remove();
                        document.dispatchEvent(new KeyboardEvent('keydown',{code:'KeyZ',ctrlKey:true}));
                        """);
                    await WaitUntil(() => Slots().Length == 4 && CanSave());
                    Assert.Equal(0, starts[3]);
                    await (Task)Call("ApplyDirectLayoutAsync", RuntimeLayout.Grid(2))!;
                    await (Task)Call("ApplyDirectLayoutAsync", RuntimeLayout.Grid(4))!;
                    Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("UndoLayoutButton")).Visibility);
                    await (Task)Call("ApplyDirectLayoutAsync", RuntimeLayout.Grid(2))!;
                    Assert.True(await (Task<bool>)Call("ApplyWorkspaceAsync", before, true)!);
                    Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("UndoLayoutButton")).Visibility);

                    await (Task)Call("ApplyRemovalAsync", new[] { 4 }, RuntimeLayout.Grid(3))!;
                    window.UpdateLayout();
                    Call("SelectSlot", slots[2]);
                    var remaining = slots[..3];
                    static Rect Bounds(StreamSlotView s) => new(Canvas.GetLeft(s), Canvas.GetTop(s), s.Width, s.Height);
                    var positions = remaining.Select(Bounds).ToArray();
                    var browsers = remaining.Select(s => s.Browser.CoreWebView2).ToArray();
                    var urls = remaining.Select(s => s.CurrentUrl).ToArray();
                    void EnterFocus()
                    {
                        Click("FocusViewButton");
                        Assert.Equal("집중 해제", window.FocusViewButton.Content);
                        Assert.Equal(Visibility.Collapsed, window.UndoLayoutButton.Visibility);
                        Assert.True(slots[2].Width > slots[0].Width);
                        Assert.All(remaining[..2], s => Assert.Equal(Bounds(slots[2]).Left, Bounds(s).Right, 6));
                    }
                    void AssertFocusExited()
                    {
                        Assert.Equal(Visibility.Visible, window.UndoLayoutButton.Visibility);
                        Assert.Equal("집중 보기", window.FocusViewButton.Content);
                        Assert.Equal(remaining, Slots());
                        Assert.Equal(positions, Slots().Select(Bounds));
                        Assert.Equal(browsers, Slots().Select(s => s.Browser.CoreWebView2));
                        Assert.Equal(urls, Slots().Select(s => s.CurrentUrl));
                        Assert.Equal("about:blank", slots[3].CurrentUrl);
                    }
                    EnterFocus();
                    Call("SetRemoveModeActive", true);
                    await browsers[2].ExecuteScriptAsync("""
                        document.dispatchEvent(new KeyboardEvent('keydown',{code:'KeyZ',ctrlKey:true}));
                        """);
                    await WaitUntil(() => Equals("집중 보기", window.FocusViewButton.Content));
                    AssertFocusExited();
                    EnterFocus();
                    Click("FocusViewButton");
                    AssertFocusExited();
                    EnterFocus();
                    Call("OnSlotKeyStateChanged", (int)'Q', true);
                    AssertFocusExited();
                    EnterFocus();
                    Call("OnSlotKeyStateChanged", ShortcutSettings.VkEscape, true);
                    AssertFocusExited();

                    bool explorerFocused = true;
                    Func<bool> isCurrentBrowser = () => explorerFocused;
                    Task ExplorerUndo(Task<bool> check) => (Task)Call("TryUndoAfterCheckAsync", check, isCurrentBrowser)!;

                    // The address bar takes focus after the DOM allows undo but before the UI continuation.
                    var allowed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var delayedUndo = ExplorerUndo(allowed.Task);
                    allowed.SetResult(true);
                    explorerFocused = false;
                    await delayedUndo;
                    AssertFocusExited();
                    explorerFocused = true;

                    // Complete the explorer DOM check only after the user has changed focus.
                    EnterFocus();
                    var check = new TaskCompletionSource<bool>();
                    var pending = ExplorerUndo(check.Task);
                    Click("FocusViewButton");
                    check.SetResult(true);
                    await pending;
                    AssertFocusExited();

                    EnterFocus();
                    check = new TaskCompletionSource<bool>();
                    pending = ExplorerUndo(check.Task);
                    Click("FocusViewButton");
                    EnterFocus();
                    check.SetResult(true);
                    await pending;
                    Assert.Equal("집중 해제", window.FocusViewButton.Content);
                    await ExplorerUndo(Task.FromResult(false));
                    Assert.Equal("집중 해제", window.FocusViewButton.Content);
                    await ExplorerUndo(Task.FromResult(true));
                    AssertFocusExited();
                    Click("UndoLayoutButton");
                    await WaitUntil(CanSave);
                    Assert.Equal(slots, Slots());
                    Assert.Equal(before.Slots.Select(State), Capture().Slots.Select(State));

                    await (Task)Call("ApplyRemovalAsync", new[] { 1, 3 }, RuntimeLayout.Grid(2))!;
                    Volatile.Write(ref failFirst, true);
                    Click("UndoLayoutButton");
                    await WaitUntil(CanSave);
                    Assert.Equal(new[] { 1 }, slots.Where(s => ((Border)s.FindName("RestoreFailure")).IsVisible)
                        .Select(s => s.SlotId));
                    Assert.Equal(before.Slots.Select(State), Capture().Slots.Select(State));
                }
                finally
                {
                    if (window.IsVisible) DesktopCleanup.Close(window);
                }
            });
        }
        finally
        {
            lifetime.Cancel();
            await server;
            DesktopCleanup.Delete(dir);
        }
    }

    private static object State(WorkspaceSlot s) => (s.SlotId, s.ProfileGroupId, s.StreamName, s.StreamUrl, s.VolumePercent);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }
}

internal static class DesktopCleanup
{
    internal static void Close(MainWindow window)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var slots = (IEnumerable<StreamSlotView>)typeof(MainWindow).GetField("_slots", flags)!.GetValue(window)!;
        var explorer = (ExplorerPanel)typeof(MainWindow).GetField("_explorerPanel", flags)!.GetValue(window)!;
        try { window.Close(); }
        finally
        {
            foreach (var browser in slots.Select(s => s.Browser).Append(explorer.Browser))
                browser.Dispose();
        }
    }

    internal static void Delete(DirectoryInfo dir)
    {
        for (var i = 0; ; i++)
        {
            try { dir.Delete(true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i >= 60)
                {
                    Console.Error.WriteLine($"Temporary directory cleanup failed: {dir.FullName}: {ex.Message}");
                    return;
                }
                Thread.Sleep(100);
            }
        }
    }
}
