using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class FocusViewTests(DesktopDispatcher desktop)
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WheelKeepsMainSlotAndUpdatesOnlyHoveredVolume(bool web) => WithPlayers(async (window, main, side) =>
    {
        void Press(Key key) => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        AppState Capture() => (AppState)typeof(MainWindow).GetMethod("CaptureAppState", Private)!.Invoke(window, null)!;
        async Task Wheel(StreamSlotView slot)
        {
            if (web)
                await slot.Browser.ExecuteScriptAsync("document.dispatchEvent(new WheelEvent('wheel',{deltaY:120,ctrlKey:true}))");
            else
                slot.SlotBorder.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            await Until(() => slot.ConfiguredVolume < 100);
        }

        Press(Key.F);
        Assert.True(main.Width > side.Width);
        Assert.Equal(side.Width, Canvas.GetLeft(main), 6);
        Assert.Equal(0, Canvas.GetLeft(side));
        Press(Key.F);
        Assert.Equal(main.Width, side.Width);
        Press(Key.F);
        var changes = 0;
        side.VolumeChanged += _ => changes++;
        await Wheel(side);
        var expected = web ? 95 : 90;
        Assert.Equal(expected, side.ConfiguredVolume);
        Assert.Equal(100, main.ConfiguredVolume);
        Assert.Equal(1, changes);
        Assert.True(side.VolumeIndicatorPopup.IsOpen);
        Assert.Equal($"볼륨 {expected}%", side.VolumeIndicatorTextBlock.Text);
        var state = Capture();
        Assert.Equal(expected, state.LastSession!.Slots.Single(s => s.SlotId == side.SlotId).VolumePercent);
        Assert.Equal(main.SlotId, state.SelectedSlotId);
        Assert.True(main.Width > side.Width);

        await side.Browser.ExecuteScriptAsync("document.dispatchEvent(new PointerEvent('pointerdown',{button:0}))");
        await Until(() => side.Width > main.Width);
        Assert.Equal(main.Width, Canvas.GetLeft(side), 6);
        Assert.Equal(0, Canvas.GetLeft(main));
        Press(Key.Escape);
        Assert.Equal(main.Width, side.Width);
        await Wheel(main);
        Assert.Equal(main.SlotId, Capture().SelectedSlotId);
    });

    [Fact]
    public Task PlayerDragDuringPromotionDoesNotSelectText() => WithPlayers(async (window, main, side) =>
    {
        var core = side.Browser.CoreWebView2;
        Task MouseInput(string type, int x, int buttons) => core.CallDevToolsProtocolMethodAsync(
            "Input.dispatchMouseEvent", $$"""
                {"type":"{{type}}","x":{{x}},"y":10,"button":"left","buttons":{{buttons}},"clickCount":1}
                """);

        // Use Chromium's default text selection, including the movement while the button is held.
        await MouseInput("mousePressed", 2, 1);
        await MouseInput("mouseMoved", 80, 1);
        await MouseInput("mouseReleased", 80, 0);
        Assert.Equal("false", await core.ExecuteScriptAsync("window.getSelection().isCollapsed"));
        window.FocusViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(side.Width > main.Width);
        await main.Browser.ExecuteScriptAsync("document.dispatchEvent(new PointerEvent('pointerdown',{button:0}))");
        await Until(() => main.Width > side.Width);
        await MouseInput("mousePressed", 2, 1);
        await Until(() => side.Width > main.Width);
        await MouseInput("mouseMoved", 80, 1);
        await MouseInput("mouseReleased", 80, 0);
        Assert.Equal("0", await core.ExecuteScriptAsync("window.getSelection().rangeCount"));
    });

    [Fact]
    public Task FocusSwitchClearsBothSelectionsWithoutConsumingControls() => WithPlayers(async (window, main, side) =>
    {
        window.FocusViewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(main.Width > side.Width);
        foreach (var slot in new[] { main, side })
            Assert.Equal("1", await slot.Browser.ExecuteScriptAsync("""
                window.getSelection().selectAllChildren(document.body);
                window.getSelection().rangeCount
                """));

        var prevented = await side.Browser.ExecuteScriptAsync("""
            const player = document.querySelector('div');
            const down = new PointerEvent('pointerdown',{button:0,bubbles:true,cancelable:true});
            player.dispatchEvent(down);
            const select = new Event('selectstart',{bubbles:true,cancelable:true});
            player.dispatchEvent(select);
            [down.defaultPrevented,select.defaultPrevented]
            """);
        await Until(() => side.Width > main.Width);
        foreach (var slot in new[] { main, side })
            Assert.Equal("0", await slot.Browser.ExecuteScriptAsync("window.getSelection().rangeCount"));
        Assert.Equal("[false,true]", prevented);
        Assert.Equal("[true,true,true]", await side.Browser.ExecuteScriptAsync("""
            player.dispatchEvent(new PointerEvent('pointerup',{bubbles:true}));
            const input = document.querySelector('input');
            input.focus();
            [document.activeElement === input,
             input.dispatchEvent(new Event('selectstart',{bubbles:true,cancelable:true})),
             player.dispatchEvent(new Event('selectstart',{bubbles:true,cancelable:true}))]
            """));
    });

    private async Task WithPlayers(Func<MainWindow, StreamSlotView, StreamSlotView, Task> test)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await desktop.Run(async () =>
            {
                var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                try
                {
                    window.ExplorerHost.Content = null;
                    TestWindowHost.ShowHidden(window);
                    typeof(MainWindow).GetMethod("StartLayout", Private)!.Invoke(window, [2]);
                    window.UpdateLayout();
                    var slots = ((Canvas)window.SlotsGrid.Children[0]).Children.OfType<StreamSlotView>().ToArray();
                    await Until(() => slots.All(s => s.IsBrowserInitialized));
                    foreach (var slot in slots)
                        slot.Browser.NavigateToString("<div>Player</div><input>");
                    await Until(() => slots.All(s => s.HasNavigated));
                    await test(window, slots[0], slots[1]);
                }
                finally { DesktopCleanup.Close(window); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(25, timeout.Token);
    }
}
