using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StreamOrchestra.App.Infrastructure;

namespace StreamOrchestra.Tests;

public sealed class ThemeStaTests
{
    [Fact]
    public async Task StandaloneWindowsCanRecreateTheThemeAfterDispatcherShutdown()
    {
        var first = await LoadOnFreshDispatcher();
        Assert.True(first.Dispatcher.HasShutdownFinished);

        var second = await LoadOnFreshDispatcher();
        Assert.True(second.Dispatcher.HasShutdownFinished);
        Assert.NotSame(first.Dispatcher, second.Dispatcher);
        Assert.NotSame(first.Theme, second.Theme);
        Assert.Null(Application.Current);
    }

    [Fact]
    public async Task ConcurrentStaWindowsHaveIndependentThemes()
    {
        using var start = new Barrier(3);
        var results = await Task.WhenAll(Enumerable.Range(0, start.ParticipantCount)
            .Select(_ => LoadOnFreshDispatcher(start)));

        Assert.Equal(results.Length, results.Select(r => r.Dispatcher).Distinct().Count());
        Assert.Equal(results.Length, results.Select(r => r.Theme).Distinct().Count());
        Assert.Null(Application.Current);
    }

    private static async Task<(Dispatcher Dispatcher, ResourceDictionary Theme)> LoadOnFreshDispatcher(
        Barrier? start = null)
    {
        using var desktop = new DesktopDispatcher();
        Dispatcher dispatcher = null!;
        ResourceDictionary theme = null!;
        await desktop.Run(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            Assert.Null(Application.Current);
            Assert.Equal(0, SharedThemeDictionary.GetLoadCount(dispatcher));
            var window = new Window();
            try
            {
                if (start != null)
                    Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(15)));

                var shared = new SharedThemeDictionary();
                window.Resources.MergedDictionaries.Add(shared);
                theme = Assert.Single(shared.MergedDictionaries);
                Assert.IsType<SolidColorBrush>(window.FindResource("Brush.Surface.Window"));
                var panel = new StackPanel();
                window.Content = panel;
                foreach (var (key, control) in new (string, Control)[]
                {
                    ("Button.Primary", new Button()),
                    ("TextBox.Default", new TextBox()),
                    ("Button.Caption.Close", new Button())
                })
                {
                    panel.Children.Add(control);
                    control.Style = Assert.IsType<Style>(control.FindResource(key));
                    Assert.True(control.Style.CheckAccess(), key);
                    Assert.True(control.ApplyTemplate(), key);
                }

                Assert.Equal(1, SharedThemeDictionary.GetLoadCount(dispatcher));
                Assert.False(dispatcher.HasShutdownStarted);
                Assert.Null(Application.Current);
            }
            finally
            {
                window.Close();
            }
            return Task.CompletedTask;
        });
        return (dispatcher, theme);
    }

    [Fact]
    public Task SixteenUserControlsShareOneLoadOnTheirDispatcher() =>
        SessionProtectionTests.OnDispatcher(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            Assert.Null(Application.Current);
            Assert.Equal(0, SharedThemeDictionary.GetLoadCount(dispatcher));
            var controls = Enumerable.Range(1, 16).Select(_ => new UserControl()).ToArray();
            ResourceDictionary? first = null;
            foreach (var control in controls)
            {
                var shared = new SharedThemeDictionary();
                control.Resources.MergedDictionaries.Add(shared);
                var theme = Assert.Single(shared.MergedDictionaries);
                first ??= theme;
                Assert.Same(first, theme);
                Assert.Same(first["Button.Base"], control.FindResource("Button.Base"));
            }
            Assert.Equal(1, SharedThemeDictionary.GetLoadCount(dispatcher));
            Assert.False(dispatcher.HasShutdownStarted);
            Assert.Null(Application.Current);
            return Task.CompletedTask;
        });
}
