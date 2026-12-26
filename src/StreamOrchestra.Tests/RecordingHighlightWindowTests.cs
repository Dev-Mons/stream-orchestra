using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class RecordingHighlightWindowTests(DesktopDispatcher desktop)
{
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static bool Press(UIElement target, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(args);
        return args.Handled;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    [Fact]
    public Task KeyCaptureSwapsKeysAndPreservesRemainingActions() => desktop.Run(() =>
    {
        var original = new ShortcutSettings();
        var dialog = TestWindowHost.ShowHidden(new ShortcutSettingsDialog(original));
        try
        {
            ShortcutSettings? applied = null;
            dialog.ShortcutsChanged += settings => applied = settings;
            Click(dialog.HighlightKeyButton);
            Assert.True(Press(dialog, Key.M));
            Assert.Same(dialog.Current, applied);
            Assert.True(dialog.Current.IsValidPermutation());
            Assert.Equal("M", dialog.HighlightKeyButton.Content);
            Assert.Equal("H", dialog.MuteAllKeyButton.Content);
            Assert.Equal(original.FocusKey.Name, dialog.FocusViewKeyButton.Content);
            Click(dialog.HighlightKeyButton);
            Assert.True(Press(dialog, Key.Escape));
            Assert.Equal("M", dialog.HighlightKeyButton.Content);
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public async Task ConcurrentFilesAcrossSplitRestartAndShortcutFollowHistoryThroughEdit()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var tools = new RecordingToolService(toolsFolder: folder.FullName);
            BuildRecorder(tools);
            var clock = new RecordingClock();
            var storage = new RecordingCatalogStorageService(folder.FullName);
            storage.Save(new(folder.FullName, new[] { "alpha", "beta", "waiting", "gamma", "delta", "echo" }.Select(id =>
                new RecordingCatalogItem(id, SoopChannel.Play(id), id, "title", "best", null,
                    false, null, clock.GetUtcNow())).ToArray()));
            await desktop.Run(async () =>
            {
                var main = new MainWindow(new WebViewProfileService(folder.FullName), new(folder.FullName));
                main.ExplorerHost.Content = new TextBox();
                TestWindowHost.ShowHidden(main);
                string? copied = null;
                var window = TestWindowHost.ShowHidden(new RecordingWindow(null, storage, folder.FullName,
                    null, tools, (_, request, _) => Task.FromResult(new SoopResolvedStreamMetadata(
                        SoopChannel.Id(request.StreamUrl)!, "title", null)), clock)
                    { Owner = main, Width = 1020, CopyHighlightText = text => copied = text });
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var recordings = typeof(MainWindow).GetField("_recordingWindow", flags)!;
                recordings.SetValue(main, window);
                var sessions = new List<RecordingSessionViewModel>();
                try
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    sessions.AddRange(window.RecordingListBox.Items.Cast<RecordingSessionViewModel>());
                    Assert.Equal(6, sessions.Count);
                    var alpha = sessions[0];
                    var beta = sessions[1];
                    var waiting = sessions[2];
                    void Start(RecordingSessionViewModel session)
                    {
                        window.RecordingListBox.SelectedItem = session;
                        window.UpdateLayout();
                        Click(Descendants<Button>(window.SelectedDetailHost).Single(b => Equals(b.Content, "녹화 시작")));
                    }
                    RecordingHighlightService Read() => new(folder.FullName, clock);
                    Start(alpha);
                    Start(waiting);
                    await Until(() => alpha.SampleHighlight() != null && waiting.OutputPath != null);
                    Assert.Equal(RecordingSessionState.Connecting, waiting.State);
                    alpha.Tick(clock.GetUtcNow());
                    clock.Advance(12);
                    Start(beta);
                    await Until(() => beta.SampleHighlight() != null);
                    beta.Tick(clock.GetUtcNow());
                    clock.Advance(8);
                    window.HighlightMemo.Text = "첫 장면";
                    Assert.False(Press(window.HighlightMemo, Key.H));
                    Assert.False(Press(window.RecordingSearchTextBox, Key.H));
                    Assert.Empty(Read().Items);
                    Click(window.HighlightButton);
                    var first = Assert.Single(Read().Items);
                    Assert.Equal("첫 장면", first.Memo);
                    Assert.Equal(2, first.Points.Count);
                    var a = first.Points.Single(p => p.CatalogId == "alpha");
                    var b = first.Points.Single(p => p.CatalogId == "beta");
                    Assert.Equal(TimeSpan.FromSeconds(20), a.Elapsed);
                    Assert.Equal(TimeSpan.FromSeconds(8), b.Elapsed);
                    Assert.Equal(alpha.OutputPath, a.OutputPath);
                    Assert.Equal(beta.OutputPath, b.OutputPath);
                    var history = new RecordingHistoryService(folder.FullName);
                    Assert.All(first.Points, point => Assert.Contains(history.Items,
                        item => item.Id == point.JobId && item.CatalogId == point.CatalogId));

                    File.WriteAllText(Path.Combine(folder.FullName, "split"), "");
                    await Until(() => alpha.SampleHighlight()?.OutputPath.EndsWith("second.ts") == true);
                    alpha.Tick(clock.GetUtcNow());
                    clock.Advance(4);
                    var updated = new ShortcutSettings { HighlightKey = ShortcutKey.Create('Q', "Q") };
                    typeof(MainWindow).GetMethod("ApplyShortcutSettings", flags)!.Invoke(main, [updated]);
                    Assert.Equal("Q", main.HighlightMenu.InputGestureText);
                    Assert.Contains("(Q)", window.HighlightButton.Content.ToString());
                    Assert.False(Press((TextBox)main.ExplorerHost.Content, Key.Q));
                    Assert.False(Press(window, Key.H));
                    Assert.True(Press(main, Key.Q));
                    var split = Read().Items;
                    Assert.Equal(2, split.Count);
                    var second = split[0].Points.Single(p => p.JobId == a.JobId);
                    Assert.Equal(2, second.Segment);
                    Assert.Equal(TimeSpan.FromSeconds(4), second.Elapsed);
                    Assert.EndsWith("second.ts", second.OutputPath);
                    Assert.Equal(TimeSpan.FromSeconds(12), split[0].Points.Single(p => p.JobId == b.JobId).Elapsed);
                    alpha.RequestStop();
                    Assert.True(Press(window, Key.Q));
                    Assert.Equal(b.JobId, Assert.Single(Read().Items.First().Points).JobId);
                    await Until(() => !alpha.IsActive);
                    File.Delete(Path.Combine(folder.FullName, "split"));
                    Start(alpha);
                    await Until(() => alpha.SampleHighlight() != null);
                    alpha.Tick(clock.GetUtcNow());
                    clock.Advance(3);
                    main.HighlightMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var restarted = Read().Items[0].Points.Single(p => p.CatalogId == "alpha");
                    Assert.NotEqual(a.JobId, restarted.JobId);
                    Assert.Equal(TimeSpan.FromSeconds(3), restarted.Elapsed);

                    Click(window.HistoryButton);
                    Click(window.HighlightHistoryButton);
                    window.HighlightSearch.Text = "첫";
                    window.UpdateLayout();
                    Assert.Single(window.HighlightList.Items);
                    Assert.True(window.HighlightDetail.IsVisible);
                    var labels = Descendants<TextBlock>(window.HighlightDetail).Select(t => t.Text).ToArray();
                    Assert.Contains(a.OutputPath, labels);
                    Assert.Contains("약 00:00:20", labels);
                    Assert.Contains("약 00:00:08", labels);
                    Assert.False(Press(window.HighlightSearch, Key.Q));
                    Assert.False(Press(window.EditedHighlightMemo, Key.Q));
                    window.EditedHighlightMemo.Text = "역전 장면";
                    Click(window.SaveHighlightMemo);
                    Assert.Empty(window.HighlightList.Items);
                    Assert.False(window.CopyHighlights.IsEnabled);
                    window.HighlightSearch.Text = "역전";
                    Assert.Single(window.HighlightList.Items);
                    Assert.True(window.CopyHighlights.IsEnabled);
                    var saved = Read();
                    Assert.Equal(4, saved.Items.Count);
                    Assert.Equal("역전 장면", saved.Items.Single(m => m.Id == first.Id).Memo);
                    Click(window.CopyHighlights);
                    using var json = JsonDocument.Parse(copied!);
                    Assert.Equal(first.Id, Assert.Single(json.RootElement.EnumerateArray()).GetProperty("id").GetGuid());
                    Assert.Equal(saved.Export("역전"), copied);
                    Assert.Equal("original", File.ReadAllText(a.OutputPath));
                    Assert.Equal("original", File.ReadAllText(b.OutputPath));
                    Click(window.HistoryButton);
                    waiting.RequestStop();
                    await Until(() => !waiting.IsActive);
                    foreach (var session in sessions.Skip(3))
                    {
                        Start(session);
                        await Until(() => session.SampleHighlight() != null);
                        session.Tick(clock.GetUtcNow());
                        clock.Advance(2);
                    }
                    Click(window.HighlightButton);
                    var five = Read().Items[0];
                    Assert.Equal(5, five.Points.Select(p => p.JobId).Distinct().Count());
                    Assert.Equal([2, 4, 6, 9, 21], five.Points.Select(p => (int)p.Elapsed.TotalSeconds).Order());
                    foreach (var session in sessions) session.RequestStop();
                    await Until(() => !window.HasActiveRecordings);
                    Click(window.HighlightButton);
                    Assert.Equal(5, Read().Items.Count);
                }
                finally
                {
                    foreach (var session in sessions) session.RequestStop();
                    await Until(() => !window.HasActiveRecordings);
                    recordings.SetValue(main, null);
                    window.Close();
                    DesktopCleanup.Close(main);
                }
            });
        }
        finally { DesktopCleanup.Delete(folder); }
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    private static void BuildRecorder(RecordingToolService tools)
    {
        var source = Path.Combine(tools.ToolsFolder, "recorder.cs");
        File.WriteAllText(source, """
            using System;
            using System.IO;
            using System.Threading;
            class Fake {
                static void Main(string[] args) {
                    string id = args[Array.IndexOf(args, "--output") + 1].Split(' ')[0];
                    string name = Path.GetFileName(args[args.Length-1]);
                    string path = id + " first.ts";
                    File.WriteAllText(path, name == "waiting" ? "" : "original");
                    Console.WriteLine("SO_PATH:" + path);
                    if (name == "alpha") {
                        var watcher = new Thread(delegate() {
                            while (!File.Exists("split")) Thread.Sleep(10);
                            string next = id + " second.ts";
                            File.WriteAllText(next, "second");
                            Console.WriteLine("SO_PATH:" + next);
                        });
                        watcher.IsBackground = true;
                        watcher.Start();
                    }
                    Console.ReadLine();
                }
            }
            """);
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
        using var process = Process.Start(new ProcessStartInfo(compiler)
        {
            ArgumentList = { "/nologo", "/out:" + tools.ManagedExecutablePath, source },
            CreateNoWindow = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        File.WriteAllText(tools.ManagedFfmpegPath, "");
    }
}
