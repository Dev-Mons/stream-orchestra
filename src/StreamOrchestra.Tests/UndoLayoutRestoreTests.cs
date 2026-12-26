using System.Reflection;
using StreamOrchestra.App;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection("Multiview desktop")]
public sealed class UndoLayoutRestoreTests(DesktopDispatcher desktop)
{
    [Theory]
    [InlineData(null, 1)]
    [InlineData("0", 1)]
    [InlineData("2", 2)]
    [InlineData("9", 5)]
    public async Task UndoAfterMultiRemovalLimitsConcurrentNavigationsByProfile(string? setting, int expected)
    {
        const string variable = "STREAM_ORCHESTRA_MAX_CONCURRENT_RESTORES";
        var previous = Environment.GetEnvironmentVariable(variable);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, setting);
            await desktop.Run(async () =>
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var window = new MainWindow(new WebViewProfileService(dir.FullName), new PresetStorageService(dir.FullName));
                T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
                Task Call(string name, params object[] args) =>
                    (Task)typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args)!;

                var gates = new List<SemaphoreSlim>();
                var undo = Task.CompletedTask;
                try
                {
                    // Slots 1 and 2 share profile A. The others use B through E.
                    int[] removed = [1, 2, 4, 7, 10, 13];
                    await Call("ApplySelectedLayoutAsync", RuntimeLayout.Grid(14), true);
                    Field<WorkspaceRestoreRun>("_restore").KeepUnopened(removed.Select(id =>
                        new WorkspaceSlot { SlotId = id, StreamUrl = $"https://localhost/{id}" }));
                    await Call("ApplyRemovalAsync", removed, RuntimeLayout.Grid(8));

                    // NavigateAsync updates CurrentUrl before waiting for WebView initialization.
                    // Hold every attempt there so we can observe concurrency without network timing.
                    var slots = Field<List<StreamSlotView>>("_slots").Where(s => removed.Contains(s.SlotId)).ToArray();
                    foreach (var slot in slots)
                    {
                        var gate = (SemaphoreSlim)typeof(StreamSlotView).GetField("_initializationGate", flags)!.GetValue(slot)!;
                        await gate.WaitAsync();
                        gates.Add(gate);
                    }

                    undo = Call("UndoLayoutAsync", Field<object>("_undo"));
                    var run = Field<WorkspaceRestoreRun>("_restore");
                    Assert.All(removed, id => Assert.NotNull(run.Pending(id)));
                    var started = slots.Where(s => s.CurrentUrl != "about:blank").ToArray();
                    Assert.Equal(new[] { 1, 4, 7, 10, 13 }.Take(expected), started.Select(s => s.SlotId));
                    var groups = Field<RestoreGroupLocks>("_restoreGroups");
                    Assert.All(started, slot => Assert.Equal(0, groups.For(slot.ProfileGroupId).CurrentCount));
                }
                finally
                {
                    DesktopCleanup.Close(window);
                    foreach (var gate in gates) gate.Release();
                    await undo;
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            DesktopCleanup.Delete(dir);
        }
        Assert.Equal(previous, Environment.GetEnvironmentVariable(variable));
    }
}
