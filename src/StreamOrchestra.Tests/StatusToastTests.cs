using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using StreamOrchestra.App;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class StatusToastTests(DesktopDispatcher desktop)
{
    [Fact]
    public async Task ToastFollowsWindowAndClosesWhenInactiveOrMinimized()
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
                    // TestWindowHost prevents foreground activation. Simulate it without stealing focus.
                    var active = (DependencyPropertyKey)typeof(Window).GetField("IsActivePropertyKey",
                        BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                    window.StatusTextBlock.Text = "inactive";
                    Assert.False(window.StatusToast.IsOpen);
                    window.SetValue(active, true);
                    window.StatusTextBlock.Text = "상태";
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.True(window.StatusToast.IsOpen);
                    var surface = window.StatusToastSurface;
                    var firstHeight = surface.ActualHeight;
                    var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(surface));
                    Assert.NotSame(PresentationSource.FromVisual(window), source);
                    const int extendedStyle = -20, topmost = 8, transparent = 32;
                    Assert.Equal(transparent, GetWindowLong(source.Handle, extendedStyle) & (topmost | transparent));

                    window.MinWidth = 360;
                    window.Width = 400;
                    window.Height = 760;
                    window.Left -= 150;
                    window.Top += 35;
                    window.StatusTextBlock.Text = string.Concat(Enumerable.Repeat("방송 재생 상태 메시지 ", 10));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.True(surface.ActualHeight > firstHeight);
                    var grid = window.MainContentGrid;
                    Assert.InRange(surface.ActualWidth, 1, grid.ActualWidth - 31);
                    var expected = grid.PointToScreen(new Point(16, grid.ActualHeight - 16));
                    var actual = surface.PointToScreen(new Point(0, surface.ActualHeight));
                    Assert.InRange((expected - actual).Length, 0, 2);

                    typeof(Window).GetMethod("OnDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, [EventArgs.Empty]);
                    Assert.False(window.StatusToast.IsOpen);
                    window.StatusTextBlock.Text = "다시 표시";
                    Assert.True(window.StatusToast.IsOpen);
                    window.WindowState = WindowState.Minimized;
                    Assert.False(window.StatusToast.IsOpen);
                    window.StatusTextBlock.Text = "최소화";
                    Assert.False(window.StatusToast.IsOpen);
                }
                finally { DesktopCleanup.Close(window); }
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
}
