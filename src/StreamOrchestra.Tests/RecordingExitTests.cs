using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

[Collection(nameof(WindowChromeCollection))]
public sealed class RecordingExitTests
{
    [Fact]
    public Task ConfirmWindowCloseWaitsForTrackedRecording() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            var folder = Directory.CreateTempSubdirectory();
            var prompts = 0;
            var window = new App.Views.RecordingWindow(null, new RecordingCatalogStorageService(folder.FullName),
                folder.FullName, count => { prompts += count; return true; },
                new RecordingToolService(toolsFolder: folder.FullName)) { ShowInTaskbar = false, Opacity = 0 };
            var job = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                TestWindowHost.ShowHidden(window);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var request = new RecordingRequest("https://play.sooplive.com/test", folder.FullName, "best", DateTimeOffset.Now);
                window.Track(new RecordingSessionViewModel("job", request), job.Task);
                window.Close();
                Assert.True(window.ExitPending);
                Assert.False(window.AddRecordingButton.IsEnabled);
                Assert.True(window.IsVisible);
                Assert.False(closed.Task.IsCompleted);
                window.Close();
                Assert.Equal(1, prompts);
                job.SetResult(new RecordingResult(RecordingCompletion.Stopped, 0, "ok")
                    { OutputStatus = RecordingOutputStatus.Verified });
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.False(window.IsVisible);
                Assert.False(window.HasActiveRecordings);
            }
            finally
            {
                job.TrySetResult(new RecordingResult(RecordingCompletion.Stopped, 0, "ok")
                    { OutputStatus = RecordingOutputStatus.Verified });
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (window.IsVisible) window.Close();
                folder.Delete(true);
            }
        });

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task CancelThenDrainExactlyOnceAndBlockReentry(int count)
    {
        var guard = new RecordingExitGuard { DelayWarning = TimeSpan.FromMilliseconds(20) };
        var jobs = Enumerable.Range(0, count).Select(_ => new TaskCompletionSource<RecordingResult>()).ToArray();
        var stops = 0;
        var delayed = new TaskCompletionSource();
        var warnings = new List<string>();
        Task<bool> Prepare(bool accept) => guard.PrepareAsync(count,
            n => { Assert.Equal(count, n); return accept; },
            () =>
            {
                stops++;
                return Task.WhenAll(jobs.Select(j => j.Task));
            },
            message =>
            {
                warnings.Add(message);
                delayed.TrySetResult();
            });

        Assert.False(await Prepare(false));
        Assert.False(guard.Busy);
        Assert.Equal(0, stops);
        var closing = Prepare(true);
        Assert.True(guard.Busy);
        Assert.False(await Prepare(true));
        Assert.Equal(1, stops);
        foreach (var job in jobs.Skip(1))
            job.SetResult(new RecordingResult(RecordingCompletion.Stopped, 0, "ok")
                { OutputStatus = RecordingOutputStatus.Verified });
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(closing.IsCompleted);
        jobs[0].SetResult(new RecordingResult(RecordingCompletion.Failed, 1, "partial")
            { OutputStatus = RecordingOutputStatus.Partial });
        Assert.True(await closing);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("partial", warnings);
        Assert.True(guard.Busy);
    }

    [Fact]
    public async Task EmptySkipsPromptAndCleanupFaultCancelsExit()
    {
        var guard = new RecordingExitGuard();
        Assert.True(await guard.PrepareAsync(0, _ => throw new Exception(), () => throw new Exception(),
            _ => throw new Exception()));
        guard.Release();
        var warnings = new List<string>();
        Assert.False(await guard.PrepareAsync(1, _ => true, () => throw new IOException(), warnings.Add));
        Assert.Single(warnings);
        Assert.False(guard.Busy);
    }
}
