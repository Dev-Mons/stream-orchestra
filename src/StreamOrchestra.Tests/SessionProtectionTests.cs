using System.Windows.Threading;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class SessionProtectionTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;
    private PresetStorageService Storage => new(folder);
    public void Dispose() => Directory.Delete(folder, true);

    [Theory]
    [InlineData(130, false, 100, 100)]
    [InlineData(-10, false, 0, 0)]
    [InlineData(65, true, 65, 0)]
    [InlineData(65, false, 65, 65)]
    public void VolumeSeparatesSettingFromOutput(int value, bool muted, int setting, int output)
    {
        var volume = new VolumePolicy(value, muted);
        Assert.Equal(setting, volume.Setting);
        Assert.Equal(output, volume.Output);
        Assert.Equal(Math.Min(100, setting + 5), volume.Wheel(-1, true));
        Assert.Equal(Math.Max(0, setting - 10), volume.Wheel(1, false));
    }

    [Fact]
    public void ClosingDependsOnApprovalAndPendingWork()
    {
        Assert.Equal(CloseAction.Wait, SessionPolicy.Closing(false, true, false));
        Assert.Equal(CloseAction.Confirm, SessionPolicy.Closing(false, false, true));
        Assert.Equal(CloseAction.Allow, SessionPolicy.Closing(true, true, true));
        Assert.Equal(CloseAction.Allow, SessionPolicy.Closing(false, false, false));
    }

    [Fact]
    public async Task LoopbackDisconnectPreservesAllAddresses()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Serve()
        {
            try
            {
                while (true)
                {
                    using var socket = await listener.AcceptTcpClientAsync(lifetime.Token);
                    using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream);
                    var request = await reader.ReadLineAsync(lifetime.Token);
                    if (request == null || request.StartsWith("GET /2 ")) continue;
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(lifetime.Token))) { }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
        var serving = Serve();
        try
        {
            using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseProxy = false });
            var slots = Enumerable.Range(1, 4).Select(id => new WorkspaceSlot
                { SlotId = id, StreamUrl = $"http://{listener.LocalEndpoint}/{id}" }).ToArray();
            using var run = new WorkspaceRestoreRun();
            Assert.False(SessionPolicy.CanSave(false, true, run));
            var opened = new Dictionary<int, string>();
            await run.RestoreAsync(slots, async (slot, token) =>
            {
                var response = await client.GetStringAsync(slot.StreamUrl, token);
                if (response != "ok") throw new InvalidDataException();
                opened.Add(slot.SlotId, slot.StreamUrl);
            }, (_, _) => { });
            Assert.True(SessionPolicy.CanSave(false, true, run));
            Assert.Equal([1, 3, 4], opened.Keys.ToArray());
            Assert.Equal(4, run.Results.Count);
            Assert.IsType<System.Net.Http.HttpRequestException>(run.Results[2]);
            Storage.SaveAppState(new AppState { LastSession = new WorkspacePreset
            {
                Slots = slots.Select(s => WorkspaceRestoreRun.Capture(run, s.SlotId,
                    opened.GetValueOrDefault(s.SlotId, "about:blank"), "", 80, "A")).ToArray()
            } });
            Assert.Equal(slots.Select(s => s.StreamUrl),
                Storage.LoadAppState()!.LastSession!.Slots.Select(s => s.StreamUrl));
        }
        finally
        {
            lifetime.Cancel();
            await serving;
        }
    }

    private static WorkspacePreset Preset => new()
    {
        Id = "test",
        LayoutId = "four",
        Slots = Enumerable.Range(1, 4).Select(id => new WorkspaceSlot
        {
            SlotId = id, StreamName = $"채널 {id}", StreamUrl = $"https://localhost/{id}"
        }).ToArray()
    };

    public static IEnumerable<object[]> Cases =>
        from automatic in new[] { true, false }
        from failed in new[] { 1, 2, 4 }
        from error in new[] { "timeout", "cancel", "error" }
        select new object[] { automatic, failed, error };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AutomaticAndManualRestorePreserveFailedSlot(bool automatic, int failed, string error)
    {
        WorkspacePreset source;
        if (automatic)
        {
            Storage.SaveAppState(new AppState { LastSession = Preset });
            source = Storage.LoadAppState()!.LastSession!;
        }
        else
        {
            Storage.SaveWorkspaces([Preset]);
            source = Storage.LoadWorkspaces().Single();
        }

        var layout = new LayoutPreset
        {
            Id = "four",
            Slots = Preset.Slots.Select(s => new LayoutSlot { SlotId = s.SlotId }).ToArray()
        };
        var prepared = new WorkspaceRestoreService(new(new StreamNavigationService()), new())
            .Prepare(source, [layout]);
        using var run = new WorkspaceRestoreRun();
        var opened = new List<int>();
        var errors = new List<int>();
        var targets = prepared.Workspace.Slots.Take(4).ToArray();
        WorkspaceSlot Capture(int id) => WorkspaceRestoreRun.Capture(run, id, "about:blank", "Empty", 65, "A");
        var waiting = new List<WorkspaceSlot>();
        await run.RestoreAsync(targets, (slot, _) =>
        {
            if (slot.SlotId != failed)
            {
                opened.Add(slot.SlotId);
                return Task.CompletedTask;
            }
            waiting.AddRange(targets.Skip(failed - 1).Select(s => Capture(s.SlotId)));
            return error switch
            {
                "timeout" => Task.FromException(new TimeoutException()),
                "cancel" => Task.FromCanceled(new CancellationToken(true)),
                _ => Task.FromException(new InvalidOperationException())
            };
        }, (id, _) => errors.Add(id));
        Assert.True(run.Finished);
        Assert.Equal(new[] { failed }, errors);
        Assert.Equal(Enumerable.Range(1, 4).Except([failed]), opened);
        Assert.Equal(targets.Skip(failed - 1).Select(s => s.StreamUrl), waiting.Select(s => s.StreamUrl));
        Storage.SaveAppState(new AppState
        {
            LastSession = new WorkspacePreset { Slots = targets.Select(s => s.SlotId == failed ? Capture(failed) : s).ToArray() }
        });
        var saved = Storage.LoadAppState()!.LastSession!.Slots[failed - 1];
        Assert.Equal($"채널 {failed}", saved.StreamName);
        Assert.Equal($"https://localhost/{failed}", saved.StreamUrl);
        Assert.Equal(65, saved.VolumePercent);

        await run.TryAsync(failed, (slot, _) =>
        {
            opened.Add(slot.SlotId);
            return Task.CompletedTask;
        }, (_, ex) => throw ex);
        Assert.Null(run.Pending(failed));
        Assert.Equal(4, opened.Count);
        Assert.Equal(failed, opened.Last());
    }

    [Fact]
    public async Task HungNavigationTimesOutAndExplicitClearPersists()
    {
        using var run = new WorkspaceRestoreRun { AttemptTimeout = TimeSpan.FromMilliseconds(50) };
        var hung = new TaskCompletionSource();
        CancellationToken attempt = default;
        var errors = new List<Exception>();
        await run.RestoreAsync(Preset.Slots, (slot, token) =>
        {
            if (slot.SlotId != 2) return Task.CompletedTask;
            attempt = token;
            return hung.Task;
        }, (_, error) => errors.Add(error));
        Assert.IsType<TimeoutException>(Assert.Single(errors));
        Assert.True(attempt.IsCancellationRequested);
        Assert.Null(run.Pending(4));
        Assert.NotNull(run.Pending(2));
        run.Forget(2);
        hung.SetResult();
        Storage.SaveAppState(new AppState
        {
            LastSession = new WorkspacePreset
            {
                Slots = [WorkspaceRestoreRun.Capture(run, 2, "about:blank", "Empty", 65, "A")]
            }
        });
        Assert.Equal("about:blank", Storage.LoadAppState()!.LastSession!.Slots.Single().StreamUrl);
    }

    [Fact]
    public void NoLayoutPreservesUnopenedAddresses()
    {
        using var run = new WorkspaceRestoreRun();
        run.KeepUnopened(Preset.Slots);
        Assert.True(run.Finished);
        foreach (var target in Preset.Slots)
        {
            var captured = WorkspaceRestoreRun.Capture(run, target.SlotId, "about:blank", "Empty", 65, "A");
            Assert.Equal(target.StreamUrl, captured.StreamUrl);
            Assert.Equal(target.StreamName, captured.StreamName);
        }
    }

    [Fact]
    public async Task ExplicitClearAndSupersededNavigationCannotCommitLate()
    {
        var old = new WorkspaceRestoreRun();
        var delayed = new TaskCompletionSource();
        var started = new List<int>();
        var restoring = old.RestoreAsync(Preset.Slots, (slot, _) =>
        {
            started.Add(slot.SlotId);
            return delayed.Task;
        }, (_, ex) => throw ex);
        old.Forget(3);
        Assert.Equal("about:blank", WorkspaceRestoreRun.Capture(old, 3, "about:blank", "Empty", 65, "A").StreamUrl);
        old.Dispose();
        using var current = new WorkspaceRestoreRun();
        await current.RestoreAsync(Preset.Slots, (_, _) => Task.CompletedTask, (_, ex) => throw ex);
        delayed.SetResult();
        await restoring;
        Assert.False(old.Finished);
        Assert.True(current.Finished);
        Assert.Equal(new[] { 1 }, started);
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(4000, false)]
    [InlineData(4000, true)]
    public async Task DebounceAndConfirmedClosePersistOnce(int delay, bool cancelFirst)
    {
        await OnDispatcher(async () =>
        {
            var saves = 0;
            var queue = MainWindow.CreateSaveQueue(() =>
            {
                Storage.SaveAppState(new AppState
                {
                    SelectedSlotId = 3,
                    Window = new AppWindowState { X = 120, Y = 80, Width = 1400, Height = 800, IsMaximized = true },
                    LastSession = new WorkspacePreset
                    {
                        Slots = [WorkspaceRestoreRun.Capture(null, 3, "https://localhost/3", "채널", 65, "A")]
                    }
                });
                saves++;
            }, ex => throw ex);
            queue.Queue();
            queue.Queue();
            if (cancelFirst)
            {
                await Task.Delay(100);
                var guard = new RecordingExitGuard();
                Assert.False(await guard.PrepareAsync(1, _ => false, () => throw new Exception(), _ => { }));
                Assert.False(File.Exists(Storage.AppStateFilePath));
            }
            await Task.Delay(delay);
            Assert.Equal(delay < 3000 ? 0 : 1, saves);
            queue.Flush();
            Assert.Equal(1, saves);
            var state = Storage.LoadAppState()!;
            Assert.Equal(65, state.LastSession!.Slots.Single().VolumePercent);
            Assert.Equal(3, state.SelectedSlotId);
            Assert.Equal((120d, 80d, 1400d, 800d, true),
                (state.Window.X, state.Window.Y, state.Window.Width, state.Window.Height, state.Window.IsMaximized));
        });
    }

    [Fact]
    public async Task SuspendedOrFailedWriteLeavesLastGoodState()
    {
        await OnDispatcher(() =>
        {
            Storage.SaveAppState(new AppState { LastSession = Preset });
            var errors = new List<Exception>();
            var queue = MainWindow.CreateSaveQueue(() => Storage.SaveAppState(new AppState()), errors.Add);
            queue.Queue();
            queue.Suspend();
            queue.Flush();
            Assert.NotNull(Storage.LoadAppState()!.LastSession);
            using (File.Open(Storage.AppStateFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                queue.Queue();
                queue.Flush();
            }
            Assert.Single(errors);
            Assert.NotNull(Storage.LoadAppState()!.LastSession);
            Assert.Single(Directory.GetFiles(folder));
            return Task.CompletedTask;
        });
    }

    internal static Task OnDispatcher(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); done.SetResult(); }
                catch (Exception ex) { done.SetException(ex); }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }
}

[Collection("Multiview desktop")]
public sealed class MainWindowSessionTests(DesktopDispatcher desktop)
{
    [Fact]
    public async Task WindowCloseFlushesPendingChange()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var storage = new PresetStorageService(dir.FullName);
            await desktop.Run(async () =>
            {
                var window = new MainWindow(new WebViewProfileService(dir.FullName), storage);
                try
                {
                    window.ExplorerHost.Content = null;
                    TestWindowHost.ShowHidden(window);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    window.ToggleExplorerButton.RaiseEvent(new System.Windows.RoutedEventArgs(
                        System.Windows.Controls.Button.ClickEvent));
                    Assert.NotEqual(false, storage.LoadAppState()?.IsExplorerPanelVisible);
                }
                finally { DesktopCleanup.Close(window); }
                Assert.False(storage.LoadAppState()!.IsExplorerPanelVisible);
            });
        }
        finally { DesktopCleanup.Delete(dir); }
    }
}
