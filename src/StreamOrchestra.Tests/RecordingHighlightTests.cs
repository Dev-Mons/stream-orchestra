using System.Text.Json;
using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public sealed class RecordingHighlightTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly RecordingClock _clock = new();
    private RecordingHighlightService Open() => new(_folder.FullName, _clock);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void CommonMarkUsesEachFilesFirstPositiveSampleAndMonotonicOffset(int count)
    {
        var service = Open();
        var samples = Enumerable.Range(0, count)
            .Select(i => new HighlightSample(Guid.NewGuid(), $"catalog{i}", $"방송 {i}", $"file{i}.ts", 123))
            .ToArray();
        foreach (var sample in samples)
        {
            service.Observe(sample.JobId, sample.OutputPath, 0);
            _clock.Advance(4);
            service.Observe(sample.JobId, sample.OutputPath, 1);
            _clock.Advance(6);
        }
        _clock.Jump(-600);
        var marker = service.Mark(samples, "  결승 골  ")!;
        Assert.NotEqual(Guid.Empty, marker.Id);
        Assert.Equal(_clock.GetUtcNow(), marker.MarkedAt);
        var loaded = Assert.Single(Open().Items);
        Assert.Equal(marker.Id, loaded.Id);
        Assert.Equal(marker.MarkedAt, loaded.MarkedAt);
        Assert.Equal("결승 골", loaded.Memo);
        Assert.Equal(count, loaded.Points.Count);
        for (var i = 0; i < count; i++)
        {
            var point = loaded.Points[i];
            Assert.Equal(samples[i].JobId, point.JobId);
            Assert.Equal(samples[i].OutputPath, point.OutputPath);
            Assert.Equal(samples[i].CatalogId, point.CatalogId);
            Assert.Equal(TimeSpan.FromSeconds((count - i - 1) * 10 + 6), point.Elapsed);
        }
    }

    [Fact]
    public void UnwrittenSamplesNeverCreateMarksAndNewRunGetsNewOrigin()
    {
        var service = Open();
        var idle = new HighlightSample(Guid.NewGuid(), "same", "name", "file.ts", 0);
        Assert.Null(service.Mark([idle, idle with { Bytes = -1 }], "no data"));
        Assert.Empty(Open().Items);
        _clock.Advance(200);
        var start = idle with { Bytes = 100 };
        var point = Assert.Single(service.Mark([idle, start], "")!.Points);
        Assert.Equal(TimeSpan.Zero, point.Elapsed);
        _clock.Advance(20);
        var split = start with { OutputPath = "part2.ts" };
        service.Observe(start.JobId, split.OutputPath, 0);
        _clock.Advance(5);
        service.Observe(start.JobId, split.OutputPath, 32);
        _clock.Advance(3);
        var second = Assert.Single(service.Mark([split], "2")!.Points);
        Assert.Equal(2, second.Segment);
        Assert.Equal(TimeSpan.FromSeconds(3), second.Elapsed);
        Assert.Equal("part2.ts", second.OutputPath);
        _clock.Advance(24);
        var reset = Assert.Single(service.Mark([split with { Bytes = 5 }], "3")!.Points);
        Assert.Equal(3, reset.Segment);
        Assert.Equal(TimeSpan.Zero, reset.Elapsed);
        service.Finish(start.JobId, null);
        _clock.Advance(40);
        var restarted = Assert.Single(service.Mark([start with { JobId = Guid.NewGuid() }], "4")!.Points);
        Assert.NotEqual(start.JobId, restarted.JobId);
        Assert.Equal(1, restarted.Segment);
        Assert.Equal(TimeSpan.Zero, restarted.Elapsed);
        Assert.Equal("file.ts", Open().Items.Last().Points[0].OutputPath);
    }

    [Fact]
    public void FinalContainerChangeOnlyRelinksTheLastSegmentAndEditingNeverTouchesMedia()
    {
        var service = Open();
        var first = Path.Combine(_folder.FullName, "one.ts");
        var second = Path.Combine(_folder.FullName, "two.ts");
        var final = Path.ChangeExtension(second, ".mp4");
        File.WriteAllText(first, "original first");
        File.WriteAllText(final, "original final");
        var before = File.GetLastWriteTimeUtc(final);
        var sample = new HighlightSample(Guid.NewGuid(), "cat", "channel", first, 10);
        var original = service.Mark([sample], "first")!;
        var next = service.Mark([sample with { OutputPath = second }], "second")!;
        service.Finish(sample.JobId, final);
        service.EditMemo(next.Id, "  MVP 결정  ");
        var saved = Open();
        Assert.Equal(first, saved.Items.Single(m => m.Id == original.Id).Points[0].OutputPath);
        var json = saved.Export("mvp");
        using var document = JsonDocument.Parse(json);
        var exported = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(next.Id, exported.GetProperty("id").GetGuid());
        Assert.Equal("MVP 결정", exported.GetProperty("memo").GetString());
        var point = Assert.Single(exported.GetProperty("points").EnumerateArray());
        Assert.Equal(sample.JobId, point.GetProperty("jobId").GetGuid());
        Assert.Equal(final, point.GetProperty("outputPath").GetString());
        Assert.Equal(2, point.GetProperty("segment").GetInt32());
        Assert.Equal("original first", File.ReadAllText(first));
        Assert.Equal("original final", File.ReadAllText(final));
        Assert.Equal(before, File.GetLastWriteTimeUtc(final));
        Assert.False(File.Exists(second));
    }

    [Fact]
    public void FinalContainerObservedBeforeFinishRelinksOnlyMissingSourceForThatJob()
    {
        var service = Open();
        var source = Path.Combine(_folder.FullName, "job1 stream.ts");
        var final = Path.ChangeExtension(source, ".mp4");
        var other = Path.Combine(_folder.FullName, "job1 earlier.ts");
        var sample = new HighlightSample(Guid.NewGuid(), "cat", "channel", source, 100);
        var foreign = sample with { JobId = Guid.NewGuid() };
        var earlier = service.Mark([sample with { OutputPath = other }], "earlier")!;
        File.WriteAllText(source, "temporary");
        service.Observe(sample.JobId, source, 10);
        _clock.Advance(8);
        var marker = service.Mark([sample, foreign], "goal")!;
        File.Move(source, final);
        service.Observe(sample.JobId, final, 90);
        service.Observe(sample.JobId, final, 90);
        service.Finish(sample.JobId, final);

        var saved = Open();
        var points = saved.Items.Single(m => m.Id == marker.Id).Points;
        Assert.Equal(marker.Points[0] with { OutputPath = final }, points[0]);
        Assert.Equal(TimeSpan.FromSeconds(8), points[0].Elapsed);
        Assert.Equal(foreign.OutputPath, points[1].OutputPath);
        Assert.Equal(other, saved.Items.Single(m => m.Id == earlier.Id).Points[0].OutputPath);
    }

    [Fact]
    public void ExistingSegmentWithSameStemIsPreservedAfterFinalContainerObserved()
    {
        var service = Open();
        var source = Path.Combine(_folder.FullName, "job1 stream.ts");
        var final = Path.ChangeExtension(source, ".mp4");
        File.WriteAllText(source, "segment one");
        File.WriteAllText(final, "segment two");
        var sample = new HighlightSample(Guid.NewGuid(), "cat", "channel", source, 10);
        var first = service.Mark([sample], "first")!;
        service.Observe(sample.JobId, final, 10);
        service.Finish(sample.JobId, final);
        Assert.Equal(first.Points[0], Assert.Single(Assert.Single(Open().Items).Points));
    }

    [Fact]
    public void FailedWritesLeaveSavedMarksAndMemosIntact()
    {
        var service = Open();
        var sample = new HighlightSample(Guid.NewGuid(), "cat", "name", "sample.ts", 42);
        var marker = service.Mark([sample], "original")!;
        using (File.Open(Path.Combine(_folder.FullName, "recording-highlights.json"), FileMode.Open,
                   FileAccess.Read, FileShare.Read))
        {
            Assert.True(Record.Exception(() => service.EditMemo(marker.Id, "edited"))
                is IOException or UnauthorizedAccessException);
            Assert.True(Record.Exception(() => service.Mark([sample], "new"))
                is IOException or UnauthorizedAccessException);
        }
        Assert.Equal("original", Assert.Single(service.Items).Memo);
        using (File.Open(Path.Combine(_folder.FullName, "recording-highlights.json"), FileMode.Open,
                   FileAccess.Read, FileShare.None))
        {
            var locked = Open();
            Assert.NotNull(locked.LoadError);
            Assert.Throws<IOException>(() => locked.Mark([sample], "overwrite"));
        }
        Assert.Equal("original", Assert.Single(Open().Items).Memo);
    }

    [Fact]
    public void LegacyShortcutsKeepEveryExistingBindingAndPersistNewKey()
    {
        var storage = new PresetStorageService(_folder.FullName);
        File.WriteAllText(storage.AppStateFilePath, """
            {"shortcuts":{
              "removeKey":{"virtualKey":72,"name":"H"},
              "swapKey":{"virtualKey":66,"name":"B"},
              "switchKey":{"virtualKey":80,"name":"P"},
              "toggleExplorerKey":{"virtualKey":78,"name":"N"},
              "muteAllKey":{"virtualKey":75,"name":"K"},
              "syncModeKey":{"virtualKey":74,"name":"J"},
              "focusKey":{"virtualKey":76,"name":"L"}
            }}
            """);
        var old = storage.LoadAppState()!.Shortcuts;
        var actions = Enum.GetValues<ShortcutAction>();
        Assert.Equal("HBPNKJLV", string.Concat(actions.Select(a => old.GetKey(a).Name)));
        Assert.True(old.IsValidPermutation());
        foreach (var action in actions) Assert.Equal(action, old.GetAction(old.GetKey(action).VirtualKey));
        var assigned = old.With(ShortcutAction.Highlight, ShortcutKey.Create('Q', "Q"));
        Assert.False(assigned.With(ShortcutAction.Highlight, old.FocusKey).IsValidPermutation());
        storage.SaveAppState(new AppState { Shortcuts = assigned });
        var loaded = storage.LoadAppState()!.Shortcuts;
        Assert.Equal("HBPNKJLQ", string.Concat(actions.Select(a => loaded.GetKey(a).Name)));
        Assert.Equal(ShortcutAction.Highlight, loaded.GetAction('Q'));
        Assert.True(loaded.IsValidPermutation());
    }

    public void Dispose() => _folder.Delete(true);
}
