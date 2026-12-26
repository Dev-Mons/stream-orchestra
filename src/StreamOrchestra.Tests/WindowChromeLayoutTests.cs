using System.Windows;
using System.Windows.Shell;
using StreamOrchestra.App;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class WindowChromeLayoutTests(DesktopDispatcher desktop)
{
    [Fact]
    public Task ToolbarAndCaptionControlsYieldTheResizeBand() => desktop.Run(() =>
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var main = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
            try
            {
                main.ExplorerHost.Content = null;
                TestWindowHost.ShowHidden(main);
                CheckHeader(main, 17);
                Assert.Equal(8, main.ExplorerHost.TranslatePoint(new Point(), main.ExplorerBorder).X);
            }
            finally { DesktopCleanup.Close(main); }

            var recording = new RecordingWindow(null, new RecordingCatalogStorageService(dir.FullName),
                dir.FullName, null, new RecordingToolService(toolsFolder: dir.FullName));
            try
            {
                TestWindowHost.ShowHidden(recording);
                CheckHeader(recording, 32);
            }
            finally { recording.Close(); }
        }
        finally { DesktopCleanup.Delete(dir); }
        return Task.CompletedTask;
    });

    private static void CheckHeader(Window window, double center)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        Assert.Equal(new Thickness(8), WindowChrome.GetWindowChrome(window).ResizeBorderThickness);
        bool IsClient(double x, double y) => root.InputHitTest(new Point(x, y)) is { } hit &&
            WindowChrome.GetIsHitTestVisibleInChrome(hit);

        Assert.True(IsClient(root.ActualWidth - 23, center));
        Assert.False(IsClient(root.ActualWidth - 7, center));
        Assert.False(IsClient(7, center));
        for (double x = 0.5; x < root.ActualWidth; x++)
            Assert.False(IsClient(x, 7.5), $"Top edge intercepted at {x} DIP in {window.Title}");
    }
}
