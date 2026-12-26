using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using StreamOrchestra.App;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class ChannelLibraryWindowTests(DesktopDispatcher desktop) : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    private ChannelLibrary Load() => new(new FavoriteStorageService(dir.FullName));
    public void Dispose() => DesktopCleanup.Delete(dir);

    [Fact]
    public Task OpenChannelAlertFollowsWindowAndResizedContent() => desktop.Run(async () =>
    {
        var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
        window.ExplorerHost.Content = null;
        try
        {
            TestWindowHost.ShowHidden(window);
            window.Top = SystemParameters.WorkArea.Top + 30;
            window.Height = 600;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var popup = window.ChannelAlert;
            window.ChannelAlertText.Text = "방송 시작 · 지금 열기";
            popup.IsOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            // WPF may clamp the initial popup to a monitor. Check its actual screen anchor after each move.
            Point Anchor() => window.MainContentGrid.PointToScreen(new Point(popup.HorizontalOffset, popup.VerticalOffset));
            void AssertPosition()
            {
                var actual = popup.Child.PointToScreen(new Point());
                var expected = Anchor();
                Assert.True((actual - expected).Length <= 1, $"Expected {expected}, actual {actual}");
            }
            var first = Anchor();
            window.Left -= 30;
            window.Top += 50;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Anchor().Y > first.Y);
            AssertPosition();

            var moved = Anchor();
            window.MainContentGrid.Margin = new Thickness(0, 20, 0, 0);
            window.Height += 30;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Anchor().Y > moved.Y);
            AssertPosition();
            foreach (var state in new[] { WindowState.Maximized, WindowState.Normal })
            {
                window.WindowState = state;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal(state, window.WindowState);
                AssertPosition();
            }
            Assert.True(popup.IsOpen);
            Assert.Equal(16, popup.HorizontalOffset);
        }
        finally { DesktopCleanup.Close(window); }
    });

    [Fact]
    public Task OfflineEditingOrderingGroupsAndManualOpenWorkWhileChecksFail() => desktop.Run(async () =>
    {
        var library = Load();
        var monitor = new ChannelMonitor(library, (_, _) => throw new HttpRequestException(), new ChannelClock());
        var dialog = TestWindowHost.ShowHidden(new ChannelLibraryDialog(library, monitor, () => [],
            () => _ = monitor.RefreshAsync(true, default)));
        try
        {
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            foreach (var id in new[] { "first", "second", "third" })
            {
                dialog.Address.Text = id;
                Click(dialog.SaveEntry);
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog.UpdateLayout();
            Assert.Equal(3, dialog.Rows.Items.Count);
            Assert.False(dialog.OpenLive.IsEnabled);
            Assert.True(dialog.Rows.ActualHeight > 80);
            Assert.True(dialog.OpenLive.TranslatePoint(new Point(dialog.OpenLive.ActualWidth, 0), dialog).X < dialog.ActualWidth);
            Assert.Contains(Descendants<TextBlock>(dialog.Rows), b => b.Text.Contains("확인 지연"));
            var alert = Descendants<CheckBox>(dialog.Rows).First();
            alert.IsChecked = true;
            alert.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Assert.True(Load().AlertsEnabled(library.Favorites[0]));
            dialog.Rows.SelectedIndex = 1;
            Click(dialog.Up);
            Click(dialog.Edit);
            dialog.LabelInput.Text = "두 번째";
            Click(dialog.SaveEntry);
            dialog.Rows.SelectedIndex = 2;
            Click(dialog.Remove);
            Assert.Equal(["두 번째", "first"], Load().Favorites.Select(f => f.Name));
            dialog.GroupName.Text = "대회";
            Click(dialog.CreateGroup);
            dialog.Rows.SelectAll();
            Click(dialog.AddTo);
            Assert.Equal(2, Load().Members("대회").Count);
            dialog.Destination.SelectedItem = ChannelLibrary.Waiting;
            dialog.Rows.SelectedIndex = 0;
            Click(dialog.AddTo);
            Assert.Equal("두 번째", Load().Members(ChannelLibrary.Waiting).Single().Name);
            dialog.Rows.SelectedIndex = 0;
            Click(dialog.OpenSelected);
            Assert.Equal("https://play.sooplive.com/second", dialog.Addresses.Single());
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public Task SettingsLiveGroupOpensBatchPreviewWithoutStartingNavigation() => desktop.Run(async () =>
    {
        var library = Load();
        foreach (var id in new[] { "one", "two", "three" }) library.SaveChannel(null, id, id);
        library.CreateGroup("합방");
        library.Add("합방", library.Favorites);
        var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName))
        {
            LookupChannel = (id, _) => id switch
            {
                "two" => throw new TimeoutException(),
                "three" => Task.FromResult<string?>(null),
                _ => Task.FromResult<string?>(SoopChannel.Play(id) + "/123")
            }
        };
        window.ExplorerHost.Content = null;
        try
        {
            TestWindowHost.ShowHidden(window);
            var inspect = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Assert.Single(window.OwnedWindows.OfType<ChannelLibraryDialog>());
                try
                {
                    dialog.CurrentGroup.SelectedItem = "합방";
                    Assert.Contains("방송 중 1", dialog.Summary.Text);
                    Assert.True(dialog.OpenLive.IsEnabled);
                    Click(dialog.OpenLive);
                }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            var preview = window.Dispatcher.InvokeAsync(() =>
            {
                var batch = Assert.Single(window.OwnedWindows.OfType<StreamBatchDialog>());
                try
                {
                    Assert.Equal("https://play.sooplive.com/one/123", batch.Addresses.Text);
                    Assert.Single(batch.Preview.Items);
                }
                finally { batch.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            window.ChannelsMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await inspect.Task;
            await preview.Task;
            Assert.IsType<StackPanel>(window.SlotsGrid.Children[0]);
        }
        finally { DesktopCleanup.Close(window); }
    });

    [Fact]
    public Task AlertClickOpensOnceInEmptySlotAndReconnectDoesNotNotifyAgain() => desktop.Run(async () =>
    {
        var library = Load();
        library.SetAlerts([library.SaveChannel(null, "합방 참가자", "one")], true);
        RuntimeLayout.Start(new LayoutPresetService(dir.FullName), 1);
        var clock = new ChannelClock();
        const string url = "https://play.sooplive.com/one/123";
        var state = 0;
        var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName))
        {
            ChannelClock = clock,
            LookupChannel = (_, _) => state switch
            {
                0 => Task.FromResult<string?>(null),
                1 => Task.FromResult<string?>(url),
                _ => throw new HttpRequestException()
            }
        };
        window.ExplorerHost.Content = null;
        try
        {
            TestWindowHost.ShowHidden(window);
            var slot = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().Single();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!slot.IsBrowserInitialized) await Task.Delay(30, timeout.Token);
            var core = slot.Browser.CoreWebView2;
            var requests = 0;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (e.Request.Uri == url) requests++;
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream("<html>ok</html>"u8.ToArray()),
                    200, "OK", "Content-Type: text/html");
            };
            Assert.Empty(window.ChannelAlertText.Text);
            state = 1;
            clock.Advance();
            await window.RefreshChannelsAsync();
            Assert.Contains("합방 참가자", window.ChannelAlertText.Text);
            Click(window.OpenChannelAlert);
            while (!slot.HasNavigated || slot.CurrentUrl != url) await Task.Delay(30, timeout.Token);
            state = 2;
            clock.Advance();
            await window.RefreshChannelsAsync();
            state = 1;
            clock.Advance();
            await window.RefreshChannelsAsync();
            Assert.Empty(window.ChannelAlertText.Text);
            Assert.Equal(1, requests);
        }
        finally { DesktopCleanup.Close(window); }
    });

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled, button.Content.ToString());
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T node) yield return node;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
