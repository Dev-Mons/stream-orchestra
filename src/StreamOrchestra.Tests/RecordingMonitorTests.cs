using StreamOrchestra.App.Models;
using StreamOrchestra.App.Services;

namespace StreamOrchestra.Tests;

public class RecordingMonitorTests
{
    private readonly DateTimeOffset start = DateTimeOffset.UnixEpoch;
    private readonly RecordingMonitor monitor = new();

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void CombinedGrowthAndStall(int count)
    {
        DriveEstimate Read(int time, long bytes) => monitor.Sample(start.AddSeconds(time), @"C:\save",
            Enumerable.Range(1, count).Select(i => new FileSample($@"C:\save\{i}", bytes)),
            _ => new(10000, 20000)).Single();
        Assert.Equal("추정 불가", Read(0, 100).Remaining);
        Assert.Equal(1000d / count, Read(10, 200).Seconds);
        Assert.Equal("추정 불가", Read(20, 200).Remaining);
        Assert.Null(Read(30, 0).Seconds);
    }

    [Fact]
    public void DrivesHaveIndependentRatesAndUnavailableSpace()
    {
        IReadOnlyList<DriveEstimate> Read(int time, bool missing = false) =>
            monitor.Sample(start.AddSeconds(time), @"C:\save",
                [new(@"C:\save\a", time * 100), new(@"D:\b", time * 20)],
                root => missing && root == @"D:\" ? null : new(10000, 20000));
        Read(0);
        var drives = Read(10);
        Assert.Equal(100, drives[0].Seconds);
        Assert.Equal(500, drives[1].Seconds);
        Assert.Equal("추정 불가", Read(20, true)[1].Remaining);
    }

    [Fact]
    public void WarningOnlyOnEntryEscalationOrFolderChange()
    {
        DriveEstimate Read(int time, int gib, string folder = @"C:\save") =>
            monitor.Sample(start.AddSeconds(time), folder, [new(Path.Combine(folder, "a"), time)],
                _ => new((long)gib << 30, 20L << 30)).Single();
        Assert.False(Read(0, 6).Notify);
        Assert.True(Read(1, 5).Notify);
        Assert.False(Read(2, 4).Notify);
        Assert.True(Read(3, 1).Notify);
        Assert.False(Read(4, 1).Notify);
        var changed = Read(5, 1, @"C:\new");
        Assert.True(changed.Notify);
        Assert.Null(changed.Seconds);
        Assert.False(Read(6, 7).Notify);
        Assert.True(Read(7, 4).Notify);
    }

    [Fact]
    public void WarningsAreIndependentAcrossDrivesAndSurviveMissingTelemetry()
    {
        IReadOnlyList<DriveEstimate> Read(int time, bool missing = false) =>
            monitor.Sample(start.AddSeconds(time), @"C:\save", [new(@"D:\b", time)],
                root => missing ? null : new(root == @"C:\" || time > 0 ? 3L << 30 : 10L << 30, 20L << 30));
        var first = Read(0);
        Assert.True(first[0].Notify);
        Assert.False(first[1].Notify);
        var second = Read(1);
        Assert.False(second[0].Notify);
        Assert.True(second[1].Notify);
        Assert.All(Read(2, true), d => Assert.False(d.Notify));
        Assert.All(Read(3), d => Assert.False(d.Notify));
    }

    [Fact]
    public void ConnectingJobsWithUnknownPathsPreventOverestimation()
    {
        monitor.Sample(start, @"C:\save", [new(@"C:\save\a", 10)], _ => new(1000, 2000));
        var drive = monitor.Sample(start.AddSeconds(10), @"C:\save",
            [new(@"C:\save\a", 100), new(@"C:\save", -1), new(@"C:\save", -1)],
            _ => new(1000, 2000)).Single();
        Assert.Equal("추정 불가", drive.Remaining);
    }

    [Fact]
    public void MixedSummaryCountsEveryPhase()
    {
        var summary = RecordingSummary.Count([RecordingSessionState.Connecting, RecordingSessionState.Recording,
            RecordingSessionState.Stopping, RecordingSessionState.Failed, RecordingSessionState.Completed]);
        Assert.Equal(new RecordingSummary(1, 1, 1, 1), summary);
        Assert.Equal(3, summary.Active);
        Assert.DoesNotContain("정상", summary.Text);
    }
}
