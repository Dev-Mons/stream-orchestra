using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class StreamBatchWindowTests(DesktopDispatcher desktop)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FailedNavigationAndRecreationClearWebEditing(bool useExplorer) => WithWindow(async (window, explorer) =>
    {
        typeof(ExplorerPanel).GetProperty(nameof(ExplorerPanel.CurrentUrl))!.SetValue(explorer, "about:blank");
        window.ExplorerHost.Content = explorer;
        var choices = (StackPanel)window.SlotsGrid.Children[0];
        Click((Button)((WrapPanel)choices.Children[1]).Children[0]);
        var slot = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().Single();
        await Until(() => slot.IsBrowserInitialized && explorer.IsBrowserInitialized && !explorer.InitializationOverlay.IsVisible);

        UserControl owner = useExplorer ? explorer : slot;
        WebView2 Browser() => useExplorer ? explorer.Browser : slot.Browser;
        bool Editing() => useExplorer ? explorer.EditingText : slot.EditingText;
        var original = Browser();
        var core = original.CoreWebView2;
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
        core.NavigateToString("<input>");
        Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await core.ExecuteScriptAsync("""
            const input = document.querySelector('input');
            input.focus();
            input.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
            """);
        await Until(Editing);
        Assert.False(Press(original, Key.M));

        bool? editingAtStart = null;
        core.NavigationStarting += (_, e) =>
        {
            editingAtStart = Editing();
            e.Cancel = true;
        };
        loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        core.Navigate("https://cancelled.example/");
        Assert.False(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(editingAtStart);
        Assert.False(Editing());
        Assert.True(Press(original, Key.M));

        await core.ExecuteScriptAsync("chrome.webview.postMessage({type:'editing-text',editing:true})");
        await Until(Editing);
        var recreate = (Task)owner.GetType().GetMethod("RecreateBrowserAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(owner, null)!;
        var editingBeforeNewDocument = Editing();
        await recreate.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(editingBeforeNewDocument);
        Assert.NotSame(original, Browser());
        Assert.False(Editing());
        Assert.True(Press(Browser(), Key.M));
    });

    [Fact]
    public Task PreviewRequiresFreshApprovalAndCancelDoesNotExecute() => desktop.Run(() =>
    {
        var calls = 0;
        SlotRuntimeState[] slots = [new(1, "기존 방송", "https://old.example/", false, "A"),
            new(2, "Empty", "about:blank", false, "A")];
        var dialog = TestWindowHost.ShowHidden(new StreamBatchDialog(RuntimeLayout.Grid(2), slots, [],
            1, "example.com", true, (_, _, _) => { calls++; throw new Exception(); }));
        try
        {
            Assert.Equal(1, dialog.Target.SelectedIndex);
            Assert.True(dialog.Confirm.IsVisible);
            Assert.False(dialog.Submit.IsEnabled);
            Assert.Contains("기존 방송", Assert.IsType<BatchRow>(dialog.Preview.Items[0]).Description);
            dialog.Confirm.IsChecked = true;
            Assert.True(dialog.Submit.IsEnabled);
            dialog.Addresses.Text = "new.example.com";
            Assert.False(dialog.Submit.IsEnabled);
            dialog.Target.SelectedIndex = 2;
            Assert.False(dialog.Confirm.IsVisible);
            Assert.True(dialog.Submit.IsEnabled);

            dialog.Addresses.Text = "invalid text\nhttps://example.org/1\n" +
                string.Join("\n", Enumerable.Range(1, 17).Select(i => $"https://example.org/{i}"));
            Assert.False(dialog.Target.IsEnabled);
            Assert.Contains("정상 16", dialog.Summary.Text);
            Assert.Contains("중복 1", dialog.Summary.Text);
            Assert.Contains("잘못된 주소 1", dialog.Summary.Text);
            Assert.Contains("16칸 초과 1", dialog.Summary.Text);
            Assert.False(dialog.Submit.IsEnabled);
            Assert.True(dialog.Cancel.IsCancel);
            Click(dialog.Cancel);
            Assert.False(dialog.IsVisible);
            Assert.Equal(0, calls);
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task TextInputKeepsKeysAndNarrowToolbarKeepsThreeTopLevelItems() => WithWindow(async (window, _) =>
    {
        var editor = new TextBox();
        window.ExplorerHost.Content = editor;
        window.UpdateLayout();
        foreach (var key in new[] { Key.F7, Key.F8, Key.M, Key.F, Key.S, Key.Tab, Key.LeftAlt, Key.LeftCtrl, Key.LeftShift })
            Assert.False(Press(editor, key));
        Assert.True(window.NormalToolbarPanel.IsVisible);
        Assert.True(window.ExplorerHost.IsVisible);
        window.SyncButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.SyncToolbarPanel.IsVisible);
        Assert.False(Press(editor, Key.Escape));
        Assert.True(window.SyncToolbarPanel.IsVisible);
        Assert.True(Press(window, Key.Escape));

        window.QualityResultsMenu.Visibility = window.UndoLayoutButton.Visibility = Visibility.Visible;
        foreach (var width in new[] { 920, 1100 })
        {
            window.Width = width;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var items = window.NormalToolbarPanel.Children.OfType<Menu>().Single().Items.Cast<MenuItem>().ToArray();
            Assert.Equal(3, items.Length);
            Assert.Contains(window.OpenBatchMenu, items[1].Items.Cast<object>());
            Assert.Contains(window.MoveStreamMenu, items[1].Items.Cast<object>());
            Assert.All(items, item =>
            {
                Assert.True(item.ActualWidth > 30);
                Assert.Equal(items[0].TranslatePoint(new Point(), window).Y, item.TranslatePoint(new Point(), window).Y);
                Assert.True(item.TranslatePoint(new Point(item.ActualWidth, 0), window).X <=
                    window.RecordingButton.TranslatePoint(new Point(), window).X);
            });
        }

        await InspectModal<StreamBatchDialog>(window, () => Assert.True(Press(window, Key.F7)), dialog =>
        {
            Assert.True(dialog.Addresses.AcceptsReturn);
            Click(dialog.Cancel);
        });
    });

    [Fact]
    public Task ExistingShortcutBindingsTakePriorityOverBatchAndMove() => WithWindow(async (window, _) =>
    {
        Assert.Empty(window.OpenBatchMenu.InputGestureText);
        Assert.Empty(window.MoveStreamMenu.InputGestureText);
        Assert.True(Press(window, Key.F7));
        Assert.True(window.SyncToolbarPanel.IsVisible);
        Assert.True(Press(window, Key.F8));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(window.OwnedWindows.Cast<Window>());
    }, new ShortcutSettings
    {
        SyncModeKey = ShortcutKey.Create(KeyInterop.VirtualKeyFromKey(Key.F7), "F7"),
        MuteAllKey = ShortcutKey.Create(KeyInterop.VirtualKeyFromKey(Key.F8), "F8")
    });

    [Fact]
    public Task ExplorerMultilinePasteIsPreviewedAndSingleLinePasteStaysNative() => WithWindow(async (window, explorer) =>
    {
        var address = explorer.ExplorerUrlTextBox;
        var single = Paste("https://example.com/1\r\n");
        address.RaiseEvent(single);
        Assert.False(single.CommandCancelled);
        var original = address.Text;
        var multiple = Paste("https://example.com/1\r\nexample.org/2");
        await InspectModal<StreamBatchDialog>(window, () => address.RaiseEvent(multiple), dialog =>
        {
            Assert.True(multiple.CommandCancelled);
            Assert.Equal(2, dialog.Preview.Items.Count);
            Assert.Contains("임시 2화면", dialog.Summary.Text);
            Click(dialog.Cancel);
        });
        Assert.Equal(original, address.Text);
        Assert.IsType<StackPanel>(window.SlotsGrid.Children[0]);

        static DataObjectPastingEventArgs Paste(string input) =>
            new(new DataObject(DataFormats.UnicodeText, input), false, DataFormats.UnicodeText);
    });

    [Fact]
    public Task QuickStartSwapSaveAndRestartRestoresLastSession() => WithLoopback(async url =>
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                MainWindow Open()
                {
                    var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                    window.ExplorerHost.Content = null; // Keep the walkthrough on the local video server.
                    return TestWindowHost.ShowHidden(window);
                }

                var first = Open();
                try
                {
                    Assert.Equal("Stream Orchestra", first.Title);
                    var start = Assert.IsType<StackPanel>(first.SlotsGrid.Children[0]);
                    var cards = Assert.Single(start.Children.OfType<WrapPanel>()).Children.OfType<Button>().ToArray();
                    Assert.Equal(["1화면", "2분할", "2×2", "직접 만들기"], cards.Select(b => b.Content.ToString()));
                    Click(cards[1]);
                    Assert.Equal("2화면 · 2분할", first.LayoutPickerButton.Content);
                    Assert.Equal("1번 화면(그룹 A)을 선택했습니다.", first.StatusTextBlock.Text);
                    Click(first.ToggleExplorerButton);
                    Assert.Equal("탐색 패널을 숨겼습니다.", first.StatusTextBlock.Text);
                    await InspectModal<StreamBatchDialog>(first, () => Assert.True(Press(first, Key.F7)), batch =>
                    {
                        batch.Addresses.Text = $"{url}/2\n{url}/3";
                        Click(batch.Submit);
                    }, submitted: true);
                    Assert.Equal("방송 2개 열림 · 실패 또는 중지 0개", first.StatusTextBlock.Text);
                    await InspectModal<MoveStreamDialog>(first, () => Assert.True(Press(first, Key.F8)), move =>
                    {
                        Assert.Equal("교체", move.Submit.Content);
                        Click(move.Submit);
                    });
                    await Until(() => first.StatusTextBlock.Text == "1번과 2번 방송의 위치를 서로 바꿨습니다.");

                    var preset = Assert.IsType<MenuItem>(first.SharePresetMenu.Parent);
                    var save = preset.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "다른 이름으로 저장"));
                    await InspectModal<SavePresetDialog>(first, () => save.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), dialog =>
                    {
                        Assert.Equal("프리셋 저장", dialog.Title);
                        dialog.PresetNameTextBox.Text = "합방";
                        dialog.PresetNameTextBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                            PresentationSource.FromVisual(dialog)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                    });
                    Assert.Equal("'합방' 프리셋을 저장했습니다.", first.StatusTextBlock.Text);
                    var saved = Assert.Single(new PresetStorageService(dir.FullName).LoadWorkspaces());
                    Assert.Equal($"{url}/3", saved.Slots.Single(s => s.SlotId == 1).StreamUrl);
                    Assert.Equal($"{url}/2", saved.Slots.Single(s => s.SlotId == 2).StreamUrl);
                }
                finally { DesktopCleanup.Close(first); }

                var restored = Open();
                try
                {
                    await Until(() => restored.StatusTextBlock.Text.StartsWith("마지막 세션을 복원했습니다.", StringComparison.Ordinal));
                    Assert.Equal("2화면 · 2분할", restored.LayoutPickerButton.Content);
                    Assert.False(restored.ExplorerBorder.IsVisible);
                    var slots = Assert.IsAssignableFrom<Canvas>(restored.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>();
                    Assert.Equal([$"{url}/3", $"{url}/2"], slots.OrderBy(s => s.SlotId).Select(s => s.CurrentUrl));
                    Assert.All(slots, s => Assert.True(s.HasNavigated));
                }
                finally { DesktopCleanup.Close(restored); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    });

    private static async Task WithLoopback(Func<string, Task> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var lifetime = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            try
            {
                while (true)
                    _ = RestoreExperimentTests.Respond(await listener.AcceptTcpClientAsync(lifetime.Token), failFirst: true);
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            await check($"http://{listener.LocalEndpoint}");
        }
        finally
        {
            lifetime.Cancel();
            await server;
        }
    }

    [Fact]
    public Task LoopbackFailureRetryMoveSwapCancelAndBrowserEditing() =>
        WithLoopback(url =>
            WithWindow(async (window, _) =>
            {
                var dialog = TestWindowHost.ShowHidden(new StreamBatchDialog(null, [], [], null,
                    $"{url}/2\n{url}/1\n{url}/3", false, window.ExecuteBatchAsync) { Owner = window });
                try
                {
                    Assert.Contains("임시 3화면", dialog.Summary.Text);
                    Click(dialog.Submit);
                    await Until(() => dialog.RetryPanel.IsVisible && dialog.Submit.IsEnabled);
                    var slots = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().ToArray();
                    Assert.Equal(3, slots.Length);
                    Assert.True(slots[0].HasNavigated && slots[2].HasNavigated);
                    Assert.True(window.LayoutPickerButton.IsEnabled);
                    var starts = 0;
                    foreach (var slot in new[] { slots[0], slots[2] })
                        slot.Browser.CoreWebView2.NavigationStarting += (_, _) => starts++;
                    var retry = Assert.Single(dialog.Corrections.Children.OfType<TextBox>());
                    Assert.Equal($"{url}/1", retry.Text);
                    retry.Text = "not valid";
                    Assert.False(dialog.Submit.IsEnabled);
                    retry.Text = $"{url}/4";
                    Click(dialog.Submit);
                    await Until(() => !dialog.IsVisible);
                    Assert.Equal(0, starts);
                    Assert.Equal($"{url}/4", slots[1].CurrentUrl);
                    Assert.True(slots[1].HasNavigated);

                    await InspectModal<StreamBatchDialog>(window, () =>
                        window.OpenBatchMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), single =>
                    {
                        single.Addresses.Text = $"{url}/5";
                        Assert.Contains("선택한 칸", single.Target.Items[2].ToString());
                        single.Target.SelectedIndex = 2;
                        Assert.False(single.Submit.IsEnabled);
                        single.Confirm.IsChecked = true;
                        Assert.True(single.Submit.IsEnabled);
                        Click(single.Submit);
                    }, submitted: true);
                    Assert.Equal($"{url}/5", slots[1].CurrentUrl);
                    Assert.Equal(0, starts);

                    var browser = slots[0].Browser;
                    // Hidden windows never take OS focus. Deliver the browser's focus events explicitly.
                    Assert.Equal("true", await browser.CoreWebView2.ExecuteScriptAsync("""
                        (() => {
                          const input = document.body.appendChild(document.createElement('input'));
                          input.focus();
                          input.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
                          return document.activeElement === input && !!window.__streamOrchestraPlaybackViewportInstalled;
                        })()
                        """));
                    await Until(() => slots[0].EditingText);
                    Assert.False(Press(browser, Key.M));
                    Assert.False(Press(browser, Key.F7));
                    await browser.CoreWebView2.ExecuteScriptAsync("""
                        document.activeElement.blur();
                        document.dispatchEvent(new FocusEvent('focusout'));
                        """);
                    await Until(() => !slots[0].EditingText);

                    await InspectModal<MoveStreamDialog>(window, () => Assert.True(Press(window, Key.F8)), move =>
                    {
                        Assert.Equal(2, move.SourceSlot.SlotId);
                        Assert.Equal("교체", move.Submit.Content);
                        move.FromSlot.SelectedIndex = 0;
                        move.ToSlot.SelectedIndex = 1;
                        Assert.Equal(1, move.SourceSlot.SlotId);
                        Assert.Equal(3, move.TargetSlot.SlotId);
                        Assert.Contains("1번과 3번", move.Result.Text);
                        move.Close();
                    });
                    Assert.Equal(0, starts);
                    await InspectModal<MoveStreamDialog>(window, () =>
                        window.MoveStreamMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)), move =>
                    {
                        Assert.Equal(1, move.TargetSlot.SlotId);
                        Click(move.Submit);
                    });
                    await Until(() => slots[0].CurrentUrl == $"{url}/5" && slots[0].HasNavigated &&
                        slots[1].CurrentUrl == $"{url}/2" && slots[1].HasNavigated);
                    await slots[2].ClearAsync();
                    await InspectModal<MoveStreamDialog>(window, () => Assert.True(Press(window, Key.F8)), move =>
                    {
                        Assert.Equal(3, move.TargetSlot.SlotId);
                        Assert.Equal("이동", move.Submit.Content);
                        Click(move.Submit);
                    });
                    await Until(() => slots[2].CurrentUrl == $"{url}/5" && slots[2].HasNavigated &&
                        slots[0].CurrentUrl == "about:blank" && window.StatusTextBlock.Text == "1번 방송을 3번 화면으로 옮겼습니다.");
                }
                finally { dialog.Close(); }
            }));

    private async Task WithWindow(Func<MainWindow, ExplorerPanel, Task> check, ShortcutSettings? shortcuts = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var storage = new PresetStorageService(dir.FullName);
                if (shortcuts != null) storage.SaveAppState(new AppState { Shortcuts = shortcuts });
                var window = new MainWindow(new WebViewProfileService(dir.FullName), storage);
                var explorer = Assert.IsType<ExplorerPanel>(window.ExplorerHost.Content);
                window.ExplorerHost.Content = null;
                try
                {
                    TestWindowHost.ShowHidden(window);
                    await check(window, explorer);
                }
                finally { DesktopCleanup.Close(window); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    private static async Task InspectModal<T>(MainWindow owner, Action open, Action<T> inspect,
        bool submitted = false) where T : Window
    {
        var operation = owner.Dispatcher.InvokeAsync(async () =>
        {
            var dialog = Assert.Single(owner.OwnedWindows.OfType<T>());
            try
            {
                inspect(dialog);
                if (submitted) await Until(() => !dialog.IsVisible);
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        open();
        await operation.Task.Unwrap();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static bool Press(UIElement source, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        source.RaiseEvent(e);
        return e.Handled;
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!ready()) await Task.Delay(40, timeout.Token);
    }
}
