using System.Collections.ObjectModel;
using System.Windows.Threading;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;
using StreamOrchestra.App.Views;

namespace StreamOrchestra.Tests;

[Collection(nameof(WindowChromeCollection))]
public sealed class RecordingWindowThumbnailTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task ChangingListDuringLookupRefreshesRemainingOriginalEntries(int removeIndex) =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            using var scenario = new RefreshScenario("first", "second", "last");
            await scenario.ShowAsync();
            var recordings = scenario.Recordings;
            using var removed = recordings[removeIndex];
            recordings.Remove(removed);
            var added = new RecordingSessionViewModel("added", removed.Request);
            recordings.Add(added);

            await scenario.CompleteLookupAsync();

            Assert.Null(removed.ThumbnailSource);
            Assert.Null(added.ThumbnailSource);
            Assert.Equal(removeIndex == 0 ? new[] { "first", "second", "last" } : new[] { "first", "last" },
                scenario.Lookups);
            var saved = scenario.Storage.Load(scenario.Storage.DataFolder).Items;
            Assert.DoesNotContain(saved, item => item.Id == removed.CatalogId);
            foreach (var remaining in recordings.Where(item => item != added))
            {
                Assert.Equal($"{remaining.CatalogId}.png", remaining.ThumbnailSource);
                Assert.Equal(remaining.ThumbnailSource, saved.Single(item => item.Id == remaining.CatalogId).ThumbnailPath);
            }
            Assert.Null(saved.Single(item => item.Id == "added").ThumbnailPath);
        });

    [Fact]
    public Task RemovingPendingEntryDiscardsResultWithoutSaving() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            using var scenario = new RefreshScenario("first");
            await scenario.ShowAsync();
            using var removed = Assert.Single(scenario.Recordings);
            scenario.Recordings.Remove(removed);
            File.Delete(scenario.Storage.CatalogFilePath);

            await scenario.CompleteLookupAsync();

            Assert.Equal("first", removed.DisplayName);
            Assert.Null(removed.ThumbnailSource);
            Assert.False(File.Exists(scenario.Storage.CatalogFilePath));
        });

    [Fact]
    public Task ClosingCancelsPendingLookupAndIgnoresLateSuccess() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            using var scenario = new RefreshScenario("first", "next");
            await scenario.ShowAsync();
            var first = scenario.Recordings[0];
            Assert.False(scenario.LookupToken.IsCancellationRequested);
            scenario.Window.Close();
            // Exclude the normal close-time save. A late save would recreate the file.
            File.Delete(scenario.Storage.CatalogFilePath);

            await scenario.CompleteLookupAsync();

            Assert.True(scenario.LookupToken.IsCancellationRequested);
            Assert.Equal(["first"], scenario.Lookups);
            Assert.Equal("first", first.DisplayName);
            Assert.Null(first.ThumbnailSource);
            Assert.False(File.Exists(scenario.Storage.CatalogFilePath));
        });

    [Fact]
    public Task ClosingDuringListChangeStopsLookupWithoutWaitingForResult() =>
        SessionProtectionTests.OnDispatcher(async () =>
        {
            using var scenario = new RefreshScenario("first", "next") { HonorCancellation = true };
            await scenario.ShowAsync();
            using var removed = scenario.Recordings[0];
            scenario.Recordings.Remove(removed);
            scenario.Recordings.Add(new RecordingSessionViewModel("added", removed.Request));
            scenario.Window.Close();

            await scenario.Window.ThumbnailRefresh.WaitAsync(TimeSpan.FromSeconds(4));

            Assert.Equal(["first"], scenario.Lookups);
            Assert.Null(removed.ThumbnailSource);
            Assert.Equal(["next", "added"], scenario.Storage.Load(scenario.Storage.DataFolder).Items.Select(i => i.Id));
        });

    private sealed class RefreshScenario : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RecordingCatalogStorageService Storage { get; }
        public RecordingWindow Window { get; }
        public ObservableCollection<RecordingSessionViewModel> Recordings =>
            (ObservableCollection<RecordingSessionViewModel>)Window.RecordingListBox.ItemsSource;
        public List<string> Lookups { get; } = [];
        public CancellationToken LookupToken { get; private set; }
        public bool HonorCancellation { get; init; }

        public RefreshScenario(params string[] ids)
        {
            Storage = new(_folder.FullName);
            Storage.Save(new(_folder.FullName, ids.Select(id => new RecordingCatalogItem(
                id, $"https://play.sooplive.com/{id}", id, "title", "best", null, false, null,
                DateTimeOffset.Now)).ToArray()));
            var tools = new RecordingToolService(toolsFolder: _folder.FullName);
            File.WriteAllText(tools.ManagedExecutablePath, "");
            Window = new(null, Storage, _folder.FullName, null, tools, ResolveAsync);
        }

        public async Task ShowAsync()
        {
            TestWindowHost.ShowHidden(Window);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(["first"], Lookups);
        }

        private async Task<SoopResolvedStreamMetadata> ResolveAsync(
            string path, RecordingRequest request, CancellationToken token)
        {
            var id = new Uri(request.StreamUrl).Segments.Last();
            Lookups.Add(id);
            if (Lookups.Count == 1)
            {
                LookupToken = token;
                await _release.Task.WaitAsync(HonorCancellation ? token : CancellationToken.None);
            }
            return new($"updated {id}", "updated title", $"{id}.png");
        }

        public Task CompleteLookupAsync()
        {
            _release.SetResult();
            return Window.ThumbnailRefresh;
        }

        public void Dispose()
        {
            if (Window.IsVisible) Window.Close();
            _folder.Delete(true);
        }
    }
}
