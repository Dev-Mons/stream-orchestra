using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class PresetShareWindowTests(DesktopDispatcher desktop) : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    public void Dispose() => DesktopCleanup.Delete(directory);

    [Fact]
    public Task InvalidPreviewShowsIssuesAndAnyChangeRevokesOverwrite() => desktop.Run(() =>
    {
        var dialog = TestWindowHost.ShowHidden(new PresetShareDialog(
            [new WorkspacePreset { Id = "local", Name = "공유 프리셋" }], []));
        try
        {
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            dialog.Code.Text = PresetShareServiceTests.Sample;
            dialog.UpdateLayout();
            Assert.True(dialog.Diagram.ActualHeight > 60);
            Assert.IsType<Viewbox>(dialog.Diagram.Content);
            Assert.Contains("alpha", dialog.Channels.Items[0].ToString());
            Assert.True(dialog.Overwrite.IsVisible);
            Assert.False(dialog.Confirm.IsEnabled);
            Check(dialog.Overwrite, true);
            Assert.True(dialog.Confirm.IsEnabled);
            dialog.Code.Text = PresetShareServiceTests.Sample.Replace("alpha", "beta");
            Assert.False(dialog.Confirm.IsEnabled);
            Assert.False(dialog.Overwrite.IsChecked);
            Click(dialog.Rename);
            Assert.Equal("공유 프리셋 (2)", dialog.LocalName.Text);
            Assert.True(dialog.Confirm.IsEnabled);
            dialog.Code.Text = PresetShareServiceTests.Sample.Replace("\"channelId\":\"alpha\",", "");
            Assert.Contains("누락", dialog.Issues.Text);
            Assert.False(dialog.Confirm.IsEnabled);
            dialog.Code.Text = PresetShareServiceTests.Sample.Replace("alpha", "https://example.org");
            Assert.Contains("지원하지", dialog.Issues.Text);
            var slot = """{"slotId":1,"channelId":"alpha","left":0,"top":0,"width":1,"height":1}""";
            dialog.Code.Text = """{"version":1,"slots":[""" + string.Join(",", Enumerable.Repeat(slot, 17)) + "]}";
            Assert.Contains("중복", dialog.Issues.Text);
            Assert.Contains("16칸 초과", dialog.Issues.Text);
            Assert.False(dialog.Confirm.IsEnabled);
            dialog.Code.Text = "{bad";
            Assert.Null(dialog.Diagram.Content);
            Assert.Empty(dialog.Channels.Items);
            Assert.False(dialog.Confirm.IsEnabled);
            Click(dialog.Cancel);
            Assert.Null(dialog.Confirmed);
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task MainMenuPreviewCancelSaveAndApplyAreSeparateAndLocalProfilesWin() => desktop.Run(async () =>
    {
        var storage = new PresetStorageService(directory.FullName);
        var layouts = new LayoutPresetService(directory.FullName);
        var layout = RuntimeLayout.Start(layouts, 1);
        storage.SaveWorkspaces([new WorkspacePreset
        {
            Id = "old", Name = "Private", LayoutId = layout.Id,
            Slots = [new WorkspaceSlot { SlotId = 1, StreamName = "secret", ProfileGroupId = "private-profile",
                StreamUrl = "https://play.sooplive.co.kr/local/456?token=secret" }]
        }]);
        var original = File.ReadAllBytes(storage.WorkspacesFilePath);
        var originalLayouts = File.ReadAllBytes(layouts.CustomLayoutFilePath!);
        var profiles = new WebViewProfileService(directory.FullName);
        var window = new MainWindow(profiles, storage);
        window.ExplorerHost.Content = null;
        try
        {
            TestWindowHost.ShowHidden(window);
            var surface = Assert.IsAssignableFrom<Canvas>(window.SlotsGrid.Children[0]);
            var slot = surface.Children.OfType<StreamSlotView>().Single();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!slot.IsBrowserInitialized) await Task.Delay(30, timeout.Token);
            var core = slot.Browser.CoreWebView2;
            var starts = new List<string>();
            core.NavigationStarting += (_, e) => starts.Add(e.Uri);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream("<html>ok</html>"u8.ToArray()),
                    200, "OK", "Content-Type: text/html");
            };

            await Inspect(window.SharePresetMenu, dialog =>
            {
                Assert.True(dialog.Code.IsReadOnly);
                Assert.True(dialog.Copy.IsEnabled);
                dialog.ExportSource.SelectedIndex = 1;
                Assert.Contains("local", dialog.Code.Text);
                Assert.DoesNotContain("secret", dialog.Code.Text);
                Assert.DoesNotContain("private", dialog.Code.Text, StringComparison.OrdinalIgnoreCase);
                Assert.False(dialog.Confirm.IsVisible);
                Click(dialog.Cancel);
            });
            await Inspect(window.ImportPresetMenu, dialog =>
            {
                dialog.Code.Text = PresetShareServiceTests.Sample;
                dialog.LocalName.Text = "Private";
                Check(dialog.Overwrite, true);
                Assert.True(dialog.Confirm.IsEnabled);
                Assert.Empty(starts);
                Assert.Equal(original, File.ReadAllBytes(storage.WorkspacesFilePath));
                Assert.Equal(originalLayouts, File.ReadAllBytes(layouts.CustomLayoutFilePath!));
                Click(dialog.Cancel);
            });
            Assert.Empty(starts);
            Assert.Same(surface, window.SlotsGrid.Children[0]);
            Assert.Equal(original, File.ReadAllBytes(storage.WorkspacesFilePath));
            Assert.Equal(originalLayouts, File.ReadAllBytes(layouts.CustomLayoutFilePath!));

            await Inspect(window.ImportPresetMenu, dialog =>
            {
                dialog.Code.Text = PresetShareServiceTests.Sample;
                dialog.LocalName.Text = "Team";
                Check(dialog.ApplyNow, false);
                Click(dialog.Confirm);
            });
            Assert.Same(surface, window.SlotsGrid.Children[0]);
            Assert.Empty(starts);
            var saved = storage.LoadWorkspaces().Single(p => p.Name == "Team");
            Assert.Equal(layout.Id, saved.LayoutId);
            Assert.Equal(profiles.GetGroupForSlot(1).Id, saved.Slots[0].ProfileGroupId);
            Assert.Equal("private-profile", storage.LoadWorkspaces().Single(p => p.Id == "old").Slots[0].ProfileGroupId);

            await Inspect(window.ImportPresetMenu, dialog =>
            {
                dialog.Code.Text = PresetShareServiceTests.Sample.Replace("alpha", "beta");
                dialog.LocalName.Text = "Team";
                Assert.False(dialog.Confirm.IsEnabled);
                Check(dialog.Overwrite, true);
                Assert.Empty(starts);
                Click(dialog.Confirm);
            });
            while (!slot.HasNavigated || !window.LayoutPickerButton.IsEnabled)
                await Task.Delay(30, timeout.Token);
            Assert.Equal("https://play.sooplive.com/beta", Assert.Single(starts));
            Assert.Equal(starts[0], slot.CurrentUrl);
            Assert.Equal(profiles.GetGroupForSlot(1).Id, slot.ProfileGroupId);
            Assert.Equal(saved.Id, storage.LoadWorkspaces().Single(p => p.Name == "Team").Id);
            Assert.Equal(2, storage.LoadWorkspaces().Count);

            async Task Inspect(MenuItem menu, Action<PresetShareDialog> check)
            {
                var inspect = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Assert.Single(window.OwnedWindows.OfType<PresetShareDialog>());
                    try { check(dialog); }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await inspect.Task;
            }
        }
        finally { DesktopCleanup.Close(window); }
    });

    private static void Check(CheckBox box, bool value)
    {
        box.IsChecked = value;
        box.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled, button.Content.ToString());
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
