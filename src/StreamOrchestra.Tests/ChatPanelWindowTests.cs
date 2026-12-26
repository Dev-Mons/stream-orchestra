using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using StreamOrchestra.App;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class ChatPanelWindowTests(DesktopDispatcher desktop)
{
    // Offline pages exercise real WebView2 window.open, opener, storage and video playback.
    private const string Player = """
        <video muted autoplay playsinline></video>
        <li><a id="popout_chat" href="javascript:;">Chat</a></li>
        <script>
        window.liveView = {LiveViewInfo:{livePlayerInfo:{isChatConnected:true}, nBroadNo:123, szBjId:'same'}};
        const canvas = document.createElement('canvas');
        setInterval(() => canvas.getContext('2d').fillRect(0,0,10,10), 40);
        document.querySelector('video').srcObject = canvas.captureStream(25);
        document.querySelector('#popout_chat').onclick = () => {
            if (window.chatOpen) return;
            const popup = window.open(location.pathname + '?vtype=chat', 'popup_chat_123', 'width=500,height=760');
            if (popup) window.chatOpen = true;
        };
        </script>
        """;

    private const string Popup = """
        <div id="chat_area"></div><input>
        <script>
        window.isChatPopup = true;
        window.opener.popChat = window.liveView = {Chat:{}};
        document.querySelector('#chat_area').textContent = window.opener.localStorage.account;
        window.onbeforeunload = () => { window.opener.chatOpen = false; };
        </script>
        """;

    private sealed class LiveSoopFactAttribute : FactAttribute
    {
        public LiveSoopFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STREAM_CHAT_LIVE_URL")))
                Skip = "Set STREAM_CHAT_LIVE_URL to a public SOOP live player to test the current site.";
        }
    }

    [LiveSoopFact]
    public async Task PublicSoopPopupWhenLiveUrlIsProvided()
    {
        var url = Environment.GetEnvironmentVariable("STREAM_CHAT_LIVE_URL")!;
        var source = Assert.IsType<SoopChat>(SoopChat.FromPlayer(url));
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var w = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                w.ExplorerHost.Content = null;
                try
                {
                    TestWindowHost.ShowHidden(w);
                    Click((Button)((WrapPanel)((StackPanel)w.SlotsGrid.Children[0]).Children[1]).Children[0]);
                    var slot = ((Canvas)w.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().Single();
                    slot.SetMuted(true);
                    await slot.NavigateAsync(url);
                    var starts = 0;
                    slot.Browser.CoreWebView2.NavigationStarting += (_, _) => starts++;
                    for (var i = 0; i < 2; i++)
                    {
                        Click(w.ToggleChatButton);
                        var chat = await ActiveChat(w.Chat);
                        Assert.True(source.MatchesPopup(chat.CoreWebView2.Source));
                        Assert.True(chat.CoreWebView2.IsMuted);
                        await Task.Delay(1000);
                        Assert.True(chat.IsVisible, w.Chat.Message.Text);
                        Assert.Equal("true", await chat.ExecuteScriptAsync("""
                            !!(window.liveView?.Chat && window.opener.popChat === window.liveView &&
                               document.querySelector('#write_area') && !document.querySelector('video,audio'))
                            """));
                        Click(w.Chat.ClosePanel);
                        await Task.Delay(250);
                    }
                    Assert.Equal(0, starts);
                }
                finally { DesktopCleanup.Close(w); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [Fact]
    public Task FollowPinTabsAndNativeEditingStayWithTheOriginatingProfile() => WithWindow(async (w, a, b) =>
    {
        Assert.True(Press(w, Key.F9));
        var panel = w.Chat;
        var first = await ActiveChat(panel);
        Assert.True(first.CoreWebView2.IsMuted);
        Assert.Equal(a.Browser.CoreWebView2.Profile.ProfilePath, first.CoreWebView2.Profile.ProfilePath);
        Assert.Equal("\"A\"", await first.ExecuteScriptAsync("document.querySelector('#chat_area').textContent"));
        await first.ExecuteScriptAsync("document.querySelector('input').focus(); document.querySelector('input').value='A draft'");
        foreach (var key in new[] { Key.M, Key.S, Key.Tab, Key.F, Key.LeftCtrl, Key.LeftShift, Key.LeftAlt, Key.F7, Key.F8, Key.F9 })
            Assert.False(Press(first, key));
        Assert.False(Press(panel.Pin, Key.Tab));
        Assert.True(w.NormalToolbarPanel.IsVisible);
        Assert.False(w.ExplorerHost.IsVisible);
        Click(panel.Pin);
        await Select(w, b);
        Assert.Same(first, await ActiveChat(panel));
        Click(panel.Follow);
        var second = await ActiveChat(panel);
        Assert.NotSame(first, second);
        Assert.Equal(b.Browser.CoreWebView2.Profile.ProfilePath, second.CoreWebView2.Profile.ProfilePath);
        Assert.NotEqual(first.CoreWebView2.Profile.ProfilePath, second.CoreWebView2.Profile.ProfilePath);
        Assert.Equal("\"B\"", await second.ExecuteScriptAsync("document.querySelector('#chat_area').textContent"));
        Assert.Equal("\"\"", await second.ExecuteScriptAsync("document.querySelector('input').value"));
        panel.Tabs.SelectedIndex = 0;
        Assert.Same(first, await ActiveChat(panel));
        Assert.Equal("\"A draft\"", await first.ExecuteScriptAsync("document.querySelector('input').value"));
        await a.NavigateAsync("https://example.test/channel");
        Assert.Same(second, await ActiveChat(panel));
        Assert.Single(panel.Pages.Children.Cast<WebView2>());
        panel.Tabs.SelectedIndex = 0;
        Assert.Contains("분리를 지원하지", panel.Message.Text);
        Assert.True(panel.Copy.IsVisible);
        Assert.DoesNotContain(panel.Pages.Children.Cast<WebView2>(), page => page.IsVisible);
        Click(panel.ClosePanel);
        Assert.True(w.ExplorerHost.IsVisible);
        Assert.Empty(panel.Pages.Children);
    });

    [Fact]
    public Task ClosingWhileConnectingAndWrongPopupCannotReplaceThePlayer() => WithWindow(async (w, a, b) =>
    {
        var starts = 0;
        a.Browser.CoreWebView2.NavigationStarting += (_, _) => starts++;
        await a.Browser.ExecuteScriptAsync("liveView.LiveViewInfo.livePlayerInfo.isChatConnected = false");
        w.Width = 920;
        w.UpdateLayout();
        w.ChatMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Until(() => w.Chat.Pages.Children.OfType<WebView2>().Single().CoreWebView2 != null);
        Assert.True(Press(w.Chat.Follow, Key.F9));
        Assert.Empty(w.Chat.Pages.Children);
        await a.Browser.ExecuteScriptAsync("""
            liveView.LiveViewInfo.livePlayerInfo.isChatConnected = true;
            document.querySelector('#popout_chat').onclick = () => window.open('/different/123?vtype=chat');
            """);
        Assert.True(Press(w, Key.F9));
        await Until(() => w.Chat.Retry.IsVisible);
        Assert.True(w.Chat.Copy.IsVisible);
        Assert.Empty(w.Chat.Pages.Children);
        await Select(w, b);
        var chat = await ActiveChat(w.Chat);
        Assert.Equal(b.Browser.CoreWebView2.Profile.ProfilePath, chat.CoreWebView2.Profile.ProfilePath);
        Click(w.ToggleExplorerButton);
        Assert.True(w.ExplorerHost.IsVisible);
        Assert.Empty(w.Chat.Pages.Children);
        Assert.Equal(0, starts);
    });

    [Fact]
    public Task FailedPopupStaysFailedUntilExplicitRetrySourceChangeOrReset() => WithWindow(async (w, a, b) =>
    {
        const string reject = """
            document.querySelector('#popout_chat').onclick = () => window.open('/different/123?vtype=chat');
            """;
        var attempts = 0;
        a.ChatPopupRequested += _ => attempts++;
        await a.Browser.ExecuteScriptAsync(reject);
        Click(w.ToggleChatButton);
        await Until(() => w.Chat.Retry.IsVisible);
        var error = w.Chat.Message.Text;
        b.RestoreDisplayName("다른 방송의 새 제목");
        Assert.True(w.Chat.Retry.IsVisible);
        Click(w.Chat.Pin);
        await Select(w, b);
        Assert.True(w.Chat.Retry.IsVisible);
        Assert.Equal(error, w.Chat.Message.Text);
        Assert.Empty(w.Chat.Pages.Children);
        Assert.Equal(1, attempts);

        Click(w.Chat.Retry);
        await Until(() => attempts == 2 && w.Chat.Retry.IsVisible);
        await Select(w, a);
        Click(w.Chat.ClosePanel);
        Click(w.ToggleChatButton);
        await Until(() => attempts == 3 && w.Chat.Retry.IsVisible);

        await a.NavigateAsync("https://play.sooplive.com/same/456");
        var next = await ActiveChat(w.Chat);
        Assert.EndsWith("/same/456?vtype=chat", next.CoreWebView2.Source);
        Assert.Equal(4, attempts);
    });

    [Fact]
    public Task UppercaseHostWithoutSchemeOpensMatchingChat() => WithWindow(async (w, a, _) =>
    {
        await a.NavigateAsync("PLAY.SOOPLIVE.COM/same/456");
        Assert.Equal("https://play.sooplive.com/same/456", a.Browser.Source.AbsoluteUri);
        Click(w.ToggleChatButton);
        Assert.Single(w.Chat.Pages.Children);
        Assert.Equal("https://play.sooplive.com/same/456?vtype=chat", (await ActiveChat(w.Chat)).CoreWebView2.Source);
    });

    [Fact]
    public Task EditingBlocksNewHoldsButReleasesExistingOverlays() => WithWindow(async (w, a, _) =>
    {
        var editor = new TextBox();
        w.ExplorerHost.Content = editor;
        w.UpdateLayout();
        CheckEditor(editor);
        Click(w.ToggleChatButton);
        var chat = await ActiveChat(w.Chat);
        await chat.ExecuteScriptAsync("document.querySelector('input').focus()");
        CheckEditor(chat);
        Press(w, Key.LeftShift);
        Assert.True(a.SwapModePopup.IsOpen);
        Assert.False(Press(w.Chat.Pin, Key.LeftShift, release: true));
        Assert.False(a.SwapModePopup.IsOpen);

        Press(w, Key.LeftCtrl);
        Assert.True(a.RemoveSlotPopup.IsOpen);
        await a.Browser.ExecuteScriptAsync("chrome.webview.postMessage({type:'shortcut-key',keyCode:17,pressed:false})");
        await Until(() => !a.RemoveSlotPopup.IsOpen);

        void CheckEditor(UIElement input)
        {
            foreach (var (key, popup) in new[] { (Key.LeftCtrl, a.RemoveSlotPopup), (Key.LeftShift, a.SwapModePopup) })
            {
                Assert.False(Press(input, key));
                Assert.False(popup.IsOpen);
                Press(w, key);
                Assert.True(popup.IsOpen);
                Assert.False(Press(input, key, release: true));
                Assert.False(popup.IsOpen);
            }
        }
    });

    [Fact]
    public Task SidebarIconAndFocusReflectTheVisibleControls() => WithWindow(async (w, a, b) =>
    {
        var closeIcon = w.ToggleExplorerIcon.Source;
        Click(w.ToggleExplorerButton);
        var openIcon = w.ToggleExplorerIcon.Source;
        Assert.NotSame(closeIcon, openIcon);
        Click(w.ToggleExplorerButton);
        foreach (var width in new[] { 920, 979, 1100 })
        {
            w.Width = width;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            w.ChatMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(openIcon, w.ToggleExplorerIcon.Source);
            Assert.Contains("탐색 표시", w.ToggleExplorerButton.ToolTip.ToString());
            Click(w.Chat.ClosePanel);
            var expected = width < 980 ? w.ToggleExplorerButton : w.ToggleChatButton;
            Assert.True(expected.IsVisible);
            Assert.Same(expected, FocusManager.GetFocusedElement(w));
            Assert.Same(closeIcon, w.ToggleExplorerIcon.Source);
            Assert.Contains("탐색 숨김", w.ToggleExplorerButton.ToolTip.ToString());
        }
    });

    [Fact]
    public Task ReopeningChatPreservesRunningVideoSyncEditingAndNavigation() => WithWindow(async (w, a, b) =>
    {
        var sync = (StreamSyncCoordinator)typeof(MainWindow)
            .GetField("_syncCoordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
        sync.SetAudioAlignmentEnabled(false);
        Assert.True(sync.AddMember(a.SlotId));
        Assert.True(sync.AddMember(b.SlotId));
        Assert.True(sync.SetManualDelay(b.SlotId, 250));
        Assert.True(await sync.StartAsync());
        var starts = 0;
        var originals = new[] { a.Browser.CoreWebView2, b.Browser.CoreWebView2 };
        foreach (var core in originals)
        {
            core.NavigationStarting += (_, _) => starts++;
            await core.ExecuteScriptAsync("window.startTime = document.querySelector('video').currentTime");
        }
        Click(w.ToggleExplorerButton);
        Click(w.SyncButton);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(Press(w, Key.F9));
            var chat = await ActiveChat(w.Chat);
            Assert.False(Press(chat, Key.Left));
            Assert.False(Press(chat, Key.Escape));
            Assert.Equal("0", await chat.ExecuteScriptAsync("document.querySelectorAll('video,audio').length"));
            Click(w.Chat.ClosePanel);
            Assert.False(w.ExplorerBorder.IsVisible);
            Assert.True(w.SyncToolbarPanel.IsVisible);
            Assert.True(sync.IsEnabled);
            Assert.Equal(2, sync.MemberCount);
            Assert.Equal(250, sync.CapturePreset().Members.Single(m => m.SlotId == b.SlotId).ManualDelayMs);
            await Task.Delay(120);
        }
        Assert.Equal(0, starts);
        Assert.Same(originals[0], a.Browser.CoreWebView2);
        Assert.Same(originals[1], b.Browser.CoreWebView2);
        foreach (var core in originals)
            Assert.Equal("true", await core.ExecuteScriptAsync("""
                !document.querySelector('video').paused && document.querySelector('video').currentTime > window.startTime
                """));
        await sync.StopAsync();
    });

    private async Task WithWindow(Func<MainWindow, StreamSlotView, StreamSlotView, Task> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                window.ExplorerHost.Content = null;
                try
                {
                    TestWindowHost.ShowHidden(window);
                    var choices = (StackPanel)window.SlotsGrid.Children[0];
                    Click((Button)((WrapPanel)choices.Children[1]).Children[2]);
                    var slots = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().ToArray();
                    await Until(() => slots.All(s => s.IsBrowserInitialized));
                    var a = slots.Single(s => s.SlotId == 1);
                    var b = slots.Single(s => s.SlotId == 4);
                    foreach (var slot in new[] { a, b })
                    {
                        Serve(slot.Browser.CoreWebView2, Player);
                        slot.ChatPopupRequested += _ => Serve(window.Chat.Pages.Children.OfType<WebView2>().Last().CoreWebView2, Popup);
                        await slot.NavigateAsync("https://play.sooplive.com/same/123");
                        await slot.Browser.ExecuteScriptAsync($"localStorage.account = '{slot.ProfileGroupId}'");
                    }
                    await check(window, a, b);
                }
                finally { DesktopCleanup.Close(window); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    private static void Serve(CoreWebView2 core, string html)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) => e.Response = core.Environment.CreateWebResourceResponse(
            new MemoryStream(Encoding.UTF8.GetBytes(html)), 200, "OK", "Content-Type: text/html\r\nCache-Control: no-store");
    }

    private static async Task<WebView2> ActiveChat(ChatPanel panel)
    {
        await Until(() => panel.Pages.Children.OfType<WebView2>().Any(p => p.IsVisible) || panel.Retry.IsVisible);
        Assert.False(panel.Retry.IsVisible, panel.Message.Text);
        return Assert.Single(panel.Pages.Children.OfType<WebView2>().Where(p => p.IsVisible));
    }

    private static async Task Select(MainWindow window, StreamSlotView slot)
    {
        await slot.Browser.ExecuteScriptAsync("chrome.webview.postMessage({type:'slot-select'})");
        var field = typeof(MainWindow).GetField("_selectedSlot", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await Until(() => ReferenceEquals(field.GetValue(window), slot));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!ready()) await Task.Delay(40, timeout.Token);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static bool Press(UIElement element, Key key, bool release = false)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, key)
            { RoutedEvent = release ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent };
        element.RaiseEvent(args);
        return args.Handled;
    }
}
